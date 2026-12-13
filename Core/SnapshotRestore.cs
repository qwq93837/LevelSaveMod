using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class SnapshotRestore
    {
        public static bool Restore(Snapshot snap)
        {
            if (snap == null) return false;
            // 读档一律走"重载关卡 ⇒ 旧对象会被销毁"，所以复用原实例这条路在这里必然不安全：
            // 在装了塔配置编辑器的实例上实测直接原生崩溃（Player.log: Crash!!!，无托管栈）。
            DisableReuse = true;

            float oldScale = Time.timeScale;
            Time.timeScale = 0f;

            try
            {
                if (Plugin.DryLoad.Value)
                {
                    ModLog.I("[Restore] 诊断：DryLoad 开，跳过全部还原");
                    Time.timeScale = oldScale;
                    return true;
                }
                UniversalSerializer.ResetUnityRefCache();
                StableId.ResetCache();
                TemplateRegistry.ResetStats();
                ResetReuseStats();
                ClearAll();
                ResetSeedStats();
                if (!Plugin.SkipCoreState.Value) RestoreState(snap);
                // 区域激活的结果直接摆回去，不重放事件（重放会让地图当场挪一次）
                if (!Plugin.SkipManagerRestore.Value)
                {
                    Try("区域边界", () => AreaStateIO.Apply(snap.Area));
                    Try("管理器组件", () => ManagerStateIO.Apply(snap.ModManagers));
            Try("场景mod组件", () => SceneModStateIO.Apply(snap.SceneMods));
            Try("静态mod字段", () => StaticModStateIO.Apply(snap.StaticFields));
                }

                ObjectRegistry.BeginRestore();

                // 把场景里已存在的对象（路径点/出生点）按原 ID 注册回去
                if (!Plugin.SkipCoreState.Value) RebindSceneObjects(snap.SceneObjects);
                if (Plugin.StopAfterPrepare.Value)
                {
                    ModLog.I("[Restore] 诊断：StopAfterPrepare 开，准备阶段结束就返回");
                    Time.timeScale = oldScale;
                    return true;
                }

                // ★ 每一段都单独兜住：任何一个 mod 的自定义对象（自定义子弹/塔）在自己的
                //   Init 里炸了，也只跳过那一颗，不许把后面的特效/界面/状态/相机全带走。
                List<(GameObject go, TowerInstance snap)> towers = new();
                List<(GameObject go, EnemyInstance snap)> enemies = new();
                List<(GameObject go, BulletInstance snap)> bullets = new();

                _ownedTowers.Clear();
                if (!Plugin.SkipTowerRestore.Value) Try("重建塔", () => towers = RebuildTowersPhase1(snap));
                Try("重建敌人", () => enemies = RebuildEnemiesPhase1(snap));
                Try("重建子弹", () => bullets = RebuildBulletsPhase1(snap));
                var sun = Object.FindObjectOfType<SunTower>()?.gameObject;

                // Phase 2
                if (!Plugin.SkipTowerRestore.Value) Try("塔字段", () => ApplyTowerFields(towers));
                // 塔建好、塔配置也应用过了，再把别的 mod 的自定义数据按「预制体名 + 位置」挂回去；
                // 对方要求：节点历史等级 这类静态字典要写在自定义数据之后，三方才一致。
                if (!Plugin.SkipTowerRestore.Value) Try("mod塔自定义数据", () =>
                {
                    ModTowerDataIO.Apply(snap.ModTowerData);
                    StaticModStateIO.Apply(snap.StaticFields);
                });
                Try("敌人字段", () => ApplyEnemyFields(enemies));
                Try("子弹字段", () => ApplyBulletFields(bullets));
                NudgeUntil = Time.realtimeSinceStartup + 2f;     // 之后 2 秒逐帧唤醒（见 Nudge 注释）
                ModLog.I($"[Restore] 拖尾播种 弹={SeedBullets} 点={SeedPoints}");
                Try("诊断输出", () => LogDiag(towers, enemies, bullets));
                if (sun != null)
                {
                    _ownedTowers.Add(sun.GetInstanceID());
                    if (snap.SunTower != null)
                        Try("太阳塔字段", () => ComponentSnapshotter.RestoreFields(sun, snap.SunTower));
                }

                // VFX
                Try("特效", () =>
                {
                    if (!Plugin.IncludeVFX.Value) return;
                    VFSRestore.RestoreParticles(snap.Particles);
                    VFSRestore.RestoreLines(snap.Lines);
                    OneShotVfxIO.Restore(snap.OneShotVfx);
                    VFSRestore.RestoreScreen(snap.Screen);
                });


                // 攻击进度（在字段恢复后）
                Try("攻击进度", () =>
                {
                    _timingOk = _timingBad = _timingNan = 0;
                    if (Plugin.SkipTowerRestore.Value) return;
                    if (!Plugin.RestoreAttackProgress.Value) return;
                    foreach (var (go, inst) in towers)
                    {
                        ApplyTowerTiming(go.GetComponent<Tower>(), inst);
                        ResumeAttack(go.GetComponent<Tower>(), inst);
                    }
                    ModLog.I("[Tower] " + TimingSummary);
                });

                Try("协程续跑", () =>
                {
                    if (!Plugin.RestoreCoroutines.Value) return;
                    CoroutineTimers.Resume(snap.Coroutines);
                    ModLog.I("[Cor] " + CoroutineTimers.Diag);
                });

                Try("卡槽", () => RestoreCardSlots(snap));
                Try("界面刷新", RefreshUI);

                // 死亡塔的"层级"必须跟着状态一起还原：游戏靠 layer 而不是状态区分活塔与尸体
                // （Tower.OnEnterDeath → DeathTower 层，Tower.ReviveTower → Tower 层，碰撞体不关），
                // 各塔 TowerData.attackLayer 直接按层筛：治疗水晶族找 Tower 层、复活水晶族找 DeathTower 层。
                // 必须放在"攻击进度"之后 —— TowerActiveState 是在那里才写回去的，写之前层无从推导。
                Try("死亡塔层级", () =>
                {
                    int synced = 0;
                    foreach (var (go, _) in towers)
                    {
                        var t = go.GetComponent<Tower>();
                        if (SyncTowerLayer(t)) synced++;
                    }
                    if (synced > 0) ModLog.I($"[Tower] 死亡塔层级校正 {synced} 座（Tower={AliveLayer} DeathTower={DeathLayer}）");
                });

                // 旧格式存档没有状态/时间缩放/界面数据：那些字段全是默认值（0 / 1），
                // 硬写进去会把关卡状态设成非法初值，表现为"界面卡在准备阶段"。
                if (snap.Version >= 2)
                {
                    // 随机数状态不在这里还原：此刻重建还在进行，还原完又会被后续建场抽走。
                    // 由 SlotLoader 在"开始还原前冻结成哨兵、揭幕前钉回存档值"。
                Try("游戏状态", () => RestoreGameState(snap));
                    if (!Plugin.SkipUiRestore.Value)
                {
                    Try("界面元素", () => UISnapshot.Restore(snap.UI, !snap.UITruncated));
                    Try("面板可见性", () => UISnapshot.RestoreNodes(snap.UINodes));
                    Try("字幕状态", () => UISnapshot.ApplyBroadcasts(snap.Broadcasts));
                    // 选中塔不在这里做：塔在"揭幕前 / 10 帧后 / 40 帧后"还会补建一轮，
                    // 这时候选中的塔随后会被换掉，详情页还会被清空。留到揭幕前最后一步（SlotLoader 里）。
                }
                    if (!Plugin.SkipCamera.Value) Try("相机", () => RestoreCamera(snap));
                }
                else
                {
                    ModLog.W("[Restore] 旧格式存档（无状态/界面数据）：跳过状态与界面还原，请用当前版本重新存一次");
                }
                ModLog.I($"[Restore] 塔{towers.Count} 敌{enemies.Count} 弹{bullets.Count} UnityRef未解析={UniversalSerializer.UnityRefMissCount}");
                try
                {
                    var all = Object.FindObjectsOfType<Tower>(true);
                    int act = 0, inact = 0, relayer = 0;
                    // 顺带按状态把层级再校正一遍：塔可能在快照列表之外（补建/其它模组造的），
                    // 这一轮扫的是场景里所有 Tower，算最后一道保险。
                    foreach (var t in all) { if (t == null) continue; if (t.gameObject.activeInHierarchy) act++; else inact++; if (SyncTowerLayer(t)) relayer++; }
                    ModLog.I("[Restore] 塔总数(含未激活)=" + all.Length + " 激活=" + act + " 未激活=" + inact + " 层级补校=" + relayer);
                }
                catch (System.Exception ex) { ModLog.I("[Restore] 塔计数失败: " + ex.Message); }
                return true;
            }
            catch (System.Exception e)
            {
                ModLog.E($"读档失败: {e}");
                return false;
            }
            finally
            {
                // 按存档里的时间缩放还原（存档时若暂停着，读回来就该还是暂停的）
                // 存档时若处于"停表/暂停"（timeScale=0），直接照搬会让人以为读档后敌人全冻住了。
                // 这里只在存档值 > 0 时还原，否则恢复读档前的值并告警。
                if (snap.Version >= 2)
                {
                    if (snap.TimeScale > 0f)
                    {
                        // 倍速是玩家的选择，不是存档状态：读档不该把 x3 变回 x1。
                        // 这里只认"读档这一刻真实的时间缩放"；重载关卡后它通常是 1，
                        // 真正的玩家倍速由 SlotLoader 在揭幕那一帧按读档前的值还回去。
                        float keep = oldScale > 0f ? oldScale : snap.TimeScale;
                        Time.timeScale = keep;
                        if (Mathf.Abs(keep - snap.TimeScale) > 0.01f)
                            ModLog.I($"[Restore] 保留玩家倍速 x{keep:0.##}（存档里是 x{snap.TimeScale:0.##}）");
                    }
                    else if (snap.LevelState == 2)
                    {
                        // 存档那一刻是暂停的（timeScale=0），玩家读档要的就是"接着暂停"，
                        // 不是"读回来自动开打"。以前这里一律回落到 oldScale，等于把暂停吞了。
                        Time.timeScale = 0f;
                        AlignTimeScaleButton();
                        ModLog.I("[Restore] 存档时处于暂停 ⇒ 读档后保持暂停（timeScale=0）");
                        LiveDiag.After(0.1f, "还原后0.1s");
                        LiveDiag.After(1.5f, "还原后1.5s");
                        LiveDiag.After(4f, "还原后4s");
                    }
                    else
                    {
                        Time.timeScale = oldScale;
                        ModLog.W("[Restore] 存档时 timeScale=0 且不在战斗态，保持读档前的缩放");
                    }
                }
                else
                {
                    Time.timeScale = oldScale;
                }
            }
        }

        /// <summary>跑一段还原步骤；出错只记日志、不中断其它步骤。</summary>
        static void Try(string name, System.Action act)
        {
            CrashBreadcrumb.Mark("→ 还原:" + name);
            try { act(); }
            catch (System.Exception e)
            {
                var full = e.ToString();
                if (full.Length > 1600) full = full.Substring(0, 1600);
                ModLog.E($"[Restore] 步骤「{name}」抛异常，已跳过，后续步骤继续：{e.GetType().Name} {e.Message}\n{full}");
            }
            finally { CrashBreadcrumb.Mark("← 还原:" + name); }
        }

        // ---------- 清理 ----------

        static void ClearAll()
        {
            if (Plugin.IncludeVFX.Value) VFSRestore.ClearAllVFX();

            // ★ 跳过"快照当模板"造出来的模板物体：它们挂在隐藏根下，不是场上的敌人/子弹
            foreach (var b in Object.FindObjectsOfType<Bullet>())
                if (b != null && !HierarchyBuilder.IsTemplate(b)) Singleton<PoolManager>.Instance.PushObject(b.gameObject);

            foreach (var e in Object.FindObjectsOfType<Enemy>())
                if (e != null && !HierarchyBuilder.IsTemplate(e)) Singleton<PoolManager>.Instance.PushObject(e.gameObject);

            // ★ 塔：不销毁，只"摘下"（停用）——身份就是状态。
            //   旁表 / ConditionalWeakTable / 协程闭包 / 事件订阅 全都以引用为锚，
            //   只要实例没死，它们天然继续有效，一个 mod 都不用认识。
            //   注意：这里**不能**调 DelTower —— 那会抹掉地图上的注册，而被摘下的实例还要原样搬回去。
            if (Plugin.ReuseLiveObjects.Value && !DisableReuse) ParkTowers();
            else
            foreach (var t in Object.FindObjectsOfType<Tower>())
            {
                if (t == null || t is SunTower) continue;
                if (HierarchyBuilder.IsTemplate(t)) continue;
                Singleton<MapTowerManager>.Instance.DelTower(t.transform.position);
                Object.Destroy(t.gameObject);
            }
        }

        // ---------- 保身份（路线 A）----------

        static readonly List<(Tower t, Vector3 pos, string sem)> _parked = new List<(Tower, Vector3, string)>();
        internal static int ReusedLive, RebuiltNew, ParkedDropped, SharedTwin;

        /// <summary>找"位置和名字都对得上"的活塔（不管有没有被别的快照条目认领过）。</summary>
        static Tower FindTwin(TowerInstance ts, Vector3 pos)
        {
            foreach (var t in Object.FindObjectsOfType<Tower>())
            {
                if (t == null || HierarchyBuilder.IsTemplate(t)) continue;
                if (Vector2.Distance(new Vector2(t.transform.position.x, t.transform.position.y), new Vector2(pos.x, pos.y)) > 0.15f) continue;
                string tn = (t.TowerData != null && !string.IsNullOrEmpty(t.TowerData.towerName)) ? t.TowerData.towerName : t.gameObject.name.Replace("(Clone)", "");
                if (tn == ts.PrefabName || tn.Contains(ts.PrefabName) || ts.PrefabName.Contains(tn)) return t;
            }
            return null;
        }
        internal static void ResetReuseStats() { ReusedLive = 0; RebuiltNew = 0; ParkedDropped = 0; SharedTwin = 0; _parked.Clear(); }

        static void ParkTowers()
        {
            _parked.Clear();
            foreach (var t in Object.FindObjectsOfType<Tower>())
            {
                if (t == null || t is SunTower) continue;
                if (HierarchyBuilder.IsTemplate(t)) continue;
                string sem = null;
                try { sem = t.TowerData != null ? t.TowerData.towerName : null; } catch { }
                _parked.Add((t, t.transform.position, sem));
                try { t.gameObject.SetActive(false); } catch { }
            }
        }

        /// <summary>按「语义 + 位置」认领一个被摘下的塔（同一座塔的位置是格子对齐的，基本唯一）。</summary>
        static Tower TakeParked(TowerInstance ts)
        {
            if (_parked.Count == 0) return null;
            string sem = ts.Template != null ? ts.Template.Semantic : null;
            var want = new Vector3(ts.Object.PosX, ts.Object.PosY, 0f);
            int bestIdx = -1; float bestD = 0.6f;
            for (int i = 0; i < _parked.Count; i++)
            {
                var p = _parked[i];
                if (p.t == null) continue;
                if (!string.IsNullOrEmpty(sem) && !string.IsNullOrEmpty(p.sem) && p.sem != sem) continue;
                float d = Mathf.Abs(p.pos.x - want.x) + Mathf.Abs(p.pos.y - want.y);
                if (d < bestD) { bestD = d; bestIdx = i; }
            }
            if (bestIdx < 0) return null;
            var hit = _parked[bestIdx].t;
            _parked.RemoveAt(bestIdx);
            return hit;
        }

        /// <summary>没被认领的：存档里没有它们 ⇒ 这时候才真删（同时把地图注册抹掉）。</summary>
        static void DropLeftoverParked()
        {
            foreach (var p in _parked)
            {
                if (p.t == null) continue;
                try { Singleton<MapTowerManager>.Instance.DelTower(p.t.transform.position); } catch { }
                try { Object.Destroy(p.t.gameObject); ParkedDropped++; } catch { }
            }
            _parked.Clear();
        }

        // ---------- 状态 ----------

        static void RestoreState(Snapshot s)
        {
            var lm = Singleton<LevelDataManager>.Instance;
            lm.Money = s.Money;
            lm.Rock = s.Rock;
            lm.TechLevel = s.TechLevel;
            lm.EnemyKillCount = s.KillCount;

            var tm = Singleton<LevelTimeManager>.Instance;
            ReflectionCache.Time_Day(tm) = s.Day;
            ReflectionCache.Time_Second(tm) = s.Second;
            ReflectionCache.Time_State(tm) = (TimeState)s.TimeState;

            var sm = Singleton<LevelSpawnManager>.Instance;
            ReflectionCache.Spawn_PerWave(sm) = s.SpawnPerWave;
            ReflectionCache.Spawn_Mul(sm) = s.SpawnMul;
            ReflectionCache.Spawn_WaveCount(sm) = s.EveningWaveCount;

            // v3：波次刷新状态。旧档没有这些字段（全是 0/false），硬写会把下一波
            // 直接卡到"满冷却之后"，所以只在新格式存档上写。
            if (s.Version >= 3)
            {
                // ★ 顺序很重要：先把"这一时段能刷哪些敌人/从哪些点刷"重建出来，
                //   再写冷却/强度。OnTimeStateChangeEvent 内部会用 Mathf.Min 压一次 waveCooldown，
                //   写在它前面就会被这次压制覆盖掉。
                RebuildSpawnLists(sm, s);

                ReflectionCache.Spawn_WaveCooldown(sm) = s.WaveCooldown;
            // 把"距下一波还有多久"换成"下一波在哪个游戏秒"：游戏是 waveCooldown -= Time.deltaTime，
            // 帧长一变波次落的帧就变 —— 同一张档读两次走向不同，一半原因在这里。
            try
            {
                float nowSec = Singleton<LevelTimeManager>.Instance != null
                    ? Singleton<LevelTimeManager>.Instance.CurrentSecond : 0f;
                LevelSaveMod.Patches.DeterministicSpawnClock.Arm(nowSec, s.WaveCooldown);
            }
            catch (System.Exception e) { ModLog.W("[刷怪时钟] 接管失败: " + e.Message); }
                ReflectionCache.Spawn_FirstWave(sm) = s.FirstWave;
                ReflectionCache.Spawn_Strength(sm) = s.SpawnStrength;
                ReflectionCache.Spawn_LevelStrength(sm) = s.LevelStrength;
                ReflectionCache.Spawn_LevelPerWave(sm) = s.LevelStrengthPerWave;
                ReflectionCache.Spawn_Day(sm) = s.SpawnDay;
                ReflectionCache.Spawn_TimeState(sm) = (TimeState)s.SpawnTimeState;

                // 出生点权重（加权随机选点用）。按坐标对上场景里的新实例再写回去。
                RestoreSpawnpointWeights(s.Spawnpoints);

                // 兜底层：把两个管理器上的全部数值字段原样写回（增长值/轮次/倍率/开关/冷却都在里面）。
                // 放在具名字段之后，让它成为最终生效的那一层。
                var (okSpawn, totalSpawn) = FieldBag.Apply(sm, s.SpawnFields, "Restore");
                var tm2 = Singleton<LevelTimeManager>.Instance;
                var (okTime, totalTime) = FieldBag.Apply(tm2, s.TimeFields, "Restore");

                ModLog.I($"[Restore] 波次 第{s.SpawnDay + 1}天 {(TimeState)s.SpawnTimeState} 冷却={s.WaveCooldown:F2} 首波={s.FirstWave} 强度={s.SpawnStrength:F2} 关卡强度={s.LevelStrength:F2}");
                ModLog.I($"[Restore] 数值字段回填：刷怪管理器 {okSpawn}/{totalSpawn}，时间管理器 {okTime}/{totalTime}");
                ModLog.I("[Restore] 回填后的刷怪字段：" + FieldBag.Describe(FieldBag.Capture(sm)));
            }

            RestoreBuffs(Singleton<LevelBuffEventManager>.Instance, s.Buffs);
        }

        static readonly AccessTools.FieldRef<LevelSpawnManager, List<GameObject>> _spawnEnemyList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<GameObject>>("enemySpawnList");
        static readonly AccessTools.FieldRef<LevelSpawnManager, List<EnemySpawnpoint>> _spawnPointList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<EnemySpawnpoint>>("enemySpawnpointList");
        static readonly AccessTools.FieldRef<LevelSpawnManager, List<EnemySpawnpoint>> _levelPointList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<EnemySpawnpoint>>("levelSpawnpointList");

        /// <summary>
        /// 重建"这一时段能刷哪些敌人 / 从哪些出生点刷"。
        ///
        /// LevelSpawnManager 的 enemySpawnList、enemySpawnpointList 只在 OnTimeStateChangeEvent 里
        /// 按 (day, timeState) 往空表里追加，Init 不填、ResetData 会清空。读档把 currentDay /
        /// currentTimeState 直接改成存档时刻（比如傍晚），表却还停在上一次事件那一刻（通常是清晨）——
        /// 于是要么拿上午的敌人表去刷，要么表里根本没东西，一个都不刷。
        /// 这里清空后按存档时刻重放一次 OnTimeStateChangeEvent，把两张表对齐。
        /// </summary>
        /// <summary>把存档里的出生点权重（spawnValue / spawnRadio）按坐标写回场景里的出生点。</summary>
        static void RestoreSpawnpointWeights(List<SpawnpointSnap> saved)
        {
            if (saved == null || saved.Count == 0) return;
            try
            {
                var live = Object.FindObjectsOfType<EnemySpawnpoint>();
                int ok = 0;
                foreach (var sp in live)
                {
                    if (sp == null) continue;
                    var p = sp.transform.position;
                    foreach (var s in saved)
                    {
                        if (Mathf.Abs(s.X - p.x) > 0.05f || Mathf.Abs(s.Y - p.y) > 0.05f) continue;
                        sp.spawnValue = s.SpawnValue;
                        sp.spawnRadio = s.SpawnRadio;
                        ok++;
                        break;
                    }
                }
                ModLog.I($"[Restore] 出生点权重回填 {ok}/{saved.Count}（场上出生点 {live.Length}）");
                if (ok < saved.Count)
                    ModLog.W("[Restore] 有出生点没对上：关卡重载后坐标变了？权重可能还是 prefab 默认值");
            }
            catch (System.Exception e) { ModLog.W("[Restore] 出生点权重回填失败: " + e.Message); }
        }

        static readonly TimeState[] _dayStates = { TimeState.Morning, TimeState.Afternoon, TimeState.Evening };

        static void RebuildSpawnLists(LevelSpawnManager sm, Snapshot s)
        {
            try
            {
                if (sm == null) return;
                if (ReflectionCache.Spawn_LevelData(sm) == null)
                {
                    ModLog.W("[Restore] LevelSpawnManager.levelData 还没就绪，刷怪表无法重建");
                    return;
                }

                var enemies = _spawnEnemyList(sm);
                var points = _spawnPointList(sm);
                var allPoints = _levelPointList(sm);
                int e0 = enemies != null ? enemies.Count : -1;
                int p0 = points != null ? points.Count : -1;

                enemies?.Clear();
                points?.Clear();

                // ★ 这两张表是"累加"语义：OnTimeStateChangeEvent 只往里加、从不删。
                //   所以重建不能只喂存档那一刻，得从第 1 天清晨一路"重放"到存档时刻，
                //   否则早上出生、下午还在用的出生点会丢 —— 表一空，GetNextSpawn 直接返回 false，
                //   一个敌人都不刷（实测就是这个：出生点表 1→0）。
                int day = Mathf.Max(0, s.SpawnDay);
                int saveState = Mathf.Clamp(s.SpawnTimeState, (int)TimeState.Morning, (int)TimeState.Evening);

                int steps = 0;
                for (int d = 0; d <= day; d++)
                {
                    int last = (d == day) ? saveState : (int)TimeState.Evening;
                    for (int i = (int)TimeState.Morning; i <= last; i++)
                    {
                        sm.OnTimeStateChangeEvent(d, _dayStates[i]);
                        steps++;
                    }
                }

                int e1 = enemies != null ? enemies.Count : -1;
                int p1 = points != null ? points.Count : -1;
                ModLog.I($"[Restore] 刷怪表重建 第{day + 1}天 {_dayStates[saveState]}（重放 {steps} 个时段）：敌人 {e0}→{e1}，出生点 {p0}→{p1}（全关出生点 {allPoints?.Count ?? -1}）");

                if (e1 <= 0) ModLog.W("[Restore] 刷怪表为空：levelData.enemySpawnDataList 里没有 pushDay/pushTime 落在存档时刻之前的敌人");
                if (p1 <= 0) ModLog.W("[Restore] 出生点表为空：这一关的 EnemySpawnpoint 没有一个 pushDay/pushTime 落在存档时刻之前");
            }
            catch (System.Exception e) { ModLog.W("[Restore] 刷怪表重建失败: " + e); }
        }

        /// <summary>
        /// 直接写 buff 状态，不走 AddNewBuff。
        /// AddNewBuff 会触发 OnBuffEnter —— 天气字幕、buff 横幅会被整段重放一遍，
        /// 那正是"读档后天气字幕重新播一遍"的原因。
        /// </summary>
        static void RestoreBuffs(LevelBuffEventManager bm, List<BuffSnap> buffs)
        {
            if (bm == null) return;

            // ★ 必须走游戏自己的 OnBuffEnter 重放，不能只把 private 的 列表/字典 写回去：
            //   天气的画面效果是在 LevelBuff_Weather.OnWeatherEnter 里做的 —— 雪/风/暴风雪分别是
            //   LevelBuff_Snowy/Windy/Storm → ScreenVFXManager.EnableSnow/EnableWind/EnableStorm，
            //   还有一层 LevelEventHander.CallWeatherChangeEvent() 会拉起天气粒子。
            //   只写状态不重放 ⇒ 天气数值生效、画面死活不出现，这正是"读档后滤镜不变"。
            try { bm.ClearAllBuff(); }
            catch (System.Exception e) { ModLog.W("[滤镜] 清空旧 buff 失败: " + e.Message); }

            int ok = 0, fail = 0;
            var done = new HashSet<int>();
            if (buffs != null)
                foreach (var b in buffs)
                {
                    if (!done.Add(b.Type)) continue;            // CurrentBuffList 里同类型可能是多层，只放一次
                    var type = (BuffType)b.Type;
                    if (b.Stack != null && b.Stack.Count > 0)
                    {
                        // 栈底先放、栈顶最后放：OnBuffEnter 的 Stack.Peek() 才与存档一致
                        for (int i = b.Stack.Count - 1; i >= 0; i--)
                        {
                            try { bm.OnBuffEnter(type, b.Stack[i]); ok++; }
                            catch (System.Exception e)
                            {
                                fail++;
                                if (fail == 1) ModLog.W("[滤镜] 重放 " + type + " 失败: " + e.GetType().Name + " " + e.Message);
                            }
                        }
                    }
                    else
                    {
                        try { bm.OnBuffEnter(type, b.Param); ok++; }
                        catch (System.Exception e) { fail++; }
                    }
                }

            // 兜底：重放一个都没成功（mod 天气表缺失之类）时，仍然把状态写回去，至少数值效果在
            if (ok == 0 && buffs != null && buffs.Count > 0)
            {
                var list = new List<BuffType>();
                var dict = new Dictionary<BuffType, Stack<float>>();
                foreach (var b in buffs)
                {
                    var type = (BuffType)b.Type;
                    var st = new Stack<float>();
                    if (b.Stack != null && b.Stack.Count > 0)
                        for (int i = b.Stack.Count - 1; i >= 0; i--) st.Push(b.Stack[i]);
                    else if (b.Param != 0f) st.Push(b.Param);
                    dict[type] = st;
                    list.Add(type);
                }
                ReflectionCache.Buff_List(bm) = list;
                ReflectionCache.Buff_Dict(bm) = dict;
                ModLog.W("[滤镜] 重放全部失败，改为直接写回状态（画面效果不会有）");
            }

            string cur = "无";
            try
            {
                var l = bm.CurrentBuffList;
                if (l != null && l.Count > 0)
                {
                    var names = new List<string>();
                    foreach (var t in l) names.Add(t.ToString());
                    cur = string.Join(",", names.ToArray());
                }
            }
            catch { }
            ModLog.I("[滤镜] 天气 buff 按游戏入口重放 " + ok + " 层 / 失败 " + fail + "；当前=" + cur);
        }

        /// <summary>
        /// 读档收尾的"画面滤镜"：
        ///   ① 把天气 buff 重放一遍（关卡载入时 `LevelBuffEventManager.OnLevelLoadedEvent` 会 ResetData 清空，
        ///      只靠 Phase 1 那一次重放会被清掉）；
        ///   ② **重设色调**：游戏里滤镜 =`ScreenVFXManager.SetTone(LevelTimeManager.GetScreenTower(时间态, 吃天气))`，
        ///      而 SetTone 只在 `CheckTimeState()` **切换**时间态时被调用（LevelTimeManager.cs:186-214）。
        ///      我们读档是直接把 CurrentSecond/TimeState 写回去，不会触发切换 ⇒ 色调永远停在关卡开场那个 Morning。
        ///      所以这里按"当前时间态 + 当前 buff"重新算一次并直接写。
        ///   ③ 打一行判据：三个天气粒子现在到底在不在播。
        /// </summary>
        public static void RestoreWeatherLate(Snapshot s, string tag)
        {
            if (s == null) return;

            // ① 时间态本身：读档是把 CurrentSecond 直接写回去的，TimeState 可能还是 None
            //    （关卡载入 ResetData 会置 None，而三个 "*Reached" 标记又被我们按存档写成了 true，
            //     于是 CheckTimeState 永远不会再"进入"任何时间态，色调也就永远算不出来）。
            //    这种情况就把三个标记清掉、让游戏自己按 CurrentSecond 重新判定一次 —— 它顺带会
            //    SetTone 并把该时间态的天气 buff 加回来（LevelEventHander.CallTimeStateChangeEvent）。
            try
            {
                var ltm0 = Singleton<LevelTimeManager>.Instance;
                if (ltm0 != null && ltm0.TimeState == TimeState.None)
                {
                    var bf0 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    foreach (var n in new[] { "morningReached", "afternoonReached", "eveningReached" })
                    {
                        var ff = typeof(LevelTimeManager).GetField(n, bf0);
                        try { if (ff != null) ff.SetValue(ltm0, false); } catch { }
                    }
                    ltm0.CheckTimeState();
                    ModLog.I("[滤镜] " + tag + "：TimeState=None，按 CurrentSecond=" + ltm0.CurrentSecond.ToString("0.0")
                        + "s 让游戏重判时间态 → " + ltm0.TimeState);
                }
            }
            catch (System.Exception e) { ModLog.W("[滤镜] " + tag + " 重判时间态失败: " + e.GetType().Name + " " + e.Message); }

            // ② 天气 buff：游戏在上面那步可能已按关卡数据加过一次，这里按存档覆盖（ClearAllBuff + 重放）
            try { RestoreBuffs(Singleton<LevelBuffEventManager>.Instance, s.Buffs); }
            catch (System.Exception e) { ModLog.W("[滤镜] " + tag + " 重放天气失败: " + e.GetType().Name + " " + e.Message); }

            try
            {
                var ltm = Singleton<LevelTimeManager>.Instance;
                var sv = Singleton<ScreenVFXManager>.Instance;
                if (ltm == null || sv == null) { ModLog.W("[滤镜] " + tag + "：LevelTimeManager/ScreenVFXManager 缺一，跳过色调"); return; }
                var st = ltm.TimeState;
                bool useWeather = st != TimeState.Evening;      // 与 CheckTimeState 一致：傍晚不吃天气色
                var tone = ltm.GetScreenTower(st, useWeather);
                sv.SetTone(tone, 0.01f);
                ModLog.I("[滤镜] " + tag + "：时间态=" + st + " 吃天气=" + useWeather
                    + " 色调=(" + tone.x.ToString("0.00") + "," + tone.y.ToString("0.00") + "," + tone.z.ToString("0.00") + ")"
                    + " buff=" + BuffNames() + " 天气粒子[" + WeatherPlaying() + "]");
            }
            catch (System.Exception e) { ModLog.W("[滤镜] " + tag + " 重设色调失败: " + e.GetType().Name + " " + e.Message); }
        }

        static string BuffNames()
        {
            try
            {
                var bm = Singleton<LevelBuffEventManager>.Instance;
                var l = bm != null ? bm.CurrentBuffList : null;
                if (l == null || l.Count == 0) return "无";
                var names = new List<string>();
                foreach (var t in l) names.Add(t.ToString());
                return string.Join(",", names.ToArray());
            }
            catch { return "?"; }
        }

        /// <summary>摄像机上三套天气粒子谁在播：snowParticle / windParticle / stormParticle。</summary>
        static string WeatherPlaying()
        {
            try
            {
                var sv = Singleton<ScreenVFXManager>.Instance;
                if (sv == null) return "无管理器";
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var fCam = typeof(ScreenVFXManager).GetField("cameraVFX", bf);
                var cam = fCam != null ? fCam.GetValue(sv) : null;
                if (cam == null) return "无 cameraVFX";
                string[] names = { "snowParticle", "windParticle", "stormParticle" };
                string outStr = "";
                foreach (var n in names)
                {
                    var ff = cam.GetType().GetField(n, bf);
                    var arr = ff != null ? ff.GetValue(cam) as ParticleSystem[] : null;
                    int idx = -1;
                    if (arr != null) for (int i = 0; i < arr.Length; i++) if (arr[i] != null && arr[i].isPlaying) { idx = i; break; }
                    outStr += n.Replace("Particle", "") + "=" + (idx < 0 ? "关" : ("开" + idx)) + " ";
                }
                return outStr.Trim();
            }
            catch (System.Exception e) { return "读失败:" + e.GetType().Name; }
        }

        // ---------- Phase 1 ----------

        // 我们自己放上去的塔（含沿用的、太阳塔本体）。结算时"不在这张表里"的塔就是关卡自己长出来的。
        static readonly HashSet<int> _ownedTowers = new HashSet<int>();

        /// <summary>
        /// 事后对账（存档说了算）：关卡重载时会自己长回一批塔 —— 有的在快照里（占位塔、地图预置塔），
        /// 有的根本解析不成塔。所以不能"建完就算"，要在关卡完全就绪后再对一次：
        ///   ① 快照里有的塔、场上也有的 ⇒ 认领它，并把快照状态写回去；
        ///   ② 快照里有、场上没有 ⇒ 补建；
        ///   ③ 场上多出来、快照里没有 ⇒ 只记数，不擅自删（怕误伤关卡刚建好还没登记完的塔）。
        /// 认领而不是重建，是因为重建出来的塔会被关卡自己的重载流程清掉（实测 12 座变 2 座）。
        /// </summary>
        public static void ReconcileTowers(Snapshot s, string tag)
        {
            if (s == null) return;
            var live = new List<Tower>();
            foreach (var t in Object.FindObjectsOfType<Tower>())
                if (t != null && !HierarchyBuilder.IsTemplate(t)) live.Add(t);
            ModLog.I("[Settle] " + tag + " 开始：场上 " + live.Count + " 座 / 快照 " + s.Towers.Count + " 座");

            var used = new HashSet<Tower>();
            var pairs = new List<(GameObject go, TowerInstance snap)>();
            int adopted = 0, built = 0;

            foreach (var ts in s.Towers)
            {
              try
              {
                var pos = new Vector3(ts.Object.PosX, ts.Object.PosY, 0f);
                Tower match = null; float best = 0.6f;
                foreach (var t in live)
                {
                    if (used.Contains(t)) continue;
                    float d = Vector2.Distance(new Vector2(t.transform.position.x, t.transform.position.y), new Vector2(pos.x, pos.y));
                    if (d > best) continue;
                    string tn = (t.TowerData != null && !string.IsNullOrEmpty(t.TowerData.towerName)) ? t.TowerData.towerName : t.gameObject.name.Replace("(Clone)", "");
                    bool nameOk = string.IsNullOrEmpty(ts.PrefabName) || tn == ts.PrefabName || tn.Contains(ts.PrefabName) || ts.PrefabName.Contains(tn);
                    if (!nameOk && d > 0.1f) continue;
                    match = t; best = d;
                }
                if (match != null)
                {
                    used.Add(match);
                    pairs.Add((match.gameObject, ts));
                    adopted++;
                    continue;
                }

                // 太阳塔不能走 BuildTower：它由关卡自己创建，MapTowerManager 建它必炸（实测 NRE）。
                // 场上已经有太阳塔就认领，没有就跳过 —— 它另有 snap.SunTower 一份专门还原。
                if (IsSunTowerBody(ts.PrefabName))
                {
                    SunTower near = null; float bd = 0.6f;
                    foreach (var st in Object.FindObjectsOfType<SunTower>())
                    {
                        if (st == null) continue;
                        float d = Vector2.Distance(new Vector2(st.transform.position.x, st.transform.position.y), new Vector2(pos.x, pos.y));
                        if (d < bd) { bd = d; near = st; }
                    }
                    if (near != null) { used.Add(near); pairs.Add((near.gameObject, ts)); adopted++; }
                    else ModLog.I("[Settle] " + tag + " 跳过太阳塔本体（场上没有可认领的）@" + pos.x.ToString("0.00") + "," + pos.y.ToString("0.00"));
                    continue;
                }
                if (tag == "揭幕前" && !Plugin.EarlyBuildTowers.Value) { ModLog.I("[Settle] " + tag + " 只认领模式，跳过补建 " + ts.PrefabName); continue; }
                GameObject prefab = null;
                try { prefab = ResolveTowerTemplate(ts); }
                catch (System.Exception ex) { ModLog.W("[Settle] " + tag + "：解析预制体炸了 " + ts.PrefabName + " " + ex.GetType().Name + " " + ex.Message); continue; }
                if (prefab == null)
                {
                    try { prefab = FindTowerPrefab(ts.PrefabName); } catch { }
                    if (prefab == null) { ModLog.W("[Settle] " + tag + "：补建失败，缺预制体 " + ts.PrefabName); continue; }
                    ModLog.I("[Settle] " + tag + " 预制体从塔表外找到：" + ts.PrefabName);
                }
                var mtmRaw = Singleton<MapTowerManager>.Instance;
                if (mtmRaw == null) { ModLog.W("[Settle] " + tag + "：没有 MapTowerManager，补建跳过 " + ts.PrefabName); continue; }
                ModLog.I("[Settle] " + tag + " 补建 " + ts.PrefabName + " @" + pos.x.ToString("0.00") + "," + pos.y.ToString("0.00"));
                GameObject go = null;
                try { go = mtmRaw.BuildTower(prefab, pos, false, false); }
                catch (System.Exception ex) { ModLog.W("[Settle] " + tag + "：BuildTower 炸了 " + ts.PrefabName + " " + ex.GetType().Name + " " + ex.Message); continue; }
                if (go == null) { ModLog.W("[Settle] " + tag + "：BuildTower 返回 null " + ts.PrefabName + " @" + pos.x.ToString("0.00") + "," + pos.y.ToString("0.00")); continue; }
                var nt = go.GetComponent<Tower>();
                if (nt != null) used.Add(nt);
                pairs.Add((go, ts));
                built++;
              }
              catch (System.Exception ex)
              {
                  ModLog.W("[Settle] " + tag + "：处理 " + ts.PrefabName + " 时炸了 " + ex.GetType().Name + " " + ex.Message);
              }
            }

            // 场上多出来的塔（关卡重载时自己长回来的那批）要清掉：留着就是同一格两座塔，
            // 血量和等级还是关卡初始值。认领优先，剩下的才删。
            int extra = 0;
            foreach (var t in live)
            {
                if (t == null || used.Contains(t)) continue;
                // 太阳塔本体不在 s.Towers 里（它是单独一份 snap.SunTower），别当多余清掉
                if (_ownedTowers.Contains(t.GetInstanceID())) continue;
                extra++;
                ModLog.I("[Settle] " + tag + " 删多余 " + t.gameObject.name + " @" + t.transform.position.x.ToString("0.00") + "," + t.transform.position.y.ToString("0.00"));
                try { Object.Destroy(t.gameObject); } catch { }
            }

            try { ApplyTowerFields(pairs); }
            catch (System.Exception e) { ModLog.W("[Settle] " + tag + "：写回状态异常 " + e.Message); }

            int relayer = 0;
            foreach (var (go, _) in pairs)
                if (go != null) { var t = go.GetComponent<Tower>(); if (t != null && t.gameObject.layer == DeathLayer) relayer++; }
            ModLog.I("[Settle] " + tag + "：认领 " + adopted + " 座、补建 " + built + " 座、场上多余 " + extra + " 座（快照 " + s.Towers.Count + " 座）尸体层=" + relayer);
        }

        /// <summary>
        /// 只有"太阳塔本体"才走特殊路径（它由关卡自己创建，MapTowerManager 建它会 NRE）。
        /// 注意不能用 Contains：MiniSunTower 也含 "SunTower"，以前就是因为这个把迷你日光塔
        /// 一并跳过了 —— 4 座塔读档后凭空消失，还不打一行日志。
        /// </summary>
        static bool IsSunTowerBody(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return false;
            var n = prefabName.Replace("(Clone)", "").Trim();
            return n == "SunTower";
        }

        static List<(GameObject go, TowerInstance snap)> RebuildTowersPhase1(Snapshot s)
        {
            var list = new List<(GameObject, TowerInstance)>();
            // ★ 有的关卡（尤其 mod 关卡）把塔直接摆在地图里：读档重载关卡时它们会自己长回来。
            //   这时再 BuildTower 一份就是同一格两座塔（实测 12 座变 22 座）。
            //   所以先按位置认领"关卡自己生成的那座"，认领到就复用它，不再新建。
            ModLog.I("[Tower] 开始重建 " + s.Towers.Count + " 座");
            foreach (var ts in s.Towers)
            {
                GameObject prefab;
                try { prefab = ResolveTowerTemplate(ts); }
                catch (System.Exception ex)
                {
                    ModLog.W("[Tower] 解析预制体炸了 " + ts.PrefabName + ": " + ex.GetType().Name + " " + ex.Message);
                    continue;
                }
                if (prefab == null)
                {
                    ModLog.W($"[Tower] 预制体缺失: {ts.PrefabName}（存档里这座塔会被丢掉）");
                    continue;
                }

                var pos = new Vector3(ts.Object.PosX, ts.Object.PosY, 0f);

                // ① 先试"复用原实例"：身份保住了，对象图之外的 mod 状态自动继续有效
                // 太阳塔由关卡自己创建，MapTowerManager 建它必炸（实测 NRE）：场上已有就认领，没有就交给 snap.SunTower。
                if (IsSunTowerBody(ts.PrefabName))
                {
                    var liveSun = Object.FindObjectOfType<SunTower>();
                    if (liveSun != null)
                    {
                        ObjectRegistry.RegisterLoaded(ts.Id, liveSun);
                        _ownedTowers.Add(liveSun.GetInstanceID());   // 别在对账里被当多余清掉
                        list.Add((liveSun.gameObject, ts));
                        SharedTwin++;
                    }
                    continue;
                }

                var live = (Plugin.ReuseLiveObjects.Value && !DisableReuse) ? TakeParked(ts) : null;
                if (live != null)
                {
                    var rgo = live.gameObject;
                    try { rgo.transform.position = pos; rgo.SetActive(true); }
                    catch (System.Exception ex) { ModLog.W("[Reuse] 复用激活失败 " + ts.PrefabName + ": " + ex.Message); }
                    if (ReusedLive < 4) ModLog.I("[Reuse] " + ts.PrefabName + " pos=" + pos.x + "," + pos.y + " 激活=" + rgo.activeSelf + " 层级父=" + (rgo.transform.parent == null ? "null" : rgo.transform.parent.name));
                    ObjectRegistry.RegisterLoaded(ts.Id, live);
                    list.Add((rgo, ts));
                    ReusedLive++;
                    continue;
                }

                // 同一格叠了多座同型塔时（灰白里程 8-1 的 NotMiniSunTower 就是两座重合），
                // 位置认领只能认到其中一座；剩下那座如果再建一次，读档就会多出塔来。
                // 这里把"位置+名字都对得上、只是已经被认领过"的活塔也算命中，直接共用，不再新建。
                var twin = FindTwin(ts, pos);
                if (twin != null)
                {
                    ObjectRegistry.RegisterLoaded(ts.Id, twin);
                    list.Add((twin.gameObject, ts));
                    SharedTwin++;
                    continue;
                }

                GameObject go;
                try { go = Singleton<MapTowerManager>.Instance.BuildTower(prefab, pos, false, false); }
                catch (System.Exception ex)
                {
                    ModLog.W("[Tower] BuildTower 炸了 " + ts.PrefabName + " @(" + pos.x.ToString("0.00") + "," + pos.y.ToString("0.00") + "): " + ex.GetType().Name + " " + ex.Message);
                    continue;
                }
                RebuiltNew++;

                // 快照模板是一次性的：复制完立刻毁掉。否则它会以"多出来的一座塔"混进
                // FindObjectsOfType<Tower>() —— 诊断会多算一座，关卡结算也可能因此永远清不掉。
                if (HierarchyBuilder.IsTemplateRoot(prefab))
                {
                    try { Object.DestroyImmediate(prefab); } catch { }
                }

                if (go == null) continue;

                var built = go.GetComponent<Tower>();
                ObjectRegistry.RegisterLoaded(ts.Id, built);
                if (built != null) _ownedTowers.Add(built.GetInstanceID());
                list.Add((go, ts));
            }

            DropLeftoverParked();
            ModLog.I("[Tower] 重建 " + list.Count + "/" + s.Towers.Count
                + " 复用原实例=" + ReusedLive + " 新建=" + RebuiltNew + " 共用同格=" + SharedTwin + " 弃置=" + ParkedDropped
                + "  " + TemplateRegistry.Diag());
            return list;
        }

        /// <summary>
        /// 只调基类 Enemy.Init，绕开 mod 子类的 override。
        /// 理由：TruthCircal 这类子类的 Init 会顺手 SpawnWalls() 重建一圈围墙，
        /// 而围墙本身也是一只一只 Enemy（EnemyWall）躺在存档里、会被单独还原 ——
        /// 再让子类造一遍等于凭空多一套，而且它的 SpawnWalls 在重建上下文里会
        /// 在 Enemy.SetColor（enemyVisual 为空）处空引用。
        /// 反射调用基类的 MethodInfo 是非虚派发，等价于 base.Init。
        /// </summary>
        static void InvokeBaseInit(Enemy enemy, Vector3 pos, List<TargetPosition> targets)
        {
            var m = typeof(Enemy).GetMethod("Init", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null, new[] { typeof(Vector3), typeof(float), typeof(List<TargetPosition>), typeof(int), typeof(bool), typeof(bool) }, null);
            if (m == null) { enemy.Init(pos, 1f, targets, 0, false, false); return; }
            if (enemy.GetType() != typeof(Enemy) && m.GetBaseDefinition() == m)
                m.Invoke(enemy, new object[] { pos, 1f, targets, 0, false, false });
            else
                enemy.Init(pos, 1f, targets, 0, false, false);
        }

        /// <summary>
        /// Enemy.Init 里会 SetColor → enemyVisual.SetColor，enemyVisual 为空就空引用。
        /// 重建出来的对象常常没有这个组件（它不是游戏自己实例化出来的），
        /// 这里找一个现成的当"供体"：优先自己子树里的，其次场上任意一只敌人的，最后现场补一个并抄字段。
        /// </summary>
        static bool EnsureEnemyVisual(Enemy enemy)
        {
            var t = typeof(Enemy);
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var f = t.GetField("enemyVisual", F);
            if (f == null) return true;
            if (f.GetValue(enemy) as Object != null) return true;

            var vt = f.FieldType;
            var own = enemy.GetComponentInChildren(vt, true) as Component;
            if (own != null) { f.SetValue(enemy, own); return true; }

            Component donor = null;
            foreach (var e in Object.FindObjectsOfType<Enemy>())
            {
                if (e == null || ReferenceEquals(e, enemy)) continue;
                var v = f.GetValue(e) as Component;
                if (v != null) { donor = v; break; }
            }
            if (donor == null) return false;

            var made = enemy.gameObject.AddComponent(vt);
            foreach (var df in vt.GetFields(F))
            {
                if (df.IsStatic) continue;
                try { df.SetValue(made, df.GetValue(donor)); } catch { }
            }
            foreach (var dp in vt.GetProperties(F))
            {
                if (!dp.CanRead || !dp.CanWrite) continue;
                try { dp.SetValue(made, dp.GetValue(donor, null), null); } catch { }
            }
            f.SetValue(enemy, made);
            ModLog.I("[Enemy] " + enemy.GetType().Name + " 补了一个 " + vt.Name + "（抄自 " + donor.gameObject.name + "）");
            return true;
        }

        static string Trim(string s0, int n) { return string.IsNullOrEmpty(s0) || s0.Length <= n ? s0 : s0.Substring(0, n); }

        /// <summary>Init 抛 NRE 时把可能的两个坑都说清楚：enemyData 为空，还是难度配置缺失。</summary>
        static string DiagnoseInitNre(Enemy enemy)
        {
            var sb = new System.Text.StringBuilder();
            var f = typeof(Enemy).GetField("enemyData", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            var ed = f?.GetValue(enemy);
            sb.Append(ed == null ? " · enemyData=空" : " · enemyData=" + ((Object)ed).name);
            try
            {
                var gdm = Singleton<GameDataManager>.Instance;
                var cm = Singleton<ConstManager>.Instance;
                if (gdm != null && cm != null && cm.gameConstConfig != null)
                {
                    var diff = gdm.LevelDifficulty;
                    var cfg = cm.gameConstConfig.GetDifficultyConfig(diff);
                    sb.Append(" · 难度=").Append(diff).Append(cfg == null ? " 的配置=空" : " 的配置=有");
                }
                else sb.Append(" · GameDataManager/ConstManager 缺");
            }
            catch (System.Exception e) { sb.Append(" · 诊断失败 " + e.GetType().Name); }
            return sb.ToString();
        }

        /// <summary>
        /// Init 走不通（mod 关卡里常见）时自己把 Init 做的关键几件事补上：
        /// 位置、强度倍率、路径表、计数。血量/状态由后面的字段还原负责。
        /// </summary>
        static void ManualInitEnemy(Enemy enemy, Vector3 pos, List<TargetPosition> fallback)
        {
            try
            {
                enemy.transform.position = pos;
                var t = typeof(Enemy);
                const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                var fRate = t.GetField("strengthMulRate", F);
                if (fRate != null) { try { fRate.SetValue(enemy, 1f); } catch { } }
                var fTargets = t.GetField("targetList", F);
                if (fTargets != null) { try { fTargets.SetValue(enemy, fallback); } catch { } }
                var fCount = t.GetField("currentCount", F);
                if (fCount != null) { try { fCount.SetValue(enemy, 0); } catch { } }
                var go = enemy.gameObject;
                if (!go.activeSelf) go.SetActive(true);
            }
            catch (System.Exception e) { ModLog.W("[Enemy] 手工初始化也失败: " + e.GetType().Name + " " + e.Message); }
        }

        /// <summary>
        /// 敌人身上没有 enemyData 时按存档里的资源名补一个（先借场上同类，再按名字找资产）。
        /// 不补的话 Enemy.Init 会在 UseStrengthMulRate 里空引用。
        /// </summary>
        static bool EnsureEnemyData(Enemy enemy, EnemyInstance es)
        {
            var f = typeof(Enemy).GetField("enemyData", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (f == null) return true;
            // 注意：必须用 Unity 的 == 判断。地图包卸载/重载时这些数据资产会被销毁，
            // 托管引用还在（!= null 为真），Unity 却认为它是 null —— 直接拿去用就是
            // UseStrengthMulRate 里的 NullReferenceException（实测踩过）。
            var cur0 = f.GetValue(enemy) as Object;
            if (cur0 != null) return true;
            object hit = null;
            if (!string.IsNullOrEmpty(es.DataName))
            {
                foreach (var a in Resources.FindObjectsOfTypeAll(f.FieldType))
                {
                    var o = a as Object;
                    if (o != null && o.name == es.DataName) { hit = o; break; }
                }
            }
            foreach (var e in Object.FindObjectsOfType<Enemy>())
            {
                if (e == null || ReferenceEquals(e, enemy)) continue;
                var d = f.GetValue(e) as Object;
                if (d == null) continue;
                if (string.IsNullOrEmpty(es.DataName) || d.name == es.DataName) { hit = d; break; }
            }
            if (hit == null && !string.IsNullOrEmpty(es.DataName))
            {
                foreach (var a in Resources.FindObjectsOfTypeAll(f.FieldType))
                {
                    var o = a as Object;
                    if (o != null && o.name == es.DataName) { hit = o; break; }
                }
            }
            if (hit == null)
            {
                foreach (var a in Resources.FindObjectsOfTypeAll(f.FieldType))
                {
                    var o = a as Object;
                    if (o != null) { hit = o; break; }
                }
                if (hit != null) ModLog.W($"[Enemy] {es.DataName} 找不到对应数据资源，退了同类型的一个（{((Object)hit).name}）");
            }
            if (hit == null) return false;
            f.SetValue(enemy, hit);
            return true;
        }

        /// <summary>Init 失败（mod 自定义类型在重建上下文里造附属物会空引用）的敌人，等画面稳定后再试一次。</summary>
        static readonly List<(Enemy enemy, Vector3 pos, List<TargetPosition> targets)> _pendingEnemyInit = new List<(Enemy, Vector3, List<TargetPosition>)>();

        /// <summary>晚一点重新 Init 一次：池子/视觉组件就位后，mod 自己的 SpawnWalls 那步才有机会成功。</summary>
        public static void RetryPendingEnemyInits(string tag)
        {
            if (_pendingEnemyInit.Count == 0) return;
            int ok = 0, still = 0;
            foreach (var it in _pendingEnemyInit.ToArray())
            {
                if (it.enemy == null) continue;
                try { InvokeBaseInit(it.enemy, it.pos, it.targets); ok++; }
                catch (System.Exception e)
                {
                    still++;
                    ManualInitEnemy(it.enemy, it.pos, it.targets);
                    if (still == 1) ModLog.W("[Enemy] " + tag + " 重试 Init 仍失败 " + it.enemy.GetType().Name + "（" + e.GetType().Name + "），保留手工初始化");
                }
            }
            _pendingEnemyInit.Clear();
            ModLog.I("[Enemy] " + tag + " 重试 Init：" + ok + " 只成功，" + still + " 只仍失败");
        }

        /// <summary>这一轮读档里"由我还原出来"的敌人实例ID。驱动拿它区分"还原的"和"关卡自己新刷的"。</summary>
        public static readonly HashSet<int> RestoredEnemyIds = new HashSet<int>();

        /// <summary>
        /// 同一个物体上挂了两个 Enemy 派生组件时，多出来的那个是个没初始化过的空壳（hp=0、无数据），
        /// 会以"第二个 TruthCircal"的身份出现在清单里。只保留真身，多余的直接销毁。
        /// </summary>
        static int DedupeEnemyComponents(List<(GameObject go, EnemyInstance snap)> list)
        {
            int removed = 0;
            foreach (var (go, _) in list)
            {
                if (go == null) continue;
                var comps = go.GetComponentsInChildren<Enemy>(true);
                if (comps.Length <= 1) continue;
                Enemy keep = null;
                foreach (var c in comps) if (c != null && c.enemyData != null) { keep = c; break; }
                if (keep == null) keep = comps[0];
                foreach (var c in comps)
                {
                    if (c == null || c == keep) continue;
                    ModLog.W("[Enemy] 销毁重复敌组件 " + c.GetType().Name + " @" + go.name + "（hp=" + SafeHp(c) + " 数据=" + (c.enemyData == null ? "无" : c.enemyData.name) + "）");
                    try { Object.Destroy(c); removed++; } catch { }
                }
            }
            return removed;
        }

        static string SafeHp(Enemy e) { try { return e.Health.ToString("0.#"); } catch { return "?"; } }

        /// <summary>
        /// 第三方剧情弹窗插件（MTDStoryPopup）在我们静默重入关卡后，会按"进入关卡就补播当前时段的事件"
        /// 把剧情卡片再弹一遍——存档时明明是关着的。这里把它的抑制窗口往后推，并在揭幕后关掉多余的弹窗。
        /// 用类型名找，不引用它的程序集；没有这个插件就静默跳过。
        /// </summary>
        public static void SuppressStoryReplay(string tag)
        {
            // 【踩过】上一版按 "类型名含 InfoPanel/StoryPopup 就 SetActive(false)" 清理残留，
            // 结果把 BepInEx_Manager（插件宿主）给关了，整局被搞乱。这里只做一件事：
            // 找到剧情弹窗插件实例，把它的抑制窗口往后推，别的对象一律不碰。
            // 真正管用的是补丁：它的重放由 ReplayOpening 协程驱动，没有对外开关。
            int hit = 0;
            try
            {
                foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    var t = mb.GetType();
                    if (t.Name != "StoryPopupPlugin") continue;
                    var f = t.GetField("SuppressWindow", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (f == null || f.FieldType != typeof(float)) { ModLog.I("[UI] " + tag + " 剧情弹窗插件没有 SuppressWindow 字段（找到实例但没字段）"); continue; }
                    if (f.IsLiteral) continue;   // 它是 const（实测 Cannot set a constant field），真正管用的是补丁
                    try { f.SetValue(f.IsStatic ? null : (object)mb, Time.unscaledTime + 60f); hit++; }
                    catch (System.Exception ef) { ModLog.W("[UI] " + tag + " 写 SuppressWindow 失败：" + ef.GetType().Name + " " + ef.Message); }
                }
            }
            catch { }
            if (hit > 0) ModLog.I("[UI] " + tag + " 剧情弹窗抑制窗口已推后（" + hit + " 个插件实例）");
        }

        /// <summary>
        /// 第三方剧情弹窗插件会在进入关卡时重放开场剧情。存档时它是关着的，读档后不该自己弹出来。
        /// 直接给它的协程打补丁会把读档流程卡死（实测 LoadLevel 之后就停住），
        /// 所以改成"弹出来之后我们自己关掉"：调用本体 InfoPanelController.ClosePanel()。
        /// 只有存档时确实是关着的才关。
        /// </summary>
        /// <summary>读档窗口内是否要压掉本体的剧情信息面板（存档时是关着的才置 true）。</summary>
        public static bool SuppressInfoPanel;
        /// <summary>压制保险丝：到点无论发生什么都放开，避免某次读档中途失败后一直吞剧情卡片。</summary>
        static float _suppressUntil;

        public static void RestoreInfoPanel(Snapshot snap, string tag, bool release = true)
        {
            if (snap == null) { SuppressInfoPanel = false; return; }
            // 只有最后一轮（揭幕前复查）才解除压制：早解除的话剧情插件会在之后几帧再弹一次
            if (release) SuppressInfoPanel = false;
            try
            {
                MonoBehaviour ctrl = null;
                foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    if (mb.GetType().Name == "InfoPanelController") { ctrl = mb; break; }
                }
                if (ctrl == null) return;
                var t = ctrl.GetType();
                var f = t.GetField("panelExsit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                bool open = false;
                if (f != null) { try { open = (bool)f.GetValue(ctrl); } catch { } }
                if (!open) return;
                if (snap.InfoPanelOpen) { ModLog.I("[UI] " + tag + " 剧情面板存档时就是开的，保留"); return; }
                var m = t.GetMethod("ClosePanel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (m == null) { ModLog.W("[UI] " + tag + " 没有 ClosePanel 方法，关不掉剧情面板"); return; }
                m.Invoke(ctrl, null);
                ModLog.I("[UI] " + tag + " 关掉读档后自行弹出的剧情面板");
            }
            catch (System.Exception e) { ModLog.W("[UI] " + tag + " 关剧情面板失败：" + e.GetType().Name + " " + e.Message); }
        }

        /// <summary>读某个 MonoBehaviour 的私有 bool 字段（按类型名找实例）。</summary>
        static bool ReadPrivateBool(string typeName, string fieldName)
        {
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                var t = mb.GetType();
                if (t.Name != typeName) continue;
                var f = t.GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (f == null) return false;
                try { return (bool)f.GetValue(mb); } catch { return false; }
            }
            return false;
        }

        /// <summary>
        /// 读档后核对「键盘是不是被面板锁住了」。
        /// 依据 ExportedProject/Assets/Scripts/Assembly-CSharp/KeyBoardManager.cs：
        ///   Update() 里所有按键事件都要过 !IgnoreInput（Esc 除外），
        ///   而 IgnoreInput=true 只有三处：InfoPanelController.CreatePanel、
        ///   LevelMenuController.OpenPanel、PreparePanelController.OpenSelectPanel。
        /// 谁开了没关，1/2/3/4 选卡、空格开战就全哑（实测读档后按 4 无反应）。
        /// 收尾对一次账：锁着但三个面板其实都没开 ⇒ 放开。
        /// </summary>
        /// <summary>
        /// 存档时已经开战、但读档后还停在"预备"（玩家没点过「开始游戏」）⇒
        /// 调游戏自己的 CallEndSelectTowerEvent，走和「开始游戏」按钮同一条流程，无缝进战斗。
        /// 反过来：存档时是预备态，就保持预备（建造栏留着）。
        /// </summary>
        public static void EnterMatchState(Snapshot snap, string tag)
        {
            try
            {
                if (snap == null) return;
                var lsm = Singleton<LevelStateManager>.Instance;
                if (lsm == null) { ModLog.W("[流程] " + tag + " 找不到 LevelStateManager"); return; }
                int cur = (int)lsm.CurrentLevelState;
                int want = snap.LevelState;
                // 1=Preparation（玩家还没点开始游戏）、0=None（刚静默载入还没进入任何状态）都算"没开始"
                if (want == 2 && (cur == 1 || cur == 0))
                {
                    ModLog.I("[流程] " + tag + " 存档时已开战、当前停在预备 ⇒ 走游戏自己的开始游戏流程（CallEndSelectTowerEvent）");
                    try { LevelEventHander.CallEndSelectTowerEvent(false); }
                    catch (System.Exception e) { ModLog.W("[流程] 开始游戏调用失败: " + e.GetType().Name + " " + e.Message); }
                    ModLog.I("[流程] " + tag + " 调用后关卡状态=" + (int)lsm.CurrentLevelState
                        + "（1=Preparation 2=Fight）");
                }
                else
                {
                    ModLog.I("[流程] " + tag + " 关卡状态 存档=" + want + " 当前=" + cur + " ⇒ 不需要切换");
                }
            }
            catch (System.Exception e) { ModLog.W("[流程] " + tag + " 状态对齐失败：" + e.GetType().Name + " " + e.Message); }
        }

        public static void ReconcileInputBlock(string tag)
        {
            try
            {
                var kbm = Singleton<KeyBoardManager>.Instance;
                if (kbm == null) { ModLog.W("[输入] " + tag + " 找不到 KeyBoardManager"); return; }
                bool ignore = kbm.IgnoreInput;
                bool infoOpen = ReadPrivateBool("InfoPanelController", "panelExsit");
                bool menuOpen = ReadPrivateBool("LevelMenuController", "menuExsit");
                bool selectOpen = ReadPrivateBool("PreparePanelController", "panelExsit");
                if (ignore && !infoOpen && !menuOpen && !selectOpen)
                {
                    kbm.IgnoreInput = false;
                    kbm.IgnoreESC = false;
                    ModLog.W("[输入] " + tag + " 键盘锁着但剧情面板/暂停菜单/选塔面板都没开 ⇒ 放开 IgnoreInput（否则 1-4、空格全哑）");
                }
                else
                {
                    ModLog.I("[输入] " + tag + " 键盘锁=" + ignore + " 剧情面板=" + infoOpen + " 暂停菜单=" + menuOpen + " 选塔面板=" + selectOpen);
                }
            }
            catch (System.Exception e) { ModLog.W("[输入] " + tag + " 对账失败：" + e.GetType().Name + " " + e.Message); }
        }

        public static void ArmSuppressionFuse(float seconds) { _suppressUntil = Time.unscaledTime + seconds; }

        /// <summary>关卡是不是已经结束（Win/Lose）。结束时绝不能继续压剧情卡片，否则过关流程会卡住。</summary>
        public static bool LevelIsOver()
        {
            try
            {
                var ls = Singleton<LevelStateManager>.Instance;
                if (ls == null) return false;
                var st = ls.CurrentLevelState.ToString();
                return st == "Win" || st == "Lose";
            }
            catch { return false; }
        }

        /// <summary>立刻放开剧情卡片压制（关卡结束、读档揭幕、保险丝到点都走这里）。</summary>
        public static void ReleaseInfoSuppression(string why)
        {
            if (!SuppressInfoPanel) return;
            SuppressInfoPanel = false;
            ModLog.I("[UI] 放开剧情卡片压制（" + why + "）");
        }

        /// <summary>每帧调用：压制窗口超时就自动放开（读档失败/协程没跑完也不会一直拦）。</summary>
        public static void FuseSuppression()
        {
            if (!SuppressInfoPanel) return;
            if (Time.unscaledTime < _suppressUntil) return;
            SuppressInfoPanel = false;
            ModLog.W("[UI] 剧情卡片压制超时自动放开");
        }

        static List<(GameObject go, EnemyInstance snap)> RebuildEnemiesPhase1(Snapshot s)
        {
            var list = new List<(GameObject, EnemyInstance)>();
            _levelPrefabsBuilt = false;          // 每轮读档重新取一次关卡敌人表
            var fallback = GetPathTargets();     // 兜底：稍后会被字段恢复覆盖成各自原来的路径

            int missPrefab = 0, missPool = 0, missComp = 0, bareBuilt = 0, usedTemp = 0, initFail = 0, bareNoData = 0, overrodeInit = 0;
            int velWant = 0, velWrote = 0, velNoRb = 0, velZeroAfter = 0, velThrow = 0;
            string firstMiss = null, firstInitFail = null;
            _tempPrefabs.Clear();
            _pendingEnemyInit.Clear();
            RestoredEnemyIds.Clear();

            foreach (var es in s.Enemies)
            {
                // 没有 enemyData 的（mod 的围墙这类，是运行时现造的，场景里根本没有同名预制体）：
                // 按对象名找不到就别硬借一个"同 C# 类型"的预制体 —— 实测 TruthCircalWall_0 会被
                // 换成 BossCircalWall2（别人的墙），名字/来源池/外观全错，hp 虽然对但看着是别的墙。
                // 宁可现搭空壳，再用快照里的组件把外观/数值灌回来。
                if (!es.HadData && FindEnemyPrefabByGoName(es.GoName, es.DataName) == null)
                {
                    var bareWall = BuildBareEnemy(es);
                    if (bareWall != null)
                    {
                        if (!string.IsNullOrEmpty(es.GoName)) bareWall.name = es.GoName;   // 名字也还原，别叫 "EnemyWall(裸)"
                        list.Add((bareWall, es));
                        bareBuilt++;
                        RestoredEnemyIds.Add(bareWall.GetInstanceID());
                        continue;
                    }
                }
                var prefab = ResolveEnemyTemplate(es);
                if (prefab == null)
                {
                    // 预制体彻底拿不到时（mod 自定义敌人：pack 体的预制体没加载、
                    // mod 自己的注册链断在半路），按存下来的组件类型名现搭一个空壳。
                    // 这样"类型 + 位置 + 数值"至少能回来，而不是整只消失。
                    var bare = BuildBareEnemy(es);
                    if (bare != null)
                    {
                        list.Add((bare, es));
                        bareBuilt++;
                        continue;
                    }
                    missPrefab++; if (firstMiss == null) firstMiss = es.PrefabName; continue;
                }

                // 模板层现搭出来的对象本身就是一只完整的敌人（不是资产、也不常驻）。
                // 再丢进池子 GetObject 会克隆出第二只，而"模板本体"会留在原点不动 ——
                // 实测就是读档后同一只敌人变成两份（一份在存档位置 hp=0，一份在 (0,0) hp 正确）。
                // 所以这类对象直接当敌人用。
                GameObject go;
                // 模板层建出来的对象挂在 LevelSaveRuntimeTemplates 下（那个根是常驻的），
                // 光看"是不是常驻"会把它当合法预制体 → 池子克隆一只、本体留原地 ⇒ 一存变两只。
                if (IsTemplateSource(prefab) && !IsUnderTemplateRoot(prefab))
                    go = Singleton<PoolManager>.Instance.GetObject(prefab);
                else
                {
                    go = prefab;
                    usedTemp++;
                    _tempPrefabs.Add(prefab);
                    if (!go.activeSelf) go.SetActive(true);
                }
                if (go == null) { missPool++; continue; }

                // 敌人的 Enemy 组件不一定挂在预制体根节点上（根可能只是个空壳），
                // 所以取组件要往子节点找；取根节点当"预制体"给 GetObject。
                var enemy = go.GetComponent<Enemy>() ?? go.GetComponentInChildren<Enemy>(true);
                if (enemy == null) { missComp++; continue; }
                {
                    var allE = go.GetComponentsInChildren<Enemy>(true);
                    if (allE.Length > 1)
                    {
                        var names = "";
                        foreach (var ee in allE) names += ee.GetType().Name + "@" + ee.gameObject.name + " " + (ee.enemyData == null ? "无数据" : ee.enemyData.name) + ";";
                        ModLog.W($"[Enemy] 建出来就有 {allE.Length} 个 Enemy 组件：{es.TypeName}/{es.GoName} → {names}");
                    }
                }

                var pos = new Vector3(es.Object.PosX, es.Object.PosY, 0f);
                // mod 关卡里现搭/复用的敌人可能没有 enemyData（预制体不是游戏自己实例化的），
                // 而 Enemy.Init → UseStrengthMulRate 会直接读它 ⇒ NullReferenceException，
                // 一只就把整个「重建敌人」步骤打死。先补 enemyData，再 Init，并且单只失败不连累其它。
                // 存档时它本来就没有 enemyData（mod 的"墙"这类）⇒ 不要硬塞一个别人的数据，
                // 也不调 Init（Init 必然在 UseStrengthMulRate 里空引用），直接手工摆。
                if (!es.HadData)
                {
                    ManualInitEnemy(enemy, pos, fallback);
                    {
                        var allE2 = go.GetComponentsInChildren<Enemy>(true);
                        ModLog.I($"[Enemy] 墙类 ManualInit 后敌组件=" + allE2.Length + "（" + es.GoName + "）");
                    }
                    list.Add((go, es));
                RestoredEnemyIds.Add(go.GetInstanceID());
                    bareNoData++;
                    continue;
                }
                EnsureEnemyVisual(enemy);
                // mod 的自定义敌人常常 override Init 去"顺手造附属物"（TruthCircal 会 SpawnWalls）。
                // 反射 Invoke 仍是虚派发，绕不开它；而附属物本来就在存档里各占一条，再让子类造一遍
                // 既是重复、又会在 Enemy.SetColor（新生成的对象没有 EnemyVisual）里空引用。
                // 所以：凡是被子类 override 的 Init，一律不调，直接手工初始化 + 后面按字段还原。
                var initM = enemy.GetType().GetMethod("Init", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (initM != null && initM.DeclaringType != typeof(Enemy))
                {
                    ManualInitEnemy(enemy, pos, fallback);
                    overrodeInit++;
                    list.Add((go, es));
                RestoredEnemyIds.Add(go.GetInstanceID());
                    continue;
                }
                if (!EnsureEnemyData(enemy, es)) { if (firstInitFail == null) firstInitFail = es.DataName; }
                try { InvokeBaseInit(enemy, pos, fallback); }
                catch (System.Exception exInit0)
                {
                    var exInit = exInit0 is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : exInit0;
                    initFail++;
                    if (firstInitFail == null) firstInitFail = es.DataName + ":" + exInit.GetType().Name;
                    ModLog.W($"[Enemy] Init 失败 {es.DataName}/{es.TypeName}/{enemy.GetType().FullName}（{exInit.GetType().Name}: {exInit.Message}）{DiagnoseInitNre(enemy)}；改走手工初始化\n{Trim(exInit.ToString(), 900)}");
                    ManualInitEnemy(enemy, pos, fallback);
                    _pendingEnemyInit.Add((enemy, pos, fallback));
                    list.Add((go, es));
                RestoredEnemyIds.Add(go.GetInstanceID());
                    continue;
                }

                // Init 会把刚体动量清掉，所以动量必须在 Init 之后写回，
                // 否则"存盘时正在跑"的敌人读档后全部从零速起步（实测三只都变成 0.18）。
                if (es.Object.HasRbVel)
                {
                    velWant++;
                    var rb = go.GetComponent<Rigidbody2D>() ?? enemy.GetComponent<Rigidbody2D>();
                    if (rb == null) { velNoRb++; }
                    else
                    {
                        try
                        {
                            rb.velocity = new Vector2(es.Object.RbVelX, es.Object.RbVelY);
                            rb.angularVelocity = es.Object.RbAngularVel;
                            velWrote++;
                            if (rb.velocity.sqrMagnitude < 0.0001f && (es.Object.RbVelX * es.Object.RbVelX + es.Object.RbVelY * es.Object.RbVelY) > 0.0001f)
                            {
                                velZeroAfter++;
                                if (velZeroAfter == 1)
                                    ModLog.W($"[Enemy] 速度写完立刻归零：{enemy.GetType().Name} 想要=({es.Object.RbVelX:0.###},{es.Object.RbVelY:0.###}) 刚体={rb.name} type={rb.bodyType} 冻结={(rb.constraints)} 运动={rb.isKinematic}");
                            }
                        }
                        catch (System.Exception ev) { velThrow++; if (velThrow == 1) ModLog.W("[Enemy] 写速度抛异常 " + ev.GetType().Name + " " + ev.Message); }
                    }
                }

                ObjectRegistry.RegisterLoaded(es.Id, enemy);
                list.Add((go, es));
                RestoredEnemyIds.Add(go.GetInstanceID());
            }

            // 用剩的模板对象（被当成敌人的那些除外）当场销毁，别留在场上当"幽灵"。
            foreach (var tp in _tempPrefabs)
            {
                if (tp == null) continue;
                bool used = false;
                foreach (var (gg, _) in list) if (gg == tp) { used = true; break; }
                if (!used) Object.Destroy(tp);
            }
            _tempPrefabs.Clear();

            int deduped = DedupeEnemyComponents(list);
            ModLog.I("[Enemy] 清理重复敌组件 " + deduped + " 个");
            ModLog.I($"[Enemy] 速度 想要回填={velWant} 写入={velWrote} 无刚体={velNoRb} 写完归零={velZeroAfter} 异常={velThrow}");
            ModLog.I($"[Enemy] 重建 {list.Count}/{s.Enemies.Count} 模板直用={usedTemp} 空壳建={bareBuilt} 预制体缺={missPrefab} 池缺={missPool} 组件缺={missComp} 首个缺失={firstMiss ?? "-"} 出生列表={Singleton<LevelSpawnManager>.Instance?.EnemySpawnList?.Count ?? -1} 关卡敌人表={GetLevelEnemyPrefabs().Count} {TemplateRegistry.Diag()} {StableId.Diag()}");

            return list;
        }

        // ---------- 场景对象重绑 ----------

        static readonly HashSet<object> _alreadyMatched = new HashSet<object>();

        static void RebindSceneObjects(List<SceneObjRef> refs)
        {
            if (refs == null) return;

            var targets = new List<TargetPosition>(Object.FindObjectsOfType<TargetPosition>());
            var spawns = new List<EnemySpawnpoint>(Object.FindObjectsOfType<EnemySpawnpoint>());

            const float tolerance = 0.1f;
            _alreadyMatched.Clear();
            ModLog.I($"[重绑] 引用 {refs.Count} 条：场上 TargetPosition={targets.Count} EnemySpawnpoint={spawns.Count}");

            int matchedCount = 0;
            var pending = new List<SceneObjRef>();
            foreach (var r in refs)
            {
                object match = null;

                if (r.TypeName == "TargetPosition")
                    match = FindClosest(targets, r, tolerance);
                else if (r.TypeName == "EnemySpawnpoint")
                    match = FindClosest(spawns, r, tolerance);

                if (match != null && !_alreadyMatched.Contains(match))
                {
                    ObjectRegistry.RegisterLoaded(r.Id, match);
                    _alreadyMatched.Add(match);
                    matchedCount++;
                }
                else pending.Add(r);   // 稍后按"坐标完全相同就共用一个对象"再试一次
            }

            // 【实测】纯本体 6-8 就有 6 条对不上：那些路径点/出生点在场景里**坐标完全一样**
            // （多段路共用拐点、多个刷怪点叠在一起），按位置认领时第一个把对象占了，
            // 第二个找不到未占用的、于是那条引用解析成 null（敌人 targetList 里就是空的）。
            // 这些对象彼此等价，共用一个实例没有副作用，所以这里补一轮"允许复用"的匹配。
            int reused = 0;
            foreach (var r in pending)
            {
                object again = null;
                if (r.TypeName == "TargetPosition") again = FindClosest(targets, r, 0.05f);
                else if (r.TypeName == "EnemySpawnpoint") again = FindClosest(spawns, r, 0.05f);
                if (again != null)
                {
                    ObjectRegistry.RegisterLoaded(r.Id, again);
                    matchedCount++;
                    reused++;
                    continue;
                }
                float nd = 999f; string np = "-"; bool taken = false;
                if (r.TypeName == "TargetPosition") Nearest(targets, r, out nd, out np, out taken);
                else if (r.TypeName == "EnemySpawnpoint") Nearest(spawns, r, out nd, out np, out taken);
                else nd = -1f;
                ModLog.W($"无法匹配场景对象: {r.TypeName} @ ({r.X},{r.Y}) 最近距离={nd:0.###} 最近位置={np}");
            }
            if (reused > 0) ModLog.I($"[重绑] 其中 {reused} 条与已有对象坐标重合，已按共用同一对象绑定");
            ModLog.I($"[重绑] 成功 {matchedCount}/{refs.Count}，没匹配上的 {refs.Count - matchedCount} 条（场上 TargetPosition={targets.Count} EnemySpawnpoint={spawns.Count}）");
        }

        /// <summary>诊断用：最近的那个场景对象（不管有没有被占用）。</summary>
        static object Nearest<T>(List<T> list, SceneObjRef r, out float dist, out string pos, out bool taken) where T : Component
        {
            dist = 999f; pos = "-"; taken = false;
            object best = null;
            foreach (var c in list)
            {
                if (c == null) continue;
                var p = c.transform.position;
                float d = Mathf.Abs(p.x - r.X) + Mathf.Abs(p.y - r.Y) + Mathf.Abs(p.z - r.Z);
                if (d < dist)
                {
                    dist = d; best = c; pos = $"({p.x:0.##},{p.y:0.##})";
                }
            }
            if (best != null) taken = _alreadyMatched.Contains(best);
            return best;
        }

        static T FindClosest<T>(List<T> list, SceneObjRef r, float tol) where T : Component
        {
            T best = null;
            float bestDist = tol;

            foreach (var c in list)
            {
                if (c == null) continue;
                var p = c.transform.position;
                float d = Mathf.Abs(p.x - r.X) + Mathf.Abs(p.y - r.Y) + Mathf.Abs(p.z - r.Z);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = c;
                }
            }
            return best;
        }

        static readonly AccessTools.FieldRef<Bullet, float> _bExistTimeSet = AccessTools.FieldRefAccess<Bullet, float>("exsitTime");
        static readonly Dictionary<string, EnemyStateData_SO> _enemyStateCache = new Dictionary<string, EnemyStateData_SO>();

        /// <summary>按坐标认领发射这颗子弹的塔（塔在子弹之前重建，格子坐标基本唯一）。</summary>
        static Tower FindTowerNear(float x, float y)
        {
            Tower best = null;
            float bestD = 0.6f;
            foreach (var t in Object.FindObjectsOfType<Tower>())
            {
                if (t == null) continue;
                var p = t.transform.position;
                var d = Mathf.Max(Mathf.Abs(p.x - x), Mathf.Abs(p.y - y));
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        /// <summary>按资源名找回子弹携带的敌人状态（EnemyStateData_SO 是共享资源，不会随关卡卸载）。</summary>
        static EnemyStateData_SO FindEnemyState(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (_enemyStateCache.TryGetValue(name, out var cached)) return cached;
            EnemyStateData_SO found = null;
            try
            {
                foreach (var so in Resources.FindObjectsOfTypeAll<EnemyStateData_SO>())
                    if (so != null && so.name == name) { found = so; break; }
            }
            catch { }
            _enemyStateCache[name] = found;
            if (found == null) ModLog.W("[Bullet] 找不到敌人状态资源 " + name + "，这颗子弹的状态按 prefab 默认");
            return found;
        }

        /// <summary>
        /// 不走 Init 的兜底还原：直接摆位置 + 写回抓到的组件字段。
        /// 只对"Init 会炸"的 mod 子弹用；普通子弹 Init 成功就走了正常路径。
        /// </summary>
        static bool TryRawRestoreBullet(Bullet bullet, BulletInstance bs)
        {
            try
            {
                var go = bullet.gameObject;
                go.transform.position = new Vector3(bs.Object.PosX, bs.Object.PosY, bs.Object.PosZ);
                if (bullet.rigidbody2D != null) bullet.rigidbody2D.velocity = new Vector2(bs.VelX, bs.VelY);
                int applied = 0;
                if (bs.Object.Components != null)
                {
                    foreach (var cs in bs.Object.Components)
                    {
                        if (cs == null || string.IsNullOrEmpty(cs.TypeKey)) continue;
                        var comp = go.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().Name == cs.TypeName);
                        if (comp == null) continue;
                        try { UniversalSerializer.Restore(comp, cs.Fields); applied++; } catch { }
                    }
                }
                ModLog.W("[Bullet] " + go.name + ".Init 失败 ⇒ 走兜底还原（位置+字段，写了 " + applied + " 个组件，不调 Init）");
                return true;
            }
            catch (System.Exception e)
            {
                ModLog.W("[Bullet] 兜底还原也失败: " + e.Message);
                return false;
            }
        }

        /// <summary>按类型名找一座场上的塔（最近的）。</summary>
        static Tower FindTowerByType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            foreach (var t in Object.FindObjectsOfType<Tower>())
                if (t != null && t.GetType().Name == typeName) return t;
            return null;
        }

        /// <summary>兜底：随便找一座塔，只为让 Init 里的 tower.xxx 不炸。</summary>
        static Tower FindNearestTower()
        {
            foreach (var t in Object.FindObjectsOfType<Tower>()) if (t != null) return t;
            return null;
        }

        static List<(GameObject go, BulletInstance snap)> RebuildBulletsPhase1(Snapshot s)
        {
            var list = new List<(GameObject, BulletInstance)>();
            var failed = new Dictionary<string, int>();

            foreach (var bs in s.Bullets)
            {
                var prefab = ResolveBulletTemplate(bs);
                if (prefab == null) continue;

                var go = Singleton<PoolManager>.Instance.GetObject(prefab);
                if (go == null) continue;

                var bullet = go.GetComponent<Bullet>();
                if (bullet == null) continue;

                try
                {
                    var pos = new Vector3(bs.Object.PosX, bs.Object.PosY, 0f);
                    var vel = new Vector2(bs.VelX, bs.VelY);

                    // 把子弹的"身份"也交回去：伤害/穿透/反弹/飞行计时/携带状态/发射它的塔。
                    // 只给位置和速度的话，这发子弹打人不掉血（以前就是这么还原的）。
                    var owner = bs.HasOwner ? FindTowerNear(bs.OwnerX, bs.OwnerY) : null;
                    // mod 子弹（极引导轨塔等）的 Init 会直接解引用 tower，owner 为空就 NRE、这颗子弹被丢掉。
                    // 坐标找不到就按"发射它的塔的类型"再找一次最近的同型塔。
                    if (owner == null && !string.IsNullOrEmpty(bs.OwnerType)) owner = FindTowerByType(bs.OwnerType);
                    if (owner == null && bs.HasOwner) owner = FindNearestTower();
                    var state = FindEnemyState(bs.EnemyStateName);

                    // ★ 逐颗包起来：mod 自定义子弹（例如玉兔塔 BunnyTowerBullet）的 Init 会在
                    //   内部解引用它自己的资源，读档时那是空的，一抛异常就会把整个还原流程打断，
                    //   后面的特效/界面/状态/相机全都不执行 —— 表现出来就像"读档只还原了一半"。
                    bullet.Init(owner, pos, vel, bs.AttackPower, bs.PenetrationTimes, bs.BounceTimes, bs.FlyingTime, state, bs.StateTime);
                    if (bs.ExistTime >= 0f) _bExistTimeSet(bullet) = bs.ExistTime;

                    if (bullet.rigidbody2D != null) bullet.rigidbody2D.velocity = vel;

                    ObjectRegistry.RegisterLoaded(bs.Id, bullet);
                    list.Add((go, bs));
                }
                catch (System.Exception e)
                {
                    var n = go.name;
                    failed.TryGetValue(n, out var c);
                    failed[n] = c + 1;
                    // ★ 兜底：mod 自定义子弹的 Init 会解引用自己的东西（读档时是空的），抛出来就把这颗子弹丢了。
                    //   与其丢掉，不如把物体摆回存档位置、把抓到的字段写回去，让它按自己的逻辑接着跑。
                    //   极引导轨塔（MegaCastTower）那颗"飞在高空等轰炸"的子弹就是这种情况。
                    if (TryRawRestoreBullet(bullet, bs))
                    {
                        try { ObjectRegistry.RegisterLoaded(bs.Id, bullet); } catch { }
                        list.Add((go, bs));
                        continue;
                    }
                    try { Singleton<PoolManager>.Instance.PushObject(go); } catch { }
                    if (c == 0)
                        ModLog.W($"[Bullet] {n}.Init 抛异常，跳过这颗子弹（同类会合并计数）: {e.GetType().Name} {e.Message}\n"
                            + (e.StackTrace != null ? string.Join(" | ", (e.StackTrace ?? "").Split('\n')) : "(无栈)"));
                }
            }

            if (failed.Count > 0)
                ModLog.W("[Bullet] 跳过 " + string.Join("，", new List<string>(System.Linq.Enumerable.Select(failed, kv => kv.Key + "x" + kv.Value))) + "（其余照常还原）");
            else
                ModLog.I($"[Bullet] 重建 {list.Count}/{s.Bullets.Count}");

            return list;
        }

        /// <summary>
        /// 读档后 2 秒内逐帧唤醒刚体。
        /// 为什么需要：还原出来的敌人/子弹是从池子里重新激活的，物理引擎把它们判定为"静止"并休眠；
        /// 只在实际拿到所有权的那一刻 WakeUp 一次不够——下一帧引擎又会把没速度的刚体睡回去，
        /// 而 Enemy.OnMoving 写 velocity 对休眠刚体无效 ⇒ 表现为"读档后敌人一格不走"。
        /// 这里只做唤醒（不改速度/位置），不改变游戏逻辑。
        /// </summary>
        internal static float NudgeUntil = -1f;
        static int _nudged;

        internal static void Nudge()
        {
            if (Time.realtimeSinceStartup > NudgeUntil) return;
            int n = 0;
            foreach (var e in Object.FindObjectsOfType<Enemy>())
            {
                if (e == null) continue;
                var rb = e.GetComponent<Rigidbody2D>();
                if (rb == null) continue;
                if (rb.IsSleeping()) { rb.WakeUp(); n++; }
            }
            foreach (var b in Object.FindObjectsOfType<Bullet>())
            {
                if (b == null) continue;
                var rb = b.GetComponent<Rigidbody2D>();
                if (rb == null) continue;
                if (rb.IsSleeping()) { rb.WakeUp(); n++; }
            }
            if (n > 0) _nudged += n;
        }

        internal static int NudgedCount { get { return _nudged; } }

        // ---------- Phase 2 ----------

        static void ApplyTowerFields(List<(GameObject go, TowerInstance snap)> list)
        {
            foreach (var (go, snap) in list)
            {
                ComponentSnapshotter.RestoreFields(go, snap.Object);

                var tower = go.GetComponent<Tower>();
                if (tower == null) continue;

                // TowerData 为空的塔会让 Tower.MaxHealth / UpdateTowerState 每帧空引用（实测能直接把塔诊断打死）。
                // 认不出它的数据就宁可不要这座塔，也不能把一颗每帧崩的雷放进场景。
                if (tower.TowerData == null)
                {
                    ModLog.W("[Restore] 塔 " + (snap != null ? snap.PrefabName : "?") + " 的 TowerData 还原失败 ⇒ 丢弃这座塔（留痕）");
                    try { Object.Destroy(go); } catch { }
                    continue;
                }

                // BuildTower 造出来的永远是本体形态：等级/重铸外观由子类的 OnUpgrade 决定
                // （例如 ArrowTower 在 level>=4 且 repack==2 时换 upgrade3B）。只写 level 字段不会生效。
                //
                // ★ LockedTower 必须跳过：它的 OnUpgrade 只做一件事 —— 把私有字段 destroy 置 true，
                //   下一帧 Update 里就 OnEnterDeath() → MapTowerManager.DelTower(pos) → Destroy(gameObject)。
                //   实测 7-8B：读档前 88 座（LockedTower×37），读档后 51 座、名称分布里 LockedTower 全没了。
                //   这 37 座是"未解锁槽位"的占位塔，删掉等于把锁全开了（地图边界/可建造范围也跟着变）。
                //   它的外观与等级无关，本来也不需要形态应用。
                if (!(tower is LockedTower))
                {
                    try { tower.OnUpgrade(tower.Level, tower.ReapckType); }
                    catch (System.Exception e)
                    {
                        ModLog.W($"[Restore] 塔形态应用失败 {tower.TowerData?.towerName}: {e.Message}");
                    }
                }

                RefreshTowerIcon(tower);

                // currentStateList 一旦是 null，Tower.UpdateTowerState 会每帧空引用。
                if (ReflectionCache.Tower_States(tower) == null)
                    ReflectionCache.Tower_States(tower) = new List<CurrentTowerState>();

                // 层必须跟着状态走。字段里已经把 towerActiveState 写成 Death，可是这座塔是
                // BuildTower 现造的，落地就在 Tower 层；而全脚本里写层的只有 Tower.OnEnterDeath
                // 与 OnExitDeath 两处 —— 光写状态不会有人替它挪层。不补这一步，读档后尸体停在
                // Tower 层：治疗水晶族按 Tower 层索敌 ⇒ 锁着尸体一直放技能（GainHp 对 Death 塔
                // 直接 return，治不动也停不下来），复活水晶族按 DeathTower 层索敌 ⇒ 看不见尸体。
                // 这条规则只修"尸体/活塔的层与状态错位"，其余层一概不碰（见 SyncTowerLayer）。
                RebindIconRefs(tower);
                SyncTowerLayer(tower);
                ApplyDeathVisual(tower);
            }
        }

        /// <summary>
        /// 把塔图标按恢复好的 TowerData 重新设一遍。
        /// 原版 Tower.Awake 只在实例化那一刻做这件事：
        ///     __instance.IconImage.GetComponent&lt;SpriteRenderer&gt;().sprite = __instance.TowerData.iconSprite;
        /// 而读档是「先 BuildTower 建对象、再 ApplyTowerFields 恢复字段」——
        /// Awake 跑的时候 TowerData 还是 prefab 默认值，等字段换回存档里的数据，没人再去设图标。
        /// 结果就是塔图标/边框停在默认或空白。这里补上那一步。
        /// 注意：不要去全场景扫 Sprite 认图（实测会把进程内存吃到 15GB 后卡死），
        /// 直接用 TowerData 自己带的引用就行。
        /// </summary>
        static void RefreshTowerIcon(Tower tower)
        {
            try
            {
                if (tower == null) return;
                var td = tower.TowerData;
                if (td == null || td.iconSprite == null) return;

                var icon = tower.transform.Find("Icon");
                if (icon != null)
                {
                    var sr = icon.GetComponent<SpriteRenderer>();
                    if (sr != null && sr.sprite != td.iconSprite) sr.sprite = td.iconSprite;
                }
            }
            catch (System.Exception e)
            {
                ModLog.W("[Restore] 图标重设失败 " + e.GetType().Name + " " + e.Message);
            }
        }

        /// <summary>
        /// 重建 MapTowerManager 的占用表（`towermap_Name` / `towermap_Tower` / `MapTowers`）。
        /// 为什么必须做：`MapTowerManager.CanBuild` 的三个条件里，最后一个是
        /// `Towermap_Type[y, x] == string.Empty`，而 `Towermap_Type` 就是 `towermap_Name` 的别名
        /// （Class1.cs:17480 / 17717）。这张表是**运行时状态**，关卡载入时由 `Init` 按当时的塔填一次，
        /// 我们的快照里没有它 —— 读档后塔是我们自己摆的、表还停在那次 Init 的"空格"状态，
        /// 于是"看起来已经有塔的格子"仍然可建（cris 报的"塔在视觉位置上可建在不可建造的瓦片上"）。
        /// 游戏自己有 <c>Init(Tower[])</c> 能从活塔整体重建，直接用它，别手工往数组里写。
        /// </summary>
        public static void RebuildTowerOccupancy(string tag)
        {
            var mtm = Singleton<MapTowerManager>.Instance;
            var md = Singleton<MapDataManager>.Instance;
            if (mtm == null || md == null)
            {
                ModLog.W("[占用] " + tag + "：MapTowerManager/MapDataManager 没就绪，跳过");
                return;
            }
            try
            {
                var towers = UnityEngine.Object.FindObjectsOfType<Tower>();
                mtm.ResetData();                   // MapTowers 字典必须清空，否则 AddTower 会往里重复追加
                mtm.Init(towers);
                int filled = 0;
                var map = mtm.Towermap_Type;
                if (map != null) { foreach (var s in map) if (s != null && s.Length > 0) filled++; }
                ModLog.I("[占用] " + tag + "：按场上 " + towers.Length + " 座塔重建占用表，占用格=" + filled
                    + " 类型=" + mtm.MapTowers.Count + " 种");
            }
            catch (System.Exception e)
            {
                ModLog.W("[占用] " + tag + " 重建失败: " + e.GetType().Name + " " + e.Message);
            }
        }

        static void ApplyEnemyFields(List<(GameObject go, EnemyInstance snap)> list)
        {
            // 路径表只取一次：下面每个敌人如果发现自己那份"路径点全是已销毁引用"，就整体换成这一份
            List<TargetPosition> livePath = null;
            int pathFixed = 0;
            int pathAligned = 0;

            foreach (var (go, snap) in list)
            {
                ComponentSnapshotter.RestoreFields(go, snap.Object);
                ForceEnemyVitals(go, snap);

                // ★ 路径索引必须落在列表范围内：读档时如果路径表被重排过（见 GetPathTargets 第 2 条），
                //   存档里的 currentCount 可能越界，Boss* 那种 targetList[idx] 会直接抛异常。
                var en = go.GetComponent<Enemy>() ?? go.GetComponentInChildren<Enemy>(true);
                if (en != null)
                {
                    // ★ 存档里那份 targetList 是"对象引用"，跨关卡重载后指向的 TargetPosition 已经被销毁，
                    //   而 ComponentSnapshotter 会把它原样写回去 ⇒ 列表长度对、每一格都是死的。
                    //   mod 敌人（FrostShardling/CrystalWarden）重写 GetNextPos 时会直接 .radio 空引用，
                    //   表现是敌人定在原地抖，日志刷 [EXC] Enemy.Update。
                    var cur = ReflectionCache.Enemy_TargetList(en);
                    bool anyDead = cur == null || cur.Count == 0;
                    if (!anyDead)
                        foreach (var t in cur) if (t == null) { anyDead = true; break; }
                    if (anyDead)
                    {
                        if (livePath == null) livePath = GetPathTargets();
                        if (livePath.Count > 0)
                        {
                            ReflectionCache.Enemy_TargetList(en) = new List<TargetPosition>(livePath);
                            pathFixed++;
                        }
                    }

                    // ★ 光把索引夹进范围还不够：路径表是重建的，索引含义跟着变。
                    //   Enemy 的 currentCount 语义是"现在正朝哪个点走"（targetPosition = targetList[currentCount]），
                    //   存档里那个索引在新表上可能指着身后 ⇒ 读档后敌人掉头往回走。
                    //   所以按"敌人当前坐标离哪个点最近"重新对齐，并把 targetPosition 一起写对。
                    var tl = ReflectionCache.Enemy_TargetList(en);
                    int n = tl != null ? tl.Count : 0;
                    if (n > 0)
                    {
                        int saved = ReflectionCache.Enemy_PathIdx(en);
                        var p = en.transform.position;
                        int best = 0; float bestD = float.MaxValue;
                        for (int i = 0; i < n; i++)
                        {
                            if (tl[i] == null) continue;
                            float d = ((Vector2)tl[i].transform.position - (Vector2)p).sqrMagnitude;
                            if (d < bestD) { bestD = d; best = i; }
                        }
                        int idx = best;
                        // 更好的依据：存档里敌人的 targetPosition 是"它当时正朝哪儿走"（Vector3，不随关卡销毁失效）。
                        // 把它贴到最近的那个路径点上，得到的索引就是它原本要去的点，比"离谁近"精确一档。
                        var savedTarget = ReflectionCache.Enemy_Target(en);
                        if (savedTarget.sqrMagnitude > 0.0001f)
                        {
                            int t = 0; float td = float.MaxValue;
                            for (int i = 0; i < n; i++)
                            {
                                if (tl[i] == null) continue;
                                float d = ((Vector2)tl[i].transform.position - (Vector2)savedTarget).sqrMagnitude;
                                if (d < td) { td = d; t = i; }
                            }
                            idx = t;
                        }
                        else if (saved >= 0 && saved < n && tl[saved] != null)
                        {
                            float ds = ((Vector2)tl[saved].transform.position - (Vector2)p).sqrMagnitude;
                            if (ds <= bestD * 1.44f) idx = saved;      // 差得不多就以存档为准
                        }
                        ReflectionCache.Enemy_PathIdx(en) = idx;
                        if (tl[idx] != null) ReflectionCache.Enemy_Target(en) = tl[idx].transform.position;
                        pathAligned++;
                    }
                }

                // ★ 必须唤醒刚体：从池子里取出的敌人其 Rigidbody2D 是"睡着"的（物理引擎对静止超过
                //   0.5 秒的刚体自动休眠）。休眠状态下 Enemy.FixedUpdate → OnMoving 写 velocity 也不生效，
                //   表现就是"读档后敌人一格不走"（用户报的"没有移动"）。simulated 也一并确保打开。
                var rb = go.GetComponent<Rigidbody2D>() ?? go.GetComponentInChildren<Rigidbody2D>(true);
                if (rb != null)
                {
                    rb.simulated = true;
                    rb.WakeUp();
                }
            }

            if (pathFixed > 0)
                ModLog.I($"[Enemy] 路径表修复 {pathFixed}/{list.Count}（存档里的路径点引用已失效，改用本关活着的路径点）");
            if (pathAligned > 0)
                ModLog.I($"[Enemy] 路径索引按位置对齐 {pathAligned}/{list.Count}");
        }

        static void ApplyBulletFields(List<(GameObject go, BulletInstance snap)> list)
        {
            foreach (var (go, snap) in list)
            {
                ComponentSnapshotter.RestoreFields(go, snap.Object);
                var bullet = go.GetComponent<Bullet>();
                var vel = new Vector2(snap.VelX, snap.VelY);

                // 剩余寿命必须在「组件字段还原」之后再写一次：字段还原会把 exsitTime 写回抓拍值，
                // 但子弹 Init 之后的时序里它被重置成满值时，就会变成"这发子弹永远不会到期消失"，
                // 同时拖尾播种算出 age=寿命-剩余=0，直接跳过 ⇒ 读档后没有拖尾。两处症状同一个根。
                if (bullet != null && snap.ExistTime >= 0f)
                {
                    try
                    {
                        _bExistTimeSet(bullet) = snap.ExistTime;
                        float life = AccessTools.FieldRefAccess<Bullet, float>("bulletExsitTime")(bullet);
                        ModLog.I("[子弹] 剩余寿命写回 " + snap.ExistTime.ToString("0.000")
                            + " / 寿命 " + life.ToString("0.000") + "（年龄 " + Mathf.Max(0f, life - snap.ExistTime).ToString("0.000") + "s）");
                    }
                    catch (System.Exception e) { ModLog.W("[子弹] 剩余寿命写回失败: " + e.Message); }
                }

                var rb = go.GetComponent<Rigidbody2D>();
                if (rb != null)
                {
                    rb.simulated = true;
                    rb.WakeUp();
                    rb.velocity = vel;   // 速度不写回去，子弹就是"停在原地但还在飞"
                }

                if (Plugin.RestoreTrail.Value) SeedTrail(bullet, go, vel);
            }
        }

        /// <summary>
        /// 重建子弹拖尾。
        /// 为什么需要：TrailRenderer 的轨迹是**逐帧生成的顶点历史**，不是可序列化的状态；
        /// 而游戏自己的 Bullet.Init() 里有一句 trailRenderer.Clear() ⇒ 无论怎么还原，
        /// 读档那一帧尾巴一定是空的，要等它自己飞满 TrailRenderer.time（实测约 0.2 秒）才长回来。
        /// 玩家看到的就是"子弹没有拖尾"。
        /// 做法：按当前速度反推，把尾巴点沿反方向按 time 均匀铺一遍，再补上当前位置。
        /// 子弹是直线飞行的，直线尾巴与真实轨迹同形 —— 这条不是近似；
        /// 只会拐弯的弹（反弹/追踪）在读档那一瞬可能有个折角，下一帧就被真实采样覆盖。
        /// </summary>
        /// <summary>拖尾播种统计（供驱动诊断读，证明播种真的发生了，而不是靠子弹自己飞出来的）。</summary>
        internal static int SeedBullets, SeedPoints, SeedSkippedNew;
        internal static void ResetSeedStats() { SeedBullets = 0; SeedPoints = 0; SeedSkippedNew = 0; }

        static void SeedTrail(Bullet bullet, GameObject go, Vector2 vel)
        {
            var tr = (bullet != null && bullet.trailRenderer != null) ? bullet.trailRenderer : go.GetComponent<TrailRenderer>();
            if (tr == null) return;
            // exsitTime 是**剩余寿命倒计时**（Init 时 = bulletExsitTime，OnFlying 每帧减 deltaTime），
            // 不是"已经飞了多久"。年龄要拿总时长减它 —— 反向读会让刚出膛的弹显示成"飞了很久"。
            float age0 = 0f;
            if (bullet != null)
            {
                float life = AccessTools.FieldRefAccess<Bullet, float>("bulletExsitTime")(bullet);
                float remain = AccessTools.FieldRefAccess<Bullet, float>("exsitTime")(bullet);
                age0 = Mathf.Max(0f, life - remain);
            }
            SeedTrailAt(tr, tr.transform.position, vel, age0);
        }

        /// <summary>
        /// 按"已经飞了多久"铺拖尾。抽出来是为了能单独验（驱动步骤 拖尾试），
        /// 不用真的等一颗子弹飞起来才敢说这段算对了。
        /// </summary>
        internal static void SeedTrailAt(TrailRenderer tr, Vector3 p, Vector2 vel, float age)
        {
            if (tr == null) return;
            try
            {
                tr.enabled = true;
                tr.emitting = true;
                tr.Clear();

                float T = tr.time;          // 尾巴覆盖的时间长度（游戏预制体里配的）
                float speed = vel.magnitude;
                if (T <= 0.001f || speed <= 0.01f) return;

                // 拖尾长度 = 这发子弹**已经飞了多久**（上限才是 TrailRenderer.time）。
                // 以前一律按满长铺：刚出膛的子弹会被画出一条它根本还没走过的尾迹，
                // 飞了一小段的也会被画成"整条都在"。exsitTime 就是出膛后的计时，用它。
                if (age <= 0.001f) { SeedSkippedNew++; return; }   // 刚生成：尾迹本来就该是空的，交给它自己长
                float tail = Mathf.Min(age, T);

                // 点数按 TrailRenderer 自己的取样间距来铺：游戏那条尾巴是"每隔 minVertexDistance
                // 才记一个点"，按 60Hz 硬铺会画出比原版密得多的尾巴（长度对、观感不对）。
                float spacing = tr.minVertexDistance;
                int n = spacing > 0.001f
                    ? Mathf.Clamp(Mathf.RoundToInt(speed * tail / spacing), 2, 32)
                    : Mathf.Clamp(Mathf.RoundToInt(tail * 60f), 2, 24);
                var dir = vel / speed;
                for (int k = n; k >= 1; k--)            // 先补最老的，再补最新的
                {
                    float back = tail * (k / (float)n); // 秒 → 世界单位 = 速度 × 秒
                    tr.AddPosition(p - (Vector3)(dir * (speed * back)));
                }
                tr.AddPosition(p);
                SeedBullets++;
                SeedPoints += n + 1;
                if (SeedBullets <= 6)
                    ModLog.I("[拖尾] 尾长=" + tail.ToString("0.000") + "s 年龄=" + age.ToString("0.000")
                        + "s 点=" + (n + 1) + " 速=" + speed.ToString("0.0"));
            }
            catch (System.Exception e)
            {
                ModLog.W("[Restore] 拖尾重建失败: " + e.Message);
            }
        }

        // ---------- 读档自检日志 ----------

        static void LogDiag(List<(GameObject go, TowerInstance snap)> towers,
                            List<(GameObject go, EnemyInstance snap)> enemies,
                            List<(GameObject go, BulletInstance snap)> bullets)
        {
            try
            {
                if (towers.Count > 0)
                {
                    var t0 = towers[0].go.GetComponent<Tower>();
                    if (t0 != null)
                        ModLog.I($"[Diag] 塔0 {t0.TowerData?.towerName} Lv={t0.Level} HP={t0.Health}/{t0.MaxHealth} 状态={t0.TowerActiveState}");

                    // 全部塔的等级一次性打出来，便于和存档逐座对照
                    var lv = new System.Text.StringBuilder();
                    foreach (var (tgo, _) in towers)
                    {
                        var tt = tgo.GetComponent<Tower>();
                        lv.Append(tt != null ? tt.Level : -1).Append(',');
                    }
                    ModLog.I($"[Diag] 塔等级=[{lv}]");
                }

                if (enemies.Count > 0)
                {
                    int nullPath = 0;
                    foreach (var (go, _) in enemies)
                    {
                        var e = go.GetComponent<Enemy>();
                        if (e != null && ReflectionCache.Enemy_TargetList(e) == null) nullPath++;
                    }
                    var e0 = enemies[0].go.GetComponent<Enemy>();
                    if (e0 != null)
                        ModLog.I($"[Diag] 敌0 {e0.enemyData?.enemyType} HP={e0.Health}/{e0.MaxHealth} 路径点={ReflectionCache.Enemy_TargetList(e0)?.Count ?? -1} idx={ReflectionCache.Enemy_PathIdx(e0)} | 路径为空的敌人={nullPath}/{enemies.Count}");
                }

                if (bullets.Count > 0)
                {
                    var b0 = bullets[0].go.GetComponent<Bullet>();
                    if (b0 != null)
                    {
                        var tr = b0.GetComponent<TrailRenderer>();
                        ModLog.I($"[Diag] 弹0 {b0.gameObject.name} 状态={b0.BulletState} 塔={ReflectionCache.Bullet_Tower(b0)?.TowerData?.towerName ?? "null"} trail={(tr != null)} 场地={b0.rigidbody2D?.velocity}");
                    }
                }
            }
            catch (System.Exception e) { ModLog.W("[Diag] " + e.Message); }
        }

        // ---------- 攻击恢复 ----------

        /// <summary>
        /// 把冷却进度写回塔，并逐座核对写到没写进去。
        /// 顺序必须在这里：塔字段那一步之后、ResumeAttack 之前 —— 早于 Init 会被游戏覆写，
        /// 晚于 ResumeAttack 则协程已经按错误状态跑起来了。
        /// </summary>
        static int _timingOk, _timingBad, _timingNan;

        static bool Eq(float a, float b)
        {
            if (float.IsNaN(a) && float.IsNaN(b)) return true;
            if (float.IsNaN(a) || float.IsNaN(b)) return false;
            return Mathf.Abs(a - b) < 0.001f;
        }

        public static string TimingSummary => "冷却回填 一致=" + _timingOk + " 不一致=" + _timingBad + "（其中 NaN 原样保留=" + _timingNan + "）";

        static int _aliveLayer = int.MinValue, _deathLayer = int.MinValue;

        static int AliveLayer
        {
            get { EnsureLayers(); return _aliveLayer; }
        }

        static int DeathLayer
        {
            get { EnsureLayers(); return _deathLayer; }
        }

        static void EnsureLayers()
        {
            if (_aliveLayer != int.MinValue) return;
            _aliveLayer = LayerMask.NameToLayer("Tower");
            _deathLayer = LayerMask.NameToLayer("DeathTower");
            if (_aliveLayer < 0 || _deathLayer < 0)
                ModLog.W("[Tower] 场景里找不到 Tower / DeathTower 层，死亡塔层级校正不可用");
        }

        /// <summary>
        /// 游戏用 layer 区分活塔与尸体，而不是用状态：Tower.OnEnterDeath 把 GO 挪到 DeathTower 层
        /// （Tower.cs:652），Tower.ReviveTower 挪回 Tower 层（Tower.cs:679），碰撞体全程不关。
        /// 各塔的 TowerData.attackLayer 又直接按层筛（治疗水晶族 = Tower 层，复活水晶族 = DeathTower 层），
        /// 所以状态写完必须把层按状态校正一次，否则读档后：治疗水晶治尸体、复活水晶搜不到尸体。
        /// </summary>
        static bool SyncTowerLayer(Tower t)
        {
            if (t == null) return false;
            int alive = AliveLayer, dead = DeathLayer;
            if (alive < 0 || dead < 0) return false;
            var go = t.gameObject;
            if (go == null) return false;
            // 只修"尸活错位"这一个方向，别的一概不碰：
            // 活塔躺在任何非尸体层上都保持原样（塔的层在游戏里只有 towerLayer / deathTowerLayer
            // 两个来源，见 Tower.cs:652/679；全脚本里另两处 layer 写入属于 Cloud，不涉及塔），
            // 所以这条规则不可能把某个塔挪到它本不该在的层上，也就不会改变原版或别的 mod 的判定。
            if (t.TowerActiveState == TowerActiveState.Death)
            {
                if (go.layer == dead) return false;
                go.layer = dead;
                return true;
            }
            if (go.layer != dead) return false;
            go.layer = alive;
            return true;
        }

        /// <summary>
        /// 让"尸体"的图标也跟上死亡外观。原版是在 Tower.OnEnterDeath 里用 DOFade 把
        /// 根/IconOutline/Icon 三处一起淡到 deathAlpha、并把两个图标的 sortingLayerID 改成根图标的。
        /// 我们是把 state 直接写成 Death，不会走那个方法，于是根图标的 alpha 从快照还原成 0.25、
        /// 而两个图标子物体仍是 1 —— 看上去就是"塔暗了、图标还是亮的"。
        /// 只对已经是 Death 的塔生效，且值已经对了就不写（不跟正在跑的 tween 抢）。
        /// </summary>
        static readonly System.Reflection.FieldInfo _fiIconOutline =
            typeof(Tower).GetField("iconOutline", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.FieldInfo _fiIconImage =
            typeof(Tower).GetField("iconImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.FieldInfo _fiSpriteRenderer =
            typeof(Tower).GetField("spriteRenderer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        /// <summary>
        /// iconImage / iconOutline / spriteRenderer 是 Tower.Awake 里自己 Find 出来的缓存，死亡淡出
        /// （Tower.OnEnterDeath:644-651）只认这三个缓存。快照是按 UnityRef 名字记的，还原时若绑到了
        /// 别处的同名物体，淡出就淡在看不见的东西上——表现就是塔身暗了、图标还是亮的。
        /// 这里照 Awake 的原样就地重绑：Icon 子物体 / IconOutline 子物体 / 自身的 SpriteRenderer。
        /// </summary>
        static void RebindIconRefs(Tower t)
        {
            try
            {
                if (t == null) return;
                var outline = t.transform.Find("IconOutline");
                var icon = t.transform.Find("Icon");
                if (_fiIconOutline != null && outline != null) _fiIconOutline.SetValue(t, outline.gameObject);
                if (_fiIconImage != null && icon != null) _fiIconImage.SetValue(t, icon.gameObject);
                if (_fiSpriteRenderer != null) _fiSpriteRenderer.SetValue(t, t.GetComponent<SpriteRenderer>());
            }
            catch { }
        }

        static void ApplyDeathVisual(Tower t)
        {
            try
            {
                if (t == null || t.TowerActiveState != TowerActiveState.Death) return;
                var cfg = Singleton<ConstManager>.Instance;
                if (cfg == null || cfg.towerConstConfig == null) return;
                float alpha = cfg.towerConstConfig.deathAlpha;

                var root = t.GetComponent<SpriteRenderer>();
                var icons = new SpriteRenderer[2];
                var outline = t.transform.Find("IconOutline");
                var icon = t.transform.Find("Icon");
                if (outline != null) icons[0] = outline.GetComponent<SpriteRenderer>();
                if (icon != null) icons[1] = icon.GetComponent<SpriteRenderer>();

                if (root != null)
                {
                    var c = root.color;
                    if (!Mathf.Approximately(c.a, alpha)) { c.a = alpha; root.color = c; }
                }
                for (int i = 0; i < icons.Length; i++)
                {
                    var sr = icons[i];
                    if (sr == null) continue;
                    var c = sr.color;
                    if (!Mathf.Approximately(c.a, alpha)) { c.a = alpha; sr.color = c; }
                    if (root != null && sr.sortingLayerID != root.sortingLayerID) sr.sortingLayerID = root.sortingLayerID;
                }
            }
            catch { }
        }

        static void ApplyTowerTiming(Tower tower, TowerInstance snap)
        {
            if (tower == null || !snap.HasTiming) return;
            ReflectionCache.SetTowerStateTime(tower, snap.StateTime);
            ReflectionCache.Tower_AtkCd(tower) = snap.AttackCooldown;
            if (snap.ActiveState >= 0) ReflectionCache.Tower_ActiveState(tower) = (TowerActiveState)snap.ActiveState;
            SyncTowerLayer(tower);
            float st = ReflectionCache.Tower_StateTime(tower);
            float cd = ReflectionCache.Tower_AtkCd(tower);
            // NaN 也算"一致"：游戏自己把冷却算成了 NaN（墙类塔没攻击逻辑时常见），
            // 存档原样存下、原样写回，才是忠实还原；用差值比较会把它们全判成不一致。
            bool same = Eq(st, snap.StateTime) && Eq(cd, snap.AttackCooldown);
            if (same) _timingOk++; else _timingBad++;
            if (float.IsNaN(st) || float.IsNaN(snap.StateTime) || float.IsNaN(cd) || float.IsNaN(snap.AttackCooldown)) _timingNan++;
            if (_timingOk + _timingBad <= 6)
                ModLog.I("[Tower] 冷却回填 " + tower.gameObject.name + " 态=" + ReflectionCache.Tower_ActiveState(tower)
                    + " 档(态时=" + snap.StateTime.ToString("0.000") + " 冷却=" + snap.AttackCooldown.ToString("0.000") + ")"
                    + " 现(态时=" + st.ToString("0.000") + " 冷却=" + cd.ToString("0.000") + ")"
                    + (same ? " 一致" : " 不一致"));
        }

        static void ResumeAttack(Tower tower, TowerInstance snap)
        {
            if (tower == null || !snap.AttackInProgress) return;
            if (snap.ComboTime <= 0.001f) return;

            int completed = Mathf.FloorToInt(snap.CoroutineStartAge / snap.ComboTime);
            if (completed >= snap.ComboCountAtStart) return;

            int remaining = Mathf.Max(1, snap.ComboCountAtStart - completed - 1);
            float elapsedInCurrent = snap.CoroutineStartAge - completed * snap.ComboTime;
            float wait = Mathf.Max(0f, snap.ComboTime - elapsedInCurrent);

            tower.StartCoroutine(ResumeRoutine(tower, remaining, wait));
        }

        static System.Collections.IEnumerator ResumeRoutine(Tower tower, int remaining, float firstWait)
        {
            if (firstWait > 0.02f)
                yield return new WaitForSeconds(firstWait);

            if (tower == null || tower.TowerActiveState == TowerActiveState.Death) yield break;

            if (tower.TowerData.needTarget)
            {
                var lockTarget = ReflectionCache.Tower_LockTarget(tower);
                if (lockTarget == null)
                {
                    tower.TowerActiveState = TowerActiveState.SearchTarget;
                    yield break;
                }
            }

            ComboCountOverride.Set(tower, remaining);
            try { tower.StartCoroutine(tower.Attack()); }
            finally { ComboCountOverride.Clear(tower); }

            tower.TowerActiveState = TowerActiveState.Cooldown;
            tower.AttackCooldown = tower.AttackTime;
        }

        /// <summary>把"存档那一刻的游戏状态"搬回来：暂停/时间缩放、准备或战斗状态。</summary>
        /// <summary>
        /// 卡槽还原：把 currentTowerList 按存档顺序摆回去，再让预部署面板重建那排卡。
        /// 只写列表是不够的 —— 面板的按钮是"上次打开时建的"，不会再自己对齐。
        /// </summary>
        internal static GameObject FindTowerPrefabPublic(string name) { return FindTowerPrefab(name); }

        /// <summary>
        /// <summary>
        /// 把塔的锁定目标接回去。塔的 lockTarget 是 Transform 引用，读档后敌人是重建的新实例，
        /// 引用必断 ⇒ 塔下一帧 OnCoolDownState 判 TargetExsit(null) 失败 ⇒ 全体回 SearchTarget。
        /// 玩家看到的就是"读档的时候防御塔会重新索敌"（CRISPER 反馈）。
        /// 存档里按"敌人类型 + 坐标"记目标，这里认回同一只敌人。
        /// </summary>
        internal static void RestoreTowerLocks(Snapshot s)
        {
            if (s == null || s.TowerLocks == null || s.TowerLocks.Count == 0) return;
            var fLock = typeof(Tower).GetField("lockTarget", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (fLock == null) { ModLog.W("[锁定] 找不到 Tower.lockTarget 字段，跳过"); return; }

            var towers = Object.FindObjectsOfType<Tower>();
            var enemies = Object.FindObjectsOfType<Enemy>();
            int ok = 0, miss = 0;
            foreach (var l in s.TowerLocks)
            {
                Tower tw = null; float bd = 0.8f;
                foreach (var t in towers)
                {
                    if (t == null) continue;
                    var p = t.transform.position;
                    float d = Mathf.Max(Mathf.Abs(p.x - l.TowerX), Mathf.Abs(p.y - l.TowerY));
                    if (d < bd) { bd = d; tw = t; }
                }
                Enemy en = null; float be = 0.8f;
                foreach (var e in enemies)
                {
                    if (e == null) continue;
                    if (!string.IsNullOrEmpty(l.EnemyType) && e.GetType().Name != l.EnemyType) continue;
                    var p = e.transform.position;
                    float d = Mathf.Max(Mathf.Abs(p.x - l.EnemyX), Mathf.Abs(p.y - l.EnemyY));
                    if (d < be) { be = d; en = e; }
                }
                if (tw == null || en == null) { miss++; continue; }
                try { fLock.SetValue(tw, en.transform); ok++; } catch { miss++; }
            }
            // ★ 自愈：不管快照里有没有这座塔的锁定记录，只要 lockTarget 指向的是
            //   "活着但没有 Enemy 组件"的 Transform（错绑成塔自己/敌人子节点那种），就清空它并把
            //   攻击态打回索敌态。否则 game 的 OnAttackState 只查 TargetExsit（!= null && activeSelf），
            //   会一路走到 SpotlightCrystal.Attack 第 51 行 lockTarget.GetComponent<Enemy>().GainHp ⇒ 每帧 NRE。
            int healed = 0;
            foreach (var t in towers)
            {
                if (t == null) continue;
                try
                {
                    var lt = ReflectionCache.Tower_LockTarget(t);
                    if (lt == null) continue;
                    // 口径与守卫共用：只有"既不是敌人也不是塔"才算坏引用。以前这里只查 Enemy，
                    // 于是读档时把复活/治疗水晶族锁定的"塔"目标当成坏引用清掉（它们的目标本来就是塔）。
                    if (!LevelSaveMod.Patches.TowerTargetSanitizer.IsBadTarget(lt)) continue;
                    ReflectionCache.Tower_LockTarget(t) = null;
                    t.TowerActiveState = TowerActiveState.SearchTarget;
                    healed++;
                }
                catch { }
            }
            if (healed > 0) ModLog.W("[锁定] 清掉 " + healed + " 座塔的失效锁定目标（指向的对象没有 Enemy），并打回索敌态");

            ModLog.I("[读档] 塔的锁定目标：接回 " + ok + "/" + s.TowerLocks.Count + " 缺=" + miss
                + (ok > 0 ? "（不然读档后所有塔会当场重新索敌）" : ""));
        }

        /// 还原"当时点开的是哪座塔"：按存档里的位置认回那座塔，再走游戏自己的广播
        /// CursorEventHander.CallClickTowerEvent —— 详情页 / 升级面板 / 射程预览 / 出售按钮
        /// 各自都有自己的 currentTower，只有这条广播能一次把它们全对齐。
        /// 广播会播"点开"的缩放动画；黑幕还盖着，所以顺手把动画推到终态，
        /// 免得揭幕那一瞬玩家看见面板还在放大。
        /// </summary>
        internal static void RestoreSelectedTower(Snapshot s)
        {
            if (!s.HasSelectedTower) { ModLog.I("[选中] 存档时没有选中任何塔，跳过"); return; }

            Tower hit = null;
            float best = 0.6f;
            foreach (var t in Object.FindObjectsOfType<Tower>())
            {
                if (t == null || HierarchyBuilder.IsTemplate(t)) continue;
                float d = Mathf.Abs(t.transform.position.x - s.SelectedTowerX) + Mathf.Abs(t.transform.position.y - s.SelectedTowerY);
                if (d < best) { best = d; hit = t; }
            }
            if (hit == null) { ModLog.W("[选中] 找不到存档里选中的那座塔：" + s.SelectedTowerName); return; }

            try
            {
                CursorEventHander.CallClickTowerEvent(hit);
                ModLog.I("[选中] 已按位置选中：" + s.SelectedTowerName
                    + " @(" + s.SelectedTowerX.ToString("0.0") + "," + s.SelectedTowerY.ToString("0.0") + ") 偏差=" + best.ToString("0.00"));
            }
            catch (System.Exception e) { ModLog.W("[选中] 广播选中失败: " + e.Message); }

            // 面板动画推到终态（黑幕里完成，揭幕时已经是开好的样子）
            try
            {
                var ip = Object.FindObjectOfType<TowerInfoPanelController>();
                if (ip != null)
                {
                    ip.UpdatePanel(false);       // anime=false：直接给终值，不播放大动画
                    var rt = ip.rectTransform;
                    var startScale = AccessTools.FieldRefAccess<TowerInfoPanelController, Vector3>("startScale")(ip);
                    if (rt != null) rt.localScale = startScale;
                    ModLog.I("[选中] 详情页已推到终态：scale=" + (rt != null ? rt.localScale.ToString("0.00") : "?")
                        + " 面板在=" + AccessTools.FieldRefAccess<TowerInfoPanelController, bool>("panelExsit")(ip));
                }
            }
            catch (System.Exception e) { ModLog.W("[选中] 收尾动画失败: " + e.Message); }
        }

        static void RestoreCardSlots(Snapshot s)
        {
            if (s.CardSlots == null || s.CardSlots.Count == 0)
            {
                ModLog.I("[卡槽] 存档里没有卡槽数据（旧格式），跳过");
                return;
            }
            var gd = Singleton<GameDataManager>.Instance;
            if (gd == null) { ModLog.W("[卡槽] 没有 GameDataManager，跳过"); return; }

            var list = new List<GameObject>();
            int miss = 0;
            foreach (var name in s.CardSlots)
            {
                if (string.IsNullOrEmpty(name)) { miss++; continue; }
                var prefab = FindTowerPrefab(name);
                if (prefab == null) { miss++; ModLog.W("[卡槽] 找不到塔预制体: " + name); continue; }
                list.Add(prefab);
            }
            gd.CurrentTowerList = list;

            var names = new List<string>();
            foreach (var g in list) names.Add(g != null ? g.name : "null");
            ModLog.I("[卡槽] 还原 " + list.Count + " 格（缺 " + miss + "）：" + string.Join(",", names.ToArray()));

            try
            {
                var pp = Object.FindObjectOfType<PreparePanelController>();
                if (pp != null) { pp.Refresh(); ModLog.I("[卡槽] 预部署面板已刷新"); }
            }
            catch (System.Exception e) { ModLog.W("[卡槽] 刷新预部署面板失败: " + e.Message); }
        }

        static void RestoreGameState(Snapshot s)
        {
            try
            {
                var sm = Singleton<LevelStateManager>.Instance;
                // 只认"准备(1) / 战斗(2)"；0 是关卡刚加载的初值，写回去会让界面卡在准备态
                if (s.LevelState > 2)
                    ModLog.I("[流程] 存档是清场状态（" + s.LevelState + "），读档后按可玩状态继续，不写回 Win/Lose");
                // 但若玩家勾了"预备启动"，最终状态由 SlotLoader 最后一步统一决定，这里不许抢先写。
                if (SlotLoader.OptForcePrepare)
                    ModLog.I("[流程] 预备启动：跳过按存档写回关卡状态（" + s.LevelState + "），交给最后一步");
                else if (sm != null && s.LevelState >= 1 && s.LevelState <= 2)
                    sm.CurrentLevelState = (LevelState)s.LevelState;
                else if (s.LevelState != 0)
                    ModLog.W($"[Restore] 存档状态={s.LevelState} 非法，忽略");
            }
            catch (System.Exception e) { ModLog.W("[Restore] 状态恢复失败: " + e.Message); }

            // 管理器上的值类型开关（无敌 / 事件已清 / 选卡面板已开始）：以前完全没收，读档一律回默认
            Try("游戏开关", () => GameFlagIO.Apply(s.GameFlags));

            // 存档是"战斗中" ⇒ 预部署面板必须退场，否则界面卡在准备态（用户报的"预部署状态未去"）。
            // 注意：不能走 ContinueGame，那条链在本实例上会在 SellButton.UpdateValue 里空引用（实测栈已取）。
            if (s.LevelState == 2)
            {
                try
                {
                    var pp = Object.FindObjectOfType<PreparePanelController>();
                    if (pp != null) { pp.MoveOutButtons(); ModLog.I("[Restore] 预部署面板已移出"); }
                }
                catch (System.Exception e) { ModLog.W("[Restore] 移出预部署面板失败: " + e.Message); }
            }

            ModLog.I($"[Restore] 状态={s.LevelState} 时间缩放={s.TimeScale}");
        }

        /// <summary>
        /// 把右下角那排时间倍速按钮切到"暂停"档。
        /// 只设 Time.timeScale 是不够的：按钮上的高亮还停在存档前的倍速上，
        /// 玩家看到的是"游戏在跑"但其实冻着。
        /// </summary>
        static readonly AccessTools.FieldRef<TimeScaleController, int> _tscLastIndex =
            AccessTools.FieldRefAccess<TimeScaleController, int>("lastIndex");
        static readonly AccessTools.FieldRef<TimeScaleController, bool> _tscCanClick =
            AccessTools.FieldRefAccess<TimeScaleController, bool>("canClick");

        /// <summary>
        /// 把倍速按钮摆到"暂停档"。
        ///
        /// 光调 OnClickButton(pause) 不够：它内部会先做 lastIndex = GetCurrentIndex()，
        /// 而读档时当前档往往已经是 0（关卡载入时 ResetData/OnStartSelectTowerEvent 都按过暂停档），
        /// 于是 lastIndex 也被记成 0 —— 之后按空格走的是 OnClickButton(lastIndex)= 0，等于原地不动，
        /// 玩家看到的就是"暂停了但空格恢复不了时间"。
        /// 所以按完之后要把 lastIndex 强制记成常态档（indexOfNormal），并放开 canClick。
        /// </summary>
        internal static void AlignPauseButton() { AlignTimeScaleButton(); }

        /// <summary>
        /// 战斗态读档：把倍速按钮恢复到"开战中"的状态。
        /// 游戏进关卡时 OnStartSelectTowerEvent 会把 canClick 关掉、所有按钮禁用；只有真正开战
        /// （OnEndSelectTowerEvent）才放开。我们读档走的是"直接摆到战斗态"，不经过那个事件，
        /// 于是 canClick 一直是 false —— 实测读档后时间在跑，但空格/Tab 按不动（原版战斗里是能按的）。
        /// 所以这里补一次游戏自己的 OnEndSelectTowerEvent，再按当前倍速把档位摆对。
        /// </summary>
        internal static void OpenFightClock(float want)
        {
            try
            {
                var all = Object.FindObjectsOfType<TimeScaleController>();
                int n = 0;
                foreach (var tsc in all)
                {
                    if (tsc == null || tsc.buttons == null || tsc.scales == null) continue;
                    tsc.OnEndSelectTowerEvent();            // canClick=true、常态档、按钮恢复可点
                    _tscCanClick(tsc) = true;
                    int idx = -1;
                    float best = float.MaxValue;
                    for (int i = 0; i < tsc.scales.Length; i++)
                    {
                        float d = Mathf.Abs(tsc.scales[i] - want);
                        if (d < best) { best = d; idx = i; }
                    }
                    // ★ 自定义倍速（Hakuran 的 F1/F2/F3 = 5/10/40 倍）不是游戏的按钮档：
                    //   以前这里硬按"最近档位"点一下，40 会被降成 2 倍 —— 存档里的倍速就这么丢了。
                    bool isButtonScale = idx >= 0 && Mathf.Abs(tsc.scales[idx] - want) <= 0.01f;
                    if (!isButtonScale)
                        ModLog.I("[读档] 自定义倍速 " + want.ToString("0.##") + "（不是按钮档，保留原值，不点按钮）");
                    else if (idx != tsc.indexOfNormal) tsc.OnClickButton(idx);
                    _tscCanClick(tsc) = true;               // OnClickButton 不动 canClick，这里再按一次
                    _tscLastIndex(tsc) = idx > 0 ? idx : tsc.indexOfNormal;
                    n++;
                    ModLog.I("[读档] 战斗态：倍速按钮已放开（空格/Tab 可切；目标=" + want.ToString("0.##")
                        + " 档位=" + tsc.GetCurrentIndex() + " canClick=是）");
                }
                if (n == 0) ModLog.W("[读档] 战斗态放开倍速：场景里没有 TimeScaleController");
            }
            catch (System.Exception e) { ModLog.W("[读档] 战斗态放开倍速失败: " + e.Message); }
        }

        /// <summary>
        /// 「还没开始游戏」时按空格/Tab 不应该能动时间——游戏自己的门是 TimeScaleController.canClick：
        /// OnStartSelectTowerEvent 里 canClick=false 且所有按钮 interactable=false，开战（OnEndSelectTowerEvent）才放开。
        /// 读档时我们为了对齐暂停档把 canClick 打开过，之后 GameManager 的 ResetData 也会把它置 true，
        /// 于是准备阶段空格照样生效（玩家一眼就看出来"这不是原版行为"）。
        /// 所以最终状态若是 Preparation，就把这道门按游戏原本的做法重新落下。
        /// </summary>
        /// <summary>
        /// 建造栏塔卡冷却还原：读档时建造栏是按 CurrentTowerList 重新 CreateButtons 出来的，
        /// 每张卡都是 cdTime=0（立刻可用）。存档里正在冷却的那几张必须按存档把 cdTime/cdTimeTotal 填回去，
        /// 并把 cdImage 的扇形与置灰一起摆好，之后游戏自己的 Update 会接着倒数。
        /// </summary>
        static List<Snapshot.BuildCdState> _pendCd;
        static int _pendCdFrames;
        static int _pendCdReapply;

        /// <summary>读档后建造栏可能被再 CreateButtons 一次（OnEnableUIEvent 每次都会重建按钮），
        /// 我们填好的冷却会跟着旧按钮一起被删掉。所以填完之后再看 2.5 秒：谁的冷却被清空了就按存档再填。</summary>
        internal static void TickBuildCooldowns()
        {
            if (_pendCd == null) return;
            if (--_pendCdFrames <= 0)
            {
                ModLog.I("[读档] 卡槽冷却：看护结束（补填 " + _pendCdReapply + " 次）");
                _pendCd = null;
                return;
            }
            ApplyBuildCooldowns(_pendCd, false);
        }

        internal static void RestoreBuildCooldowns(Snapshot s)
        {
            var list = s?.BuildCooldowns;
            if (list == null || list.Count == 0) return;
            _pendCd = list; _pendCdFrames = 150; _pendCdReapply = 0;
            ApplyBuildCooldowns(list, true);
        }

        static void ApplyBuildCooldowns(List<Snapshot.BuildCdState> list, bool log)
        {
            try
            {
                var bpc = Object.FindObjectOfType<BuildPanelController>();
                var btns = bpc != null ? bpc.BuildButtonList : null;
                if (btns == null || btns.Count == 0) { ModLog.W("[读档] 卡槽冷却：建造栏还没建出来，跳过"); return; }
                int hit = 0, active = 0;
                // ★ 按位置对位，不按塔名：同一张塔卡会重复出现（SC 关卡里 3 张 TemperatureSensor），
                //   按名字找永远匹配到第一张，后两张的冷却就丢了。按钮顺序 = CurrentTowerList 顺序 = 存档顺序。
                bool byIndex = list.Count == btns.Count;
                for (int i = 0; i < list.Count; i++)
                {
                    var st = list[i];
                    if (st == null || string.IsNullOrEmpty(st.Tower)) continue;
                    BuildButton b = null;
                    if (byIndex) b = btns[i];
                    else
                        foreach (var x in btns)
                        {
                            if (x == null) continue;
                            string n = null;
                            try { if (x.Tower != null && x.Tower.TowerData != null) n = x.Tower.TowerData.towerName; } catch { }
                            if (string.IsNullOrEmpty(n)) n = x.name;
                            if (n == st.Tower) { b = x; break; }
                        }
                    if (b == null) continue;
                    // 已经在正常倒数（0 < 剩余 <= 总量）就别干预，只补"被清空/被重置成满"的
                    float cur = SnapshotCapture._bbCd(b);
                    float exp = Mathf.Max(0f, st.Cd);
                    if (!log && cur > 0.01f && cur <= exp + 0.05f) { hit++; continue; }   // 正在正常倒数，别打断
                    SnapshotCapture._bbCd(b) = exp;
                    if (st.Total > 0.01f) SnapshotCapture._bbCdTotal(b) = st.Total;
                    if (b.cdImage != null)
                    {
                        bool on = st.Cd > 0.01f;
                        b.cdImage.gameObject.SetActive(on);
                        if (on) b.cdImage.fillAmount = Mathf.Clamp01(st.Cd / Mathf.Max(0.01f, SnapshotCapture._bbCdTotal(b)));
                    }
                    if (b.button != null && st.Cd > 0.01f) b.button.interactable = false;
                    hit++;
                    if (st.Cd > 0.01f) active++;
                }
                if (log) ModLog.I("[读档] 卡槽冷却：按存档回填 " + hit + "/" + list.Count + "（在冷却 " + active + " 个）");
                else if (active > 0) _pendCdReapply++;
            }
            catch (System.Exception e) { ModLog.W("[读档] 卡槽冷却还原失败: " + e.Message); }
        }

        static int _lastDesync;
        static readonly System.Diagnostics.Stopwatch _desyncSw = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>时钟对账：玩家看到的"暂停/倍速"是按钮档，真正决定冻结的是 Time.timeScale。
        /// 这两个一旦不同步，就会出现「暂停按钮按着但时间在跑」——而且事后查不到是谁写的。
        /// 这里只在状态变化时打一行（连同上一行 状态变更 的调用栈一起看就知道是谁）。</summary>
        internal static void TickClockDesync()
        {
            if (SlotLoader.PendingSlot >= 0) return;                // 读档中不判定
            if (_desyncSw.ElapsedMilliseconds < 250) return;
            _desyncSw.Restart();
            int idx = SnapshotCapture.TimeScaleIndexOf();
            if (idx < 0) return;
            float ts = UnityEngine.Time.timeScale;
            int kind = (idx == 0 && ts > 0.01f) ? 1 : ((idx != 0 && ts <= 0.01f) ? 2 : 0);
            if (kind == _lastDesync) return;
            _lastDesync = kind;
            if (kind == 0) return;
            ModLog.W("[时钟对账] 不一致：" + (kind == 1
                ? "按钮停在暂停档，但 timeScale=" + ts.ToString("0.##") + "（时间在跑）"
                : "按钮在运行档 index=" + idx + "，但 timeScale=" + ts.ToString("0.##") + "（时间是停的）")
                + " ⇒ 上面最近一条 [状态变更] Time.timeScale 的调用栈就是写它的人");
        }

        /// <summary>
        /// 最终冻结之后再按存档写回一次时钟。
        /// 原因：重载关卡会把 timeScale 拨回 1，揭幕要等 1~3 秒协程，这段时间 LevelTimeManager.Update
        /// 一直在 currentSecond += Time.deltaTime —— 玩家看到的就是「读档后时间前进了一小段」。
        /// 恢复早期虽然写过一次，但那时候还没冻结，写多少都会被后面的帧追上。
        /// </summary>
        static bool _latchLogged;

        /// <summary>
        /// 揭幕期间每帧把时钟钉回存档值。
        /// 为什么要每帧钉：重载关卡时 GameManager.UnloadLevel 会经 UIManager.OnDisableUIEvent →
        /// TimeScaleController.OnClickButton(indexOfNormal) 把倍速拨回 1，而 LevelTimeManager.levelStarted
        /// 还是 true，于是 LevelTimeManager.TimeUpdate() 的 currentSecond += Time.deltaTime 一直在累加，
        /// 直到新关卡加载完最后一步 CallStartSelectTowerEvent 才回到 0 倍速。
        /// 这个窗口就是整段加载时间（1~3 秒，且每次不一样），所以玩家看到「每次读档前进一小段、随机、不累积」。
        /// 只在最后写一次不够（那段窗口在写之前就累进去了），必须整段按住。
        /// </summary>
        internal static void LatchClockDuringRestore(Snapshot s)
        {
            try
            {
                var tm = Singleton<LevelTimeManager>.Instance;
                if (tm == null || s == null) return;
                ReflectionCache.Time_Day(tm) = s.Day;
                ReflectionCache.Time_Second(tm) = s.Second;
                if (!_latchLogged)
                {
                    _latchLogged = true;
                    ModLog.I("[读档] 时钟按住：揭幕期间每帧钉回 " + s.Second.ToString("0.00") + "s（第" + (s.Day + 1) + "天）");
                }
            }
            catch { }
        }

        static bool _holdArmed;
        static float _holdUntil, _holdSecond;
        static int _holdDay, _holdWrites;

        /// <summary>
        /// 读档结束后的"时钟按住"窗口。
        /// 揭幕完成 ≠ 关卡加载完：游戏的 LoadLevelIE 尾巴（CallStartSelectTowerEvent 那一串）可能还差 1~3 秒，
        /// 这段时间倍速还是 1、levelStarted 还是 true，LevelTimeManager 就一直在 += deltaTime。
        /// 玩家看到的就是「每次读档时间前进一小段、随机、不累积」——随机正是因为它等于当时的加载尾巴长度。
        /// 所以在"最终冻结"之后继续按几秒：一旦确认回到准备态且倍速=0（游戏自己也加不动了）就自动收手。
        /// </summary>
        internal static void ArmClockHold(Snapshot s, float seconds)
        {
            if (s == null) return;
            _holdArmed = true;
            _holdUntil = Time.realtimeSinceStartup + Mathf.Max(0.5f, seconds);
            _holdSecond = s.Second;
            _holdDay = s.Day;
            _holdWrites = 0;
        }

        internal static void TickClockHold()
        {
            if (!_holdArmed) return;
            var tm = Singleton<LevelTimeManager>.Instance;
            if (tm == null) { _holdArmed = false; return; }
            if (Time.realtimeSinceStartup > _holdUntil)
            {
                _holdArmed = false;
                ModLog.I("[读档] 时钟按住结束（到点）：共钉回 " + _holdWrites + " 帧，最终 " + ReflectionCache.Time_Second(tm).ToString("0.00") + "s");
                return;
            }
            ReflectionCache.Time_Day(tm) = _holdDay;
            ReflectionCache.Time_Second(tm) = _holdSecond;
            _holdWrites++;
            // 已经确认回到准备态且倍速为 0 ⇒ 游戏自己也不会再加了，可以收手
            float ts = UnityEngine.Time.timeScale;
            var lsm = Singleton<LevelStateManager>.Instance;
            if (_holdWrites > 20 && ts <= 0.0001f && lsm != null && lsm.CurrentLevelState == LevelState.Preparation)
            {
                _holdArmed = false;
                ModLog.I("[读档] 时钟按住结束（已回到准备态 0 倍速）：共钉回 " + _holdWrites + " 帧，最终 " + _holdSecond.ToString("0.00") + "s");
            }
        }

        internal static void ResyncTimeAtEnd(Snapshot s)
        {
            try
            {
                var tm = Singleton<LevelTimeManager>.Instance;
                if (tm == null || s == null) return;
                float before = ReflectionCache.Time_Second(tm);
                ReflectionCache.Time_Day(tm) = s.Day;
                ReflectionCache.Time_Second(tm) = s.Second;
                try { LevelEventHander.CallTimeUpdateEvent(s.Second); } catch { }
                _latchLogged = false;
                float drift = before - s.Second;
                ModLog.I("[读档] 时钟回正：揭幕期间走了 " + drift.ToString("0.00") + "s，已按存档写回 "
                    + s.Second.ToString("0.00") + "s（第" + (s.Day + 1) + "天 状态=" + s.TimeState + "）");
            }
            catch (System.Exception e) { ModLog.W("[读档] 时钟回正失败: " + e.Message); }
        }

        internal static void SealPreparationClock()
        {
            try
            {
                var all = Object.FindObjectsOfType<TimeScaleController>();
                int n = 0;
                foreach (var tsc in all)
                {
                    if (tsc == null || tsc.buttons == null || tsc.scales == null) continue;
                    tsc.OnStartSelectTowerEvent(true);          // 游戏自己的"未开战"状态：canClick=false、按钮全禁用、倍速归 0
                    _tscLastIndex(tsc) = tsc.indexOfNormal;      // 开战后按空格回到常态档，而不是停在暂停档
                    _tscCanClick(tsc) = false;
                    n++;
                    ModLog.I("[读档] 准备态：按游戏规则锁住倍速（空格/Tab 按不动，开战后才放开；实例 "
                        + tsc.name + " 当前档=" + tsc.GetCurrentIndex() + "）");
                }
                if (n == 0) ModLog.W("[读档] 准备态锁倍速：场景里没有 TimeScaleController");
            }
            catch (System.Exception e) { ModLog.W("[读档] 准备态锁倍速失败: " + e.Message); }
        }

        static void AlignTimeScaleButton()
        {
            try
            {
                var all = Object.FindObjectsOfType<TimeScaleController>();
                if (all == null || all.Length == 0) { ModLog.W("[Restore] 场景里没有 TimeScaleController，倍速按钮未对齐"); return; }

                int done = 0;
                foreach (var tsc in all)
                {
                    if (tsc == null || tsc.scales == null || tsc.buttons == null) continue;

                    int pause = -1;
                    for (int i = 0; i < tsc.scales.Length; i++)
                        if (Mathf.Approximately(tsc.scales[i], 0f)) { pause = i; break; }

                    if (pause < 0) { ModLog.W("[Restore] 倍速表里没有 0 倍速档，跳过 " + tsc.name); continue; }

                    _tscCanClick(tsc) = true;        // 关卡载入期间会被关掉，关着就按不动
                    tsc.OnClickButton(pause);
                    _tscLastIndex(tsc) = tsc.indexOfNormal;   // ★ 必须在 OnClickButton 之后写（它会覆盖）
                    done++;
                    ModLog.I($"[Restore] 倍速按钮已切到暂停档 index={pause}（恢复时用空格/按钮会回到 index={tsc.indexOfNormal}；实例 {tsc.name} 当前档={tsc.GetCurrentIndex()}）");
                }
                if (done == 0) ModLog.W("[Restore] 没能对齐任何倍速按钮");
            }
            catch (System.Exception e) { ModLog.W("[Restore] 时间按钮对齐失败: " + e.Message); }
        }

        /// <summary>
        /// 把镜头摆回存档那一刻的位置。跨关卡流程会重新载入关卡，相机回到默认点、
        /// 还会播一遍"刚进关卡"的缩放动画；不还原的话读档后视野是错的。
        /// </summary>
        static void RestoreCamera(Snapshot s)
        {
            if (!s.HasCamera) return;
            try
            {
                var cam = Camera.main;
                if (cam == null) { ModLog.W("[Restore] 找不到主相机，相机未还原"); return; }

                // 把可能还在跑的入场缩放补间掐掉，否则它会继续把 orthographicSize 拽回 targetSize
                try { DG.Tweening.DOTween.Kill(cam); } catch { }

                var md = Singleton<MapDataManager>.Instance;
                // ★ 边界没算出来时绝对不能调 SetMoveBound：它内部是
                //     position = Clamp(x, LeftBound, RightBound)
                //   边界还是 0 的话 Clamp(x,0,0) 会把镜头直接拽到 (0,0)，
                //   那是地图左下角的外面 —— 画面就是一片空。
                bool boundsReady = md != null && md.RightBound > md.LeftBound && md.UpBound > md.DownBound;

                var cc = Singleton<CameraController>.Instance;
                if (boundsReady && cc != null) cc.SetMoveBound();

                // z 用存档里的真实值（老档 CamZ=0 时才退回 -10）：写死 -10 会让读档后 z 漂到 -9.96…-10.04
                float camZ = Mathf.Abs(s.CamZ) > 0.01f ? s.CamZ : -10f;
                cam.transform.position = new Vector3(s.CamX, s.CamY, camZ);
                if (s.CamSize > 0.01f) cam.orthographicSize = s.CamSize;

                if (boundsReady && cc != null) cc.SetMoveBound();   // 夹一次：位置若越界拉回地图内
                // 存档时镜头若是 Locked（关卡开场动画还没跑完就存了），这里仍然放行成 Free：
                // 关卡开场那套"到点解锁"的流程已经被读档跳过了，写回 Locked 会让镜头永远卡住。
                if (cc != null) cc.SetCameraState(CameraState.Free);

                ModLog.I($"[Restore] 相机 ({s.CamX:F2},{s.CamY:F2}) size={s.CamSize:F2} 边界就绪={boundsReady}"
                    + " 存档态=" + s.CamState + " 还原态=Free" + (s.CamState == 1 ? "（存档时镜头锁定=开场没跑完，解锁状态不还原）" : ""));
            }
            catch (System.Exception e) { ModLog.W("[Restore] 相机还原失败: " + e.Message); }
        }

        /// <summary>
        /// 揭幕前再回填一次相机。关卡载入后游戏自己会跑一次入场缩放，把 orthographicSize 拽回 startSize
        /// （实测：存档时 size=5.52，第一次还原写对了，几秒后被拉成 6.00）。位置同理可能被 SetMoveBound 夹一下。
        /// 所以相机必须在"最后一步"再盖一次，和塔自定义数据同一时机。
        /// </summary>
        internal static void RestoreCameraLate(Snapshot s)
        {
            if (s == null || !s.HasCamera) return;
            try
            {
                var cam = Camera.main;
                if (cam == null) return;
                try { DG.Tweening.DOTween.Kill(cam); } catch { }
                float camZ2 = Mathf.Abs(s.CamZ) > 0.01f ? s.CamZ : cam.transform.position.z;
                cam.transform.position = new Vector3(s.CamX, s.CamY, camZ2);
                if (s.CamSize > 0.01f) cam.orthographicSize = s.CamSize;
                ModLog.I("[相机] 揭幕前二次回填 位=(" + cam.transform.position.x.ToString("0.00") + ","
                    + cam.transform.position.y.ToString("0.00") + ",z=" + cam.transform.position.z.ToString("0.00") + ") size=" + cam.orthographicSize.ToString("0.000"));
            }
            catch (System.Exception e) { ModLog.W("[相机] 二次回填失败: " + e.Message); }
        }

        /// <summary>
        /// 揭幕前把"关卡自己的模式状态"再按关卡数据写一遍。
        /// 最主要的是固定选卡（GameMode.LockTower）：这一关能建的塔由 LevelData_SO.lockModeTowers 决定，
        /// 游戏只在 LoadLevel 时把它塞进 GameDataManager.CurrentTowerList，而我们套用的
        /// 界面/管理器快照会把它盖掉 —— 试玩反馈"固定选卡没了"就是这个（SC-13 就是这关）。
        /// 这里以关卡数据为准重写一次，不跟着存档走。
        /// </summary>
        internal static void RestoreLevelModeLate(Snapshot s)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var ld = gm?.currentLevelData;
                if (ld == null) return;
                var gd = Singleton<GameDataManager>.Instance;
                if (gd == null) return;
                // ① 优先按存档里那份"玩家带走的塔"重建：关卡数据给的清单在重进后可能换成另一份
                //    （SC 关按天数换 dayTowerList，实测存前 5 个、重进变 10 个），只有存档这份是对的。
                if (s?.LockTowerNames != null && s.LockTowerNames.Count > 0)
                {
                    var list = new List<GameObject>();
                    int miss = 0;
                    foreach (var n in s.LockTowerNames)
                    {
                        GameObject p = null;
                        try { p = gd.GetTowerPrefabByType(n); } catch { }
                        if (p == null) { miss++; continue; }
                        list.Add(p);
                    }
                    if (list.Count > 0)
                    {
                        gd.CurrentTowerList = list;
                        ModLog.I("[读档] 固定选卡按存档回填 命中=" + list.Count + "/" + s.LockTowerNames.Count + " 缺=" + miss
                            + " 列表=" + string.Join(",", list.ConvertAll(x => x.name).ToArray()));
                        goto panel;
                    }
                    ModLog.W("[读档] 固定选卡按存档回填全部失败（缺 " + miss + "），退回关卡数据的清单");
                }
                if (ld.levelGameMode == GameMode.LockTower)
                {
                    gd.CurrentTowerList = ld.lockModeTowers;
                    int n = ld.lockModeTowers == null ? 0 : ld.lockModeTowers.Count;
                    var names = new System.Text.StringBuilder();
                    if (ld.lockModeTowers != null)
                        foreach (var t in ld.lockModeTowers) { if (t == null) continue; names.Append(names.Length > 0 ? "," : "").Append(t.name); }
                    ModLog.I("[读档] 固定选卡回填 塔数=" + n + " 列表=" + (names.Length == 0 ? "-" : names.ToString()));
                }
            panel:
                // 兜底：清单为空就退回"关卡载入前那一份"，绝不让玩家在读档后面对一个空建造栏。
                try
                {
                    int cnt = gd.CurrentTowerList == null ? 0 : gd.CurrentTowerList.Count;
                    if (cnt == 0)
                    {
                        var gm3 = Singleton<GameManager>.Instance;
                        var fallback = PropO(gm3, "startTowerList") as System.Collections.Generic.List<GameObject>;
                        if (fallback != null && fallback.Count > 0)
                        {
                            gd.CurrentTowerList = fallback;
                            UpcLog("[读档] 选卡清单为空 ⇒ 退回关卡载入前那份 " + fallback.Count + " 座");
                        }
                        else UpcLog("[读档] 选卡清单为空且没有退回来源（这一关可能用了自制塔预制体）");
                    }
                }
                catch { }
                // 准备面板是关卡载入时按当时的 CurrentTowerList 建好的，这里要让它重建一次
                foreach (var p in UnityEngine.Object.FindObjectsOfType<PreparePanelController>(true))
                {
                    if (p == null) continue;
                    var m = p.GetType().GetMethod("Refresh", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, System.Type.EmptyTypes, null);
                    if (m == null) m = p.GetType().GetMethod("Init", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, System.Type.EmptyTypes, null);
                    if (m != null) { try { m.Invoke(p, null); ModLog.I("[读档] 准备面板重建 " + p.GetType().Name + "." + m.Name); } catch { } }
                }
                DiagLoad(s);
            }
            catch (System.Exception e) { ModLog.W("[读档] 模式状态回填失败: " + e.Message); }
        }

        static void UpcLog(string msg) { ModLog.W(msg); }

        /// <summary>读档后一次性把"能不能建塔/能不能升级"的关键状态打出来，供试玩反馈时核对。</summary>
        internal static void DiagLoad(Snapshot s)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var ld = gm != null ? gm.currentLevelData : null;
                var gd = Singleton<GameDataManager>.Instance;
                int cur = gd != null && gd.CurrentTowerList != null ? gd.CurrentTowerList.Count : 0;
                var startList = PropO(gm, "startTowerList") as System.Collections.Generic.List<GameObject>;
                int start = startList != null ? startList.Count : 0;
                int lockN = ld != null && ld.lockModeTowers != null ? ld.lockModeTowers.Count : -1;
                int sel = -1, upg = -1;
                try
                {
                    var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                    var lst = PropO(pp, "towerSelectButtons") as System.Collections.IList;
                    if (lst != null) sel = lst.Count;
                }
                catch { }
                try
                {
                    var up = UnityEngine.Object.FindObjectOfType<UpgradePanelController>();
                    var lst = PropO(up, "upgradeButtonList") as System.Collections.IList;
                    if (lst != null) upg = lst.Count;
                }
                catch { }
                var ls = Singleton<LevelStateManager>.Instance;
                ModLog.I("[选卡诊断] 模式=" + (ld != null ? ld.levelGameMode.ToString() : "?")
                    + " 锁定塔=" + lockN + " 当前可选塔=" + cur + " 载入前清单=" + start
                    + " 选卡按钮=" + sel + " 升级按钮=" + upg
                    + " 状态=" + (ls != null ? ls.CurrentLevelState.ToString() : "?")
                    + " 存档带名=" + (s != null && s.LockTowerNames != null ? s.LockTowerNames.Count : 0));
            }
            catch (System.Exception e) { ModLog.W("[选卡诊断] 失败: " + e.Message); }
        }

        static object PropO(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            var p = t.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (p != null) return p.GetValue(o);
            var f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            return f?.GetValue(o);
        }

        static void SetPropO(object o, string name, object v)
        {
            if (o == null || v == null) return;
            var t = o.GetType();
            try
            {
                var p = t.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (p != null && p.CanWrite) { p.SetValue(o, System.Convert.ChangeType(v, p.PropertyType)); return; }
                var f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (f != null) f.SetValue(o, System.Convert.ChangeType(v, f.FieldType));
            }
            catch { }
        }

        static object FindClipByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var t = System.Type.GetType("UnityEngine.AudioClip, UnityEngine.AudioModule");
            if (t == null) return null;
            foreach (var o in Resources.FindObjectsOfTypeAll(t))
                if (o != null && o.name == name) return o;
            return null;
        }

        /// <summary>
        /// 揭幕前把循环音乐按存档恢复：同一首曲子、同一个播放位置、同样音量。
        /// 不恢复的话读档后音乐要么从头播、要么是关卡自己的另一首（试玩反馈的"过关后还在放最后一天的音乐"
        /// 有一部分就来自这里：我们以前根本没存音乐状态）。
        /// AudioSource / AudioClip 都在 UnityEngine.AudioModule，工程没引，所以全走反射。
        /// </summary>
        /// <summary>
        /// 时间条（金/红/紫三段 = 上午/下午/夜晚）：这三段的宽度是
        /// TimePanelController.ResetTimePanel(day, dayData) 里用 DOScaleX 按当天数据缩出来的，
        /// 只在"开始新的一天"事件里调用。读档后没走那条事件路，三段就一直是 0，
        /// 画面只剩底条 —— 实测就是"读档后时间条只剩金色一段"。
        /// 这里按当前天数重放一次；hideInfo（有 buff 把时间条藏起来）由它自己判断，不会强行掀开；
        /// 极夜这类改的是当天数据，重放出来自然就是对的。
        /// </summary>
        // 时间条要"晚一步"再排：关卡载入完成时游戏自己会走 OnLevelLoadedEvent → ResetData() 把三段清 0，
        // 我们在揭幕时排一次会被它清掉（实测第一次改完仍然只剩金色）。所以记一个到期时间，由 Update 到点再排，排两次。
        static float _timeBarAt = -1f;
        static int _timeBarTries;

        static Snapshot _timeBarSnap;

        internal static void ArmTimeBarLate(Snapshot s = null)
        {
            _timeBarSnap = s;
            _timeBarAt = Time.unscaledTime + 1.2f;
            _timeBarTries = 0;
        }

        internal static void TickTimeBar()
        {
            if (_timeBarAt < 0f || Time.unscaledTime < _timeBarAt) return;
            _timeBarTries++;
            try { ForceTimeBar(); } catch { }
            // 多盯几秒：游戏在"开始新一天"时会把段重新缩一遍，EX-8 的 7-8Slider 还会被特殊计时动画拉满，
            // 早一步盖回去就被它后一步覆盖（实测盖一次仍然是整条金色，盯到第 8 次才稳住）。
            if (_timeBarTries >= 14) _timeBarAt = -1f;
            else _timeBarAt = Time.unscaledTime + 0.5f;
        }

        /// <summary>把时间条按当前天数的数据重排一次（只在"三段都是 0 / 明显不对"时动手，不跟游戏抢）。</summary>
        internal static void ForceTimeBar()
        {
            var ui = Singleton<UIManager>.Instance;
            var tpc = ui != null ? ui.timePanelController : null;
            if (tpc == null) return;
            var ldm = Singleton<LevelDataManager>.Instance;
            var lt = Singleton<LevelTimeManager>.Instance;
            if (ldm?.LevelData_SO?.dayDataList == null || ldm.LevelData_SO.dayDataList.Count == 0) return;
            int day = lt != null ? lt.CurrentDay : 0;
            if (day < 0 || day >= ldm.LevelData_SO.dayDataList.Count) day = 0;
            var dayData = ldm.LevelData_SO.dayDataList[day];
            bool hide = PropO(tpc, "hideInfo") is bool h && h;
            if (hide) { ModLog.I("[读档] 时间条：有隐藏 buff，保持隐藏"); return; }
            // 三段当前宽度：低于 5% 认为"没排过"
            float m = ScaleXOf(PropO(tpc, "morningSilder") as Component);
            float e = ScaleXOf(PropO(tpc, "eveningSilder") as Component);
            // 先按存档把各段缩放盖回去（7-8Slider 那条金色特殊计时条会被游戏自己拉满，
            // 它不在"三相正不正常"的判断里，所以这一步必须放在早退之前）。
            ApplyTimeBarScales();
            if (m > 0.05f && e > 0.05f && Mathf.Abs(e - 1f) < 0.2f) return;   // 已经是正常三相，不再重排
            try
            {
                var mt = tpc.GetType().GetMethod("ResetTimePanel", new[] { typeof(int), dayData.GetType() });
                if (mt != null) mt.Invoke(tpc, new object[] { day, dayData });
                ModLog.I($"[读档] 时间条重排 天={day + 1} 上午={dayData.MorningSecond}s 下午={dayData.AfternoonSecond}s 夜晚={dayData.EveningSecond}s（第{_timeBarTries}次）");
            }
            catch (System.Exception ex) { ModLog.W("[读档] 时间条重排异常: " + ex.Message); }

            // 「7-8Slider」（= 特殊计时条，EX-8 那条 82 秒的进度）：游戏读档后会自己把它拉满，
            // 盖在三段上面，看起来就变成"整条金色"。按存档里记的缩放再压回去。
            ApplyTimeBarScales();
        }

        /// <summary>把存档里记的时间条各段缩放/尺寸再盖一次（只在能按路径找到节点时动手）。</summary>
        static void ApplyTimeBarScales()
        {
            var snap = _timeBarSnap;
            if (snap?.UINodes == null) { if (_timeBarTries <= 1) ModLog.I("[读档] 时间条：没有存档节点可参照"); return; }
            // 按"路径最后一段 = 物体名"来认，不依赖整条路径（路径根名在不同场景下会变）
            var want = new Dictionary<string, Vector3>(8);
            foreach (var node in snap.UINodes)
            {
                if (node == null || string.IsNullOrEmpty(node.Path)) continue;
                if (node.Path.IndexOf("TimePanel", System.StringComparison.Ordinal) < 0) continue;
                var nm = node.Path;
                int cut = nm.LastIndexOf('/');
                if (cut >= 0) nm = nm.Substring(cut + 1);
                cut = nm.IndexOf('#');
                if (cut >= 0) nm = nm.Substring(0, cut);
                if (nm.Length == 0) continue;
                want[nm] = new Vector3(node.ScaleX, node.ScaleY, 1f);
            }
            if (want.Count == 0)
            {
                if (_timeBarTries <= 1)
                {
                    var sample = new List<string>();
                    foreach (var nd in snap.UINodes) { if (nd?.Path != null && nd.Path.Contains("TimePanel")) sample.Add(nd.Path); if (sample.Count >= 6) break; }
                    ModLog.I("[读档] 时间条：存档里没记到节点，样例=" + string.Join(" ; ", sample.ToArray()));
                }
                return;
            }
            if (_timeBarTries <= 1) ModLog.I("[读档] 时间条：存档节点 " + want.Count + " 个 = " + string.Join(",", new List<string>(want.Keys).ToArray()));
            int n = 0;
            foreach (var rt in UnityEngine.Object.FindObjectsOfType<RectTransform>())
            {
                if (rt == null) continue;
                if (!want.TryGetValue(rt.name, out var sc)) continue;
                if (rt.parent == null || rt.parent.name != "Panel") continue;
                if (rt.parent.parent == null || rt.parent.parent.name != "TimePanel") continue;
                var cur = rt.localScale;
                float target = sc.x;
                // 「7-8Slider」= specialSlider：它不是"存下来的状态"，而是**按关卡时间推出来的进度条**。
                // Stage7_8Controller 在最后一天(day5)的 198 秒处 StartSpecialAnime()，0→1 线性走 82 秒
                // （也就是覆盖 198～280 秒这一段）。所以读档后应该按当前秒数重算，不能照抄存档里的宽度。
                if (rt.name == "7-8Slider")
                {
                    if (sc.x <= 0.01f) target = 0f;
                    else
                    {
                        var lt2 = Singleton<LevelTimeManager>.Instance;
                        float sec2 = lt2 != null ? lt2.CurrentSecond : 0f;
                        target = Mathf.Clamp01((sec2 - 198f) / 82f);
                    }
                }
                if (Mathf.Abs(cur.x - target) > 0.01f) { rt.localScale = new Vector3(target, cur.y <= 0f ? 1f : cur.y, cur.z); n++; }
            }
            if (n > 0) ModLog.I("[读档] 时间条各段缩放按存档盖回 " + n + " 个（第" + _timeBarTries + "次）");
        }

        static GameObject FindByLoosePath(string loose)
        {
            var key = loose.Split('#')[0];
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (c == null || !c.gameObject.scene.IsValid()) continue;
                var t = FindIn(c.transform, key);
                if (t != null) return t.gameObject;
            }
            return null;
        }

        static Transform FindIn(Transform t, string key)
        {
            if (t == null) return null;
            // 路径形如 TimePanel/Panel/7-8Slider —— 逐段按名字找
            var parts = key.Split('/');
            int idx = 0;
            for (int i = 0; i < parts.Length; i++) { if (parts[i].Length > 0) { idx = i; break; } }
            Transform cur = t;
            for (int i = idx; i < parts.Length; i++)
            {
                if (cur == null) return null;
                Transform next = null;
                for (int k = 0; k < cur.childCount; k++)
                {
                    var ch = cur.GetChild(k);
                    if (ch.name == parts[i]) { next = ch; break; }
                }
                cur = next;
            }
            return cur;
        }

        static float ScaleXOf(Component c)
        {
            var rt = c as RectTransform;
            return rt != null ? rt.localScale.x : 0f;
        }

        internal static void RestoreTimeBarLate(Snapshot s)
        {
            var ui = Singleton<UIManager>.Instance;
            var tpc = ui != null ? ui.timePanelController : null;
            if (tpc == null) { ModLog.I("[读档] 时间条：没有 TimePanelController，跳过"); return; }
            var ldm = Singleton<LevelDataManager>.Instance;
            var lt = Singleton<LevelTimeManager>.Instance;
            if (ldm?.LevelData_SO?.dayDataList == null)
            {
                // 拿不到关卡数据就别动：宁可不排，也不要把正确的排错
                ModLog.I("[读档] 时间条：拿不到 dayDataList，跳过");
                return;
            }
            bool hide = PropO(tpc, "hideInfo") is bool h && h;
            int day = lt != null ? lt.CurrentDay : 0;
            if (day < 0 || day >= ldm.LevelData_SO.dayDataList.Count) day = 0;
            var dayData = ldm.LevelData_SO.dayDataList[day];
            try
            {
                var m = tpc.GetType().GetMethod("ResetTimePanel", new[] { typeof(int), dayData.GetType() });
                if (m == null) { ModLog.W("[读档] 时间条：找不到 ResetTimePanel"); return; }
                m.Invoke(tpc, new object[] { day, dayData });
                ModLog.I($"[读档] 时间条回填 天={day + 1} 上午={dayData.MorningSecond}s 下午={dayData.AfternoonSecond}s 夜晚={dayData.EveningSecond}s 隐藏信息={hide}");
            }
            catch (System.Exception e) { ModLog.W("[读档] 时间条回填异常: " + e.Message); }
        }

        internal static void RestoreAudioLate(Snapshot s)
        {
            if (s?.Audio == null || s.Audio.Count == 0) return;
            // 关卡已经结束就别再"续上"存档那首了 —— 那正是"过关了音乐还在放"的来源之一。
            if (LevelIsOver()) { ModLog.I("[读档] 关卡已结束，跳过音乐回填"); return; }
            try
            {
                var am = Singleton<AudioManager>.Instance;
                if (am == null) return;
                var t = am.GetType();
                var getSrc = t.GetMethod("GetAudioSource");
                var play = t.GetMethod("PlayLoopMusic");
                var sb = new System.Text.StringBuilder();
                foreach (var a in s.Audio)
                {
                    object src = null;
                    try { src = getSrc?.Invoke(am, new object[] { (AudioType)a.Type }); } catch { }
                    if (src == null) continue;
                    if (!a.Playing)
                    {
                        // 存档那一刻音源确实没在播 —— 这种才真的没有可还原的东西。
                        sb.Append(" ").Append((AudioType)a.Type).Append("=存档时未在播(").Append(a.Clip).Append(")");
                        continue;
                    }
                    // ★ 在播就一律还原成"在播"：以前这里还有一条「游戏自己在放别的就不干预」，
                    //   而重载后游戏那一路常常根本没把音乐放起来（它只在 matching 的 MusicEventData 命中时才淡入），
                    //   于是"不干预"等于放任静音。以存档为准：把存档那一首、那一秒放回来。
                    KillTweens(src);
                    // 存档那一首才是唯一标准：不再看"游戏现在在放什么"。重载后游戏那一路经常压根没放起来
                    // （它只在 MusicEventData 命中 day/时段时才淡入），"不干预"的结果就是静音。
                    object curClip = null; bool curPlaying = false;
                    try { curClip = src.GetType().GetProperty("clip")?.GetValue(src); } catch { }
                    try { curPlaying = src.GetType().GetProperty("isPlaying")?.GetValue(src) is bool cb && cb; } catch { }
                    string curName = curClip is UnityEngine.Object cuo && cuo != null ? cuo.name : null;
                    var clip = FindClipByName(a.Clip);
                    if (clip == null) { sb.Append(" ").Append((AudioType)a.Type).Append("缺曲=").Append(a.Clip); continue; }
                    if (curPlaying && curName == a.Clip)
                    {
                        // 同一首已经在放：只把进度与音量对齐，不重播（重播会从头再叠一层）
                        SetPropO(src, "time", a.Time);
                        SetPropO(src, "volume", a.Volume > 0.05f ? a.Volume : 1f);
                        sb.Append(" ").Append((AudioType)a.Type).Append("=续播对齐@").Append(a.Time.ToString("0.0")).Append("s")
                          .Append(" vol=").Append((a.Volume > 0.05f ? a.Volume : 1f).ToString("0.00"));
                        continue;
                    }
                    try { play?.Invoke(am, new object[] { (AudioType)a.Type, clip, a.Loop }); } catch { }
                    SetPropO(src, "time", a.Time);
                    // 音量夹在可听范围：存档里若因淡出记录到 ~0，别把活的音源写成 0
                    SetPropO(src, "volume", a.Volume > 0.05f ? a.Volume : 1f);
                    sb.Append(" ").Append((AudioType)a.Type).Append("=").Append(a.Clip).Append("@").Append(a.Time.ToString("0.00")).Append("s");
                }
                // 读档后 8 秒内守住 BGM：游戏自己那一路稍后可能又把音量淡到 0 或直接停掉。
                foreach (var a in s.Audio) if (a.Type == (int)AudioType.BGM && a.Playing) ArmBgmKeeper(a, 40f);
                ModLog.I("[读档] 音乐回填" + (sb.Length == 0 ? "（无）" : sb.ToString()));
            }
            catch (System.Exception e) { ModLog.W("[读档] 音乐回填失败: " + e.Message); }
        }

        static string _bgmClip; static float _bgmTime, _bgmVol, _bgmUntil, _bgmHoldCap;

        /// <summary>关卡卸载时把音乐看护彻底放掉（不然会拿战斗曲压制菜单音乐）。</summary>
        internal static void OnLevelUnloaded()
        {
            if (_bgmClip == null) return;
            _bgmClip = null;
            ModLog.I("[音乐守] 关卡已卸载，停止看护 BGM");
        }

        internal static void ArmBgmKeeper(AudioSnap a, float seconds)
        {
            if (a == null || string.IsNullOrEmpty(a.Clip)) return;
            _bgmClip = a.Clip;
            _bgmTime = a.Time;
            _bgmVol = a.Volume > 0.05f ? a.Volume : 1f;
            _bgmUntil = UnityEngine.Time.realtimeSinceStartup + seconds;
            _bgmHoldCap = UnityEngine.Time.realtimeSinceStartup + 120f;   // 最多守 2 分钟，别无限干预玩家
        }

        /// <summary>
        /// 读档后的一小段时间里守住 BGM：只要"存档那一首"没有在有声地播（被淡到 0、被停掉、被换成别的），
        /// 就立刻按存档那一秒、那个音量重新放回来。游戏那一路的音乐是由 MusicEventData(day/时段) 命中的，
        /// 战斗中途读档时经常一个都不命中 ⇒ 它只淡出、不淡入，靠它自己等不回来。
        /// </summary>
        internal static void TickBgmKeeper()
        {
            if (_bgmClip == null) return;
            if (UnityEngine.Time.realtimeSinceStartup > _bgmUntil) { _bgmClip = null; return; }
            try
            {
                if (LevelIsOver()) { _bgmClip = null; return; }
                // ★ 玩家在读档后的看护窗口里退回菜单/退出关卡：这里必须立刻撒手，
                //   否则会把战斗那首 BGM 顶在菜单音乐上（最长 40 秒，续守可到 2 分钟）。
                if (!SlotLoader.InLevel)
                {
                    _bgmClip = null;
                    ModLog.I("[音乐守] 已离开关卡（当前场景不是战斗场景），停止看护");
                    return;
                }
                var am = Singleton<AudioManager>.Instance;
                if (am == null) return;
                var src = am.GetType().GetMethod("GetAudioSource")?.Invoke(am, new object[] { AudioType.BGM });
                if (!(src is UnityEngine.Object uo) || uo == null) return;
                bool playing = src.GetType().GetProperty("isPlaying")?.GetValue(src) is bool b && b;
                float vol = 0f; try { vol = System.Convert.ToSingle(src.GetType().GetProperty("volume")?.GetValue(src)); } catch { }
                object clipObj = src.GetType().GetProperty("clip")?.GetValue(src);
                string name = clipObj is UnityEngine.Object co && co != null ? co.name : null;
                if (playing && name == _bgmClip && vol > 0.05f) return;
                var clip = FindClipByName(_bgmClip);
                if (clip == null) { _bgmClip = null; return; }
                KillTweens(src);
                am.GetType().GetMethod("PlayLoopMusic")?.Invoke(am, new object[] { AudioType.BGM, clip, true });
                SetPropO(src, "time", _bgmTime);
                SetPropO(src, "volume", _bgmVol);
                // 掉线一次就续守 20 秒：游戏会在时间态/波次事件里换曲或淡出，
                // 只按固定 8 秒守（旧行为）的话，读档后稍晚发生的换曲就管不到了。
                _bgmUntil = Mathf.Min(_bgmHoldCap, UnityEngine.Time.realtimeSinceStartup + 20f);
                ModLog.I("[音乐守] BGM 掉线（name=" + (name ?? "-") + " playing=" + playing + " vol=" + vol.ToString("0.00")
                    + "）→ 重新放回 " + _bgmClip + "@" + _bgmTime.ToString("0.00") + "s vol=" + _bgmVol.ToString("0.00")
                    + "，续守到 +" + (_bgmUntil - UnityEngine.Time.realtimeSinceStartup).ToString("0") + "s");
            }
            catch { }
        }

        /// <summary>
        /// 掐掉挂在某个对象上的 DOTween 动画。游戏 UnloadLevel 会 FadeOutLoopMusic(BGM)，
        /// 那是 DOFade(0) 动画——场景重载后这个动画可能还挂着，我们刚把音量写回 1，
        /// 下一帧它又给淡回 0，玩家听到的就是"音乐没了"。工程没引 DOTween 的程序集，走反射。
        /// </summary>
        internal static void KillTweens(object target)
        {
            if (target == null) return;
            try
            {
                var t = System.Type.GetType("DG.Tweening.DOTween, DOTween");
                var m = t?.GetMethod("Kill", new[] { typeof(object), typeof(bool) });
                m?.Invoke(null, new object[] { target, false });
            }
            catch { }
        }

        // ---------- UI ----------

        static void RefreshUI()
        {
            var lm = Singleton<LevelDataManager>.Instance;
            LevelEventHander.CallMoneyUpdateEvent(lm.Money);
            LevelEventHander.CallRockUpdateEvent(lm.Rock);
            LevelEventHander.CallTimeUpdateEvent(ReflectionCache.Time_Second(Singleton<LevelTimeManager>.Instance));
        }

        // ---------- 工具 ----------

        /// <summary>
        /// 取塔模板。两套口径并存，谁也不删：
        ///  稳定身份键（asset+类型+语义ID）—— 不依赖名字，能认出"同名的两座塔"是两回事；
        ///  原来的按名四级兜底 —— 旧档（没有 Template 字段）和老 mod 塔只能走这条。
        /// PreferStableKey 决定谁先试；默认按名先试（零回归），稳定键 + 骨架重建兜底。
        /// </summary>
        static GameObject ResolveTowerTemplate(TowerInstance ts)
        {
            if (TemplateRegistry.Enable && TemplateRegistry.PreferStableKey)
            {
                var t0 = TemplateRegistry.ResolveTemplate(ts.Template, ts.Object, out _);
                if (t0 != null) return t0;
            }

            var prefab = FindTowerPrefab(ts.PrefabName);
            if (prefab != null) return prefab;

            if (TemplateRegistry.Enable)
            {
                var t1 = TemplateRegistry.ResolveTemplate(ts.Template, ts.Object, out var how);
                if (t1 != null)
                {
                    ModLog.I("[Template] 塔 " + ts.PrefabName + " 按名找不到 -> 用 " + how + " 重建");
                    return t1;
                }
            }
            return null;
        }

        /// <summary>
        /// 按存档里的组件类型名（例如 mod 的 MangoShapeEnemy）现搭一只敌人：
        /// 不依赖预制体、不依赖 mod 自己的注册表，能拿到的就是"类型对了、位置对了、字段随后覆盖"。
        /// </summary>
        static readonly HashSet<GameObject> _tempPrefabs = new();

        /// <summary>
        /// 重载关卡时禁止"复用原实例"。跨关卡重载会把旧关卡的塔全部销毁，
        /// 复用它等于拿一个正在被销毁的对象继续用 —— 实测在装了塔配置编辑器的实例上
        /// 直接原生崩溃（Player.log 里 Crash!!!，无托管栈）。
        /// </summary>
        public static bool DisableReuse;

        /// <summary>
        /// 血量单独兜一道：Enemy.Init 会把 health 重置成数值资产的上限，而"没有数值资产"的
        /// mod 敌人（预制体拿不到、只能现搭的那种）会被清成 0 —— 字段还原救不回来时用存档值顶上。
        /// </summary>
        static void ForceEnemyVitals(GameObject go, EnemyInstance snap)
        {
            if (go == null || snap?.Object == null) return;
            var en = go.GetComponent<Enemy>() ?? go.GetComponentInChildren<Enemy>(true);
            if (en == null) return;
            int hp = ReadIntField(snap.Object, "health");
            int maxHp = ReadIntField(snap.Object, "maxHealth");
            try
            {
                if (maxHp > 0) en.MaxHealth = maxHp;
                if (hp > 0) en.Health = hp;
            }
            catch { }
        }

        static int ReadIntField(GameObjectSnap snap, string name)
        {
            if (snap?.Components == null) return -1;
            foreach (var cs in snap.Components)
            {
                var fields = cs?.Fields;
                if (fields == null || fields.Names == null || fields.Items == null) continue;
                for (int i = 0; i < fields.Names.Count && i < fields.Items.Count; i++)
                {
                    if (fields.Names[i] != name) continue;
                    var v = fields.Items[i];
                    if (v == null || v.Kind != VKind.Prim) continue;
                    int parsed;
                    if (!string.IsNullOrEmpty(v.Prim) && int.TryParse(v.Prim, out parsed)) return parsed;
                }
            }
            return -1;
        }

        /// <summary>
        /// 空壳/裸建的对象没有预制体带来的 sprite，只能按快照里记的精灵名去已加载资源里找回来。
        /// 不做这一步，围墙就是"看不见的墙"（实测 TruthCircalWall_0 图=空精灵）。
        /// </summary>
        static void ApplySprite(GameObject go, EnemyInstance es)
        {
            if (go == null || es.Object == null || string.IsNullOrEmpty(es.Object.SpriteName)) return;
            var sr = go.GetComponent<SpriteRenderer>() ?? go.GetComponentInChildren<SpriteRenderer>(true);
            if (sr == null) return;
            foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
            {
                if (sp == null || sp.name != es.Object.SpriteName) continue;
                sr.sprite = sp;
                return;
            }
            ModLog.W("[Enemy] 精灵没找到： " + es.Object.SpriteName + "（" + es.GoName + " 会是空白）");
        }

        /// <summary>按快照记的组件类型给空壳补齐引擎组件（SpriteRenderer / Rigidbody2D / Collider…）。</summary>
        static void AddMissingComponents(GameObject go, EnemyInstance es)
        {
            if (go == null) return;
            var names = new List<string>();
            if (es.Object != null)
            {
                if (es.Object.EngineTypes != null) names.AddRange(es.Object.EngineTypes);
                if (es.Object.Components != null) foreach (var cs in es.Object.Components) if (cs != null && !string.IsNullOrEmpty(cs.TypeName)) names.Add(cs.TypeName);
            }
            foreach (var tn in names)
            {
                if (string.IsNullOrEmpty(tn)) continue;
                var ct = FindComponentType(tn);
                if (ct == null || ct == typeof(Transform) || ct == typeof(RectTransform)) continue;
                if (go.GetComponent(ct) != null) continue;
                try { go.AddComponent(ct); } catch { }
            }
        }

        static System.Type FindComponentType(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            // 快照里的引擎组件类型是"程序集|类型"形式（UnityEngine.CoreModule|UnityEngine.SpriteRenderer），
            // 直接拿整串比名字永远比不到（实测 SpireRenderer 补不上 ⇒ 围墙读档后看不见）。
            var tn = raw;
            var bar = tn.LastIndexOf('|');
            if (bar >= 0) tn = tn.Substring(bar + 1);
            tn = tn.Trim();
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    foreach (var ty in asm.GetTypes())
                    {
                        if (!typeof(Component).IsAssignableFrom(ty)) continue;
                        if (ty.FullName != tn && ty.Name != tn) continue;
                        return ty;
                    }
                }
                catch { }
            }
            return null;
        }

        static GameObject BuildBareEnemy(EnemyInstance es)
        {
            if (string.IsNullOrEmpty(es.TypeName)) return null;
            System.Type t = null;
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    foreach (var ty in asm.GetTypes())
                    {
                        if (ty.Name != es.TypeName || !typeof(Enemy).IsAssignableFrom(ty)) continue;
                        t = ty; break;
                    }
                }
                catch { }
                if (t != null) break;
            }
            if (t == null) return null;

            var go = new GameObject(es.TypeName + "(裸)");
            go.transform.position = new Vector3(es.Object.PosX, es.Object.PosY, 0f);
            // 只加 Enemy 组件的话，这具空壳没有 SpriteRenderer ⇒ 读档后围墙是"看不见的墙"
            // （实测 TruthCircalWall_0 图=无渲染）。按快照里记的组件类型把引擎组件补齐，
            // 后面的 RestoreFields 才灌得进 sprite。
            AddMissingComponents(go, es);
            Component comp;
            try { comp = go.AddComponent(t); }
            catch { Object.DestroyImmediate(go); return null; }
            var enemy = comp as Enemy;
            if (enemy == null) { Object.DestroyImmediate(go); return null; }

            var fallback = GetPathTargets();
            try { enemy.Init(go.transform.position, 1f, fallback, 0, false, false); } catch { }
            // 墙这类对象的外观全在 EnemyVisual 上（根节点根本没有 SpriteRenderer，
            // 实测快照里的 SpriteName 也是空的），所以补一个 EnemyVisual 再从同类身上抄字段。
            EnsureEnemyVisual(enemy);
            ApplySprite(go, es);
            ObjectRegistry.RegisterLoaded(es.Id, enemy);
            ModLog.I("[Enemy] 空壳重建 " + es.TypeName + " 位=(" + es.Object.PosX.ToString("0.00") + "," + es.Object.PosY.ToString("0.00") + ")");
            return go;
        }

        static GameObject ResolveEnemyTemplate(EnemyInstance es)
        {
            if (TemplateRegistry.Enable && TemplateRegistry.PreferStableKey)
            {
                var t0 = TemplateRegistry.ResolveTemplate(es.Template, es.Object, out _);
                if (t0 != null) return t0;
            }

            // 先按"对象名"找：mod 的围墙 NormalCircalWall / BossCircalWall2 的 C# 类型都叫 EnemyWall，
            // 只按类型找会拿到别家的墙（实测 NormalCircalWall 读档后变成 BossCircalWall2）。
            var byGo = FindEnemyPrefabByGoName(es.GoName, es.DataName);
            if (byGo != null) return byGo;

            var prefab = FindEnemyPrefab(es.PrefabName, es.DataName, es.TypeName);
            if (prefab != null) return prefab;

            if (TemplateRegistry.Enable)
            {
                var t1 = TemplateRegistry.ResolveTemplate(es.Template, es.Object, out var how);
                if (t1 != null)
                {
                    ModLog.I("[Template] 敌 " + es.PrefabName + " 按名找不到 -> 用 " + how + " 重建");
                    return t1;
                }
            }
            return null;
        }

        static GameObject ResolveBulletTemplate(BulletInstance bs)
        {
            if (TemplateRegistry.Enable && TemplateRegistry.PreferStableKey)
            {
                var t0 = TemplateRegistry.ResolveTemplate(bs.Template, bs.Object, out _);
                if (t0 != null) return t0;
            }

            var prefab = FindBulletPrefab(bs.PrefabName);
            if (prefab != null) return prefab;

            if (TemplateRegistry.Enable)
            {
                var t1 = TemplateRegistry.ResolveTemplate(bs.Template, bs.Object, out var how);
                if (t1 != null)
                {
                    ModLog.I("[Template] 弹 " + bs.PrefabName + " 按名找不到 -> 用 " + how + " 重建");
                    return t1;
                }
            }
            return null;
        }


        /// <summary>
        /// 按 towerName 找塔预制体。塔的类型很多（BarbedWall / ArrowTower / 各类 mod 塔…），
        /// 而且不同来源可能只有其中一路有：所以像敌人那样按多级兜底找，不能只认 gameConstConfig。
        /// </summary>
        static GameObject FindTowerPrefab(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            // ① 全局塔表（正规来源）
            GameObject Match(GameObject g)
            {
                if (g == null) return null;
                var tw = g.GetComponent<Tower>() ?? g.GetComponentInChildren<Tower>(true);
                if (tw == null || tw.TowerData == null) return null;
                return tw.TowerData.towerName == name ? g : null;
            }

            var all = Singleton<ConstManager>.Instance.gameConstConfig?.GetAllTowers(true);
            if (all != null)
                foreach (var g in all)
                {
                    var hit = Match(g);
                    if (hit != null) return hit;
                }

            // ② 玩家当前塔列表（锁塔模式 / 当局限定塔可能只在这里）
            try
            {
                var gd = Singleton<GameDataManager>.Instance;
                var lists = new List<List<GameObject>> { gd?.CurrentTowerList, gd?.playerTowers };
                foreach (var lst in lists)
                {
                    if (lst == null) continue;
                    foreach (var g in lst)
                    {
                        var hit = Match(g);
                        if (hit != null) return hit;
                    }
                }
            }
            catch (System.Exception e) { ModLog.W("[Restore] 塔表兜底失败: " + e.Message); }

            // ③ 场上还活着的同类塔（mod 塔常常只在场景里存在，不进全局表）——直接拿它的根物体当预制体
            foreach (var tw in Object.FindObjectsOfType<Tower>(true))
            {
                if (tw == null || tw.TowerData == null) continue;
                if (tw.TowerData.towerName != name) continue;
                return tw.transform.root.gameObject;
            }

            // ④ 全场资源里按根物体扫（最后兜底）
            foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (g == null || g.transform.parent != null) continue;
                var hit = Match(g);
                if (hit != null) return hit;
            }

            return null;
        }

        /// <summary>
        /// 按多个键找敌人预制体：enemyType（"Square"）→ enemyData 资源名（"NormalSquare"）→ 物体名。
        /// 出生点列表里的预制体不一定挂好了 enemyData，所以再退到全场实例和已加载资源里找。
        /// </summary>
        /// <summary>
        /// 能不能当"预制体来源"用。
        /// 关卡场景里的活实例不行 —— 拿它去池子 GetObject 会复制一只，原实例还留着，读档后同种敌人变两份。
        /// 但 DontDestroyOnLoad 里的常驻预制体必须能用：CustomTowerMod 这类 mod 的敌人
        /// 就是运行时 BuildPrefab + DontDestroyOnLoad 造出来的（精灵/碰撞/物理/数值全在里头），
        /// 一律按场景过滤会把它们也排除掉，读档就只能落到空壳重建、丢外观和数值。
        /// </summary>
        static bool IsUnderTemplateRoot(GameObject go)
        {
            for (var t = go != null ? go.transform : null; t != null; t = t.parent)
                if (t.name != null && t.name.Contains("LevelSaveRuntimeTemplates")) return true;
            return false;
        }

        static bool IsTemplateSource(GameObject go)
        {
            if (go == null) return false;
            var sc = go.scene;
            if (!sc.IsValid()) return true;                       // 磁盘上的真资源
            return sc.name == "DontDestroyOnLoad";                // 常驻预制体
        }

        /// <summary>按对象名（去 (Clone)）找常驻的敌人预制体，命中时优先用同名那一个。</summary>
        static GameObject FindEnemyPrefabByGoName(string goName, string dataName)
        {
            if (string.IsNullOrEmpty(goName)) { ModLog.I("[Enemy] 按对象名找：GoName 为空，跳过"); return null; }
            int cand = 0, same = 0, tmpl = 0;
            // 场景里的墙叫 TruthCircalWall_0 这种带序号的，池里的预制体叫 TruthCircalWall —— 去掉尾部 _N 再比一次
            var goBase = System.Text.RegularExpressions.Regex.Replace(goName, @"_\d+$", "").Trim();
            var list = new List<Enemy>();
            list.AddRange(Object.FindObjectsOfType<Enemy>(true));
            list.AddRange(Resources.FindObjectsOfTypeAll<Enemy>());
            foreach (var e in list)
            {
                if (e == null) continue;
                var root = e.transform.root;
                if (root == null) continue;
                cand++;
                var rn = root.name.Replace("(Clone)", "").Trim();
                if (rn != goName && rn != goBase) continue;
                same++;
                if (!IsTemplateSource(root.gameObject)) continue;
                tmpl++;
                if (!string.IsNullOrEmpty(dataName) && e.enemyData != null && e.enemyData.name != dataName) continue;
                return root.gameObject;
            }
            if (same == 0 || tmpl == 0)
                ModLog.I($"[Enemy] 按对象名找 \"{goName}\" 没命中：候选={cand} 同名={same} 同名且常驻={tmpl}");
            return null;
        }

        static GameObject FindEnemyPrefab(string typeName, string dataName, string csharpType = null)
        {
            // ① 先按"敌人组件类型名"精确找：灰白里程这类包里，同一种 enemyType（Hexagon）
            //    下有 LargeHexagon / NormalHexagon 多个变体，只按名字找会拿到错的那一个
            //    （实测存档里 3 只 LargeHexagon(360/440 血) 读档后变成 NormalHexagon(160 血)）。
            if (!string.IsNullOrEmpty(csharpType))
            {
                GameObject best = null;
                foreach (var e in Object.FindObjectsOfType<Enemy>(true))
                {
                    if (e == null || e.GetType().Name != csharpType) continue;
                    if (!IsTemplateSource(e.gameObject)) continue;
                    if (!string.IsNullOrEmpty(dataName) && e.enemyData != null && e.enemyData.name == dataName)
                        return e.transform.root.gameObject;
                    if (best == null) best = e.transform.root.gameObject;
                }
                foreach (var e in Resources.FindObjectsOfTypeAll<Enemy>())
                {
                    if (e == null || e.GetType().Name != csharpType) continue;
                    if (!IsTemplateSource(e.gameObject)) continue;
                    if (!string.IsNullOrEmpty(dataName) && e.enemyData != null && e.enemyData.name == dataName)
                        return e.transform.root.gameObject;
                    if (best == null) best = e.transform.root.gameObject;
                }
                if (best != null) return best;
            }

            var keys = new List<string>(3);
            if (!string.IsNullOrEmpty(typeName)) keys.Add(typeName);
            if (!string.IsNullOrEmpty(dataName)) keys.Add(dataName);

            var sm = Singleton<LevelSpawnManager>.Instance;

            // ① 当前时间状态的出生表（战斗中通常已填好；准备阶段往往是空的）
            if (sm?.EnemySpawnList != null)
                foreach (var g in sm.EnemySpawnList)
                {
                    if (g == null) continue;
                    if (MatchEnemyPrefab(g, keys)) return g;
                }

            // ② 关卡数据里的全关敌人表 —— 这一路不依赖时间状态事件，
            //    准备阶段（还没发生过 TimeState 切换）也能拿到 prefab。
            foreach (var g in GetLevelEnemyPrefabs())
                if (MatchEnemyPrefab(g, keys)) return g;

            foreach (var e in Object.FindObjectsOfType<Enemy>(true))
            {
                if (e == null) continue;
                if (!MatchEnemyKeys(e, keys)) continue;
                var root = e.transform.root.gameObject;
                return root;
            }

            foreach (var g in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (g == null) continue;
                if (!MatchEnemyPrefab(g, keys)) continue;
                if (g.transform.parent != null) continue;   // 只要根上带的
                return g;
            }

            return null;
        }

        static readonly List<GameObject> _levelEnemyPrefabs = new();
        static bool _levelPrefabsBuilt;

        /// <summary>
        /// 从 LevelSpawnManager.levelData.enemySpawnDataList 里取出全关的敌人 prefab。
        /// LevelSpawnManager.enemySpawnList 只在 OnTimeStateChangeEvent 里按 (day, timeState) 追加，
        /// 关卡加载的 Init 并不填它 —— 所以准备阶段读档时那张表是空的，必须走这一路。
        /// </summary>
        static List<GameObject> GetLevelEnemyPrefabs()
        {
            if (_levelPrefabsBuilt) return _levelEnemyPrefabs;
            _levelEnemyPrefabs.Clear();
            _levelPrefabsBuilt = true;

            try
            {
                var sm = Singleton<LevelSpawnManager>.Instance;
                if (sm == null) return _levelEnemyPrefabs;

                var levelData = ReflectionCache.Spawn_LevelData(sm);
                var list = levelData != null ? levelData.enemySpawnDataList : null;
                if (list == null) return _levelEnemyPrefabs;

                foreach (var d in list)
                {
                    if (d == null || d.enemyPrefab == null) continue;
                    if (!_levelEnemyPrefabs.Contains(d.enemyPrefab)) _levelEnemyPrefabs.Add(d.enemyPrefab);
                }
            }
            catch (System.Exception e)
            {
                ModLog.W("[Enemy] 读取关卡敌人表失败: " + e.Message);
            }

            return _levelEnemyPrefabs;
        }

        static bool MatchEnemyPrefab(GameObject g, List<string> keys)
        {
            var e = g.GetComponent<Enemy>() ?? g.GetComponentInChildren<Enemy>(true);
            if (e != null && MatchEnemyKeys(e, keys)) return true;

            var clean = g.name.Replace("(Clone)", "");
            return keys.Contains(clean);
        }

        static bool MatchEnemyKeys(Enemy e, List<string> keys)
        {
            if (e == null) return false;
            if (e.enemyData != null)
            {
                if (!string.IsNullOrEmpty(e.enemyData.enemyType) && keys.Contains(e.enemyData.enemyType)) return true;
                if (!string.IsNullOrEmpty(e.enemyData.name) && keys.Contains(e.enemyData.name)) return true;
            }
            var clean = e.gameObject.name.Replace("(Clone)", "");
            return keys.Contains(clean);
        }

        static GameObject FindBulletPrefab(string name)
        {
            var towers = Singleton<ConstManager>.Instance.gameConstConfig.GetAllTowers(true);
            foreach (var t in towers)
            {
                var tw = t?.GetComponent<Tower>();
                if (tw?.TowerData?.bulletPrefab != null &&
                    tw.TowerData.bulletPrefab.name == name)
                    return tw.TowerData.bulletPrefab;
            }

            var pool = GameObject.Find(name + "Pool");
            if (pool != null && pool.transform.childCount > 0)
                return pool.transform.GetChild(0).gameObject;

            return null;
        }

        static List<TargetPosition> GetPathTargets()
        {
            var sp = Object.FindObjectsOfType<EnemySpawnpoint>().FirstOrDefault(x => x != null);

            // 1) 出生点的列表里还活着的项先用着
            if (sp != null && sp.targetList != null)
            {
                var ok = new List<TargetPosition>();
                foreach (var t in sp.targetList) if (t != null) ok.Add(t);
                if (ok.Count > 0) return ok;
            }

            // 2) 全死了：出生点是对象池复用的，列表还指着上一关那批已经被销毁的路径点
            //    （跨关卡重载 ⇒ UnloadLevel 把旧关卡的 TargetPosition 一起销毁）。
            //    mod 敌人重写 GetNextPos 时会直接 targetList[i].radio 空引用，表现为敌人定在原地抖动，
            //    日志里刷 [EXC] Enemy.Update NullReferenceException。这里用新关卡里"活着"的路径点重排。
            var live = new List<TargetPosition>(Object.FindObjectsOfType<TargetPosition>());
            if (live.Count == 0) return new List<TargetPosition>();

            var byParent = live.GroupBy(t => t.transform.parent).OrderByDescending(g => g.Count()).First();
            if (byParent.Count() == live.Count)
                return byParent.OrderBy(t => t.transform.GetSiblingIndex()).ToList();

            var start = sp != null ? (Vector2)sp.transform.position : (Vector2)live[0].transform.position;
            var rest = new List<TargetPosition>(live);
            var chain = new List<TargetPosition>();
            var cur = start;
            while (rest.Count > 0)
            {
                int best = 0;
                float bestD = float.MaxValue;
                for (int i = 0; i < rest.Count; i++)
                {
                    float d = ((Vector2)rest[i].transform.position - cur).sqrMagnitude;
                    if (d < bestD) { bestD = d; best = i; }
                }
                chain.Add(rest[best]);
                cur = rest[best].transform.position;
                rest.RemoveAt(best);
            }
            ModLog.I($"[Enemy] 出生点路径点全是失效引用，按最近邻重排 {chain.Count} 个（出生点 {(sp != null ? sp.name : "无")}）");
            return chain;
        }
    }
}
