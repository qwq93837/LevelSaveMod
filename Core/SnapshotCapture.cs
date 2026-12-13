using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class SnapshotCapture
    {
        static readonly System.Reflection.FieldInfo _fTowerLock =
            typeof(Tower).GetField("lockTarget", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);


        /// <summary>
        /// 克隆体的"本体名"：从组件往上走，遇到池子容器（名字含 Pool / ObjectPool / &lt;）就停，
        /// 取离开池子前的那一层名字。池里的克隆直接取 transform.root 会拿到 "ObjectPool"（实测踩过）。
        /// </summary>
        static string CloneRootName(Component c)
        {
            if (c == null) return "";
            string best = c.gameObject.name.Replace("(Clone)", "").Trim();
            for (var t = c.transform.parent; t != null; t = t.parent)
            {
                var n = (t.name ?? "").Replace("(Clone)", "").Trim();
                if (n.Length == 0) continue;
                if (n.Contains("ObjectPool") || n.Contains("Pool") || n.Contains("<")) break;
                best = n;
            }
            return best;
        }

        static readonly AccessTools.FieldRef<Bullet, int> _bAttackPower = AccessTools.FieldRefAccess<Bullet, int>("attackPower");
        static readonly AccessTools.FieldRef<Bullet, int> _bPenetration = AccessTools.FieldRefAccess<Bullet, int>("penetrationTimes");
        static readonly AccessTools.FieldRef<Bullet, int> _bBounce = AccessTools.FieldRefAccess<Bullet, int>("bounceTimes");
        static readonly AccessTools.FieldRef<Bullet, float> _bFlyingTime = AccessTools.FieldRefAccess<Bullet, float>("flyingTime");
        static readonly AccessTools.FieldRef<Bullet, float> _bStateTime = AccessTools.FieldRefAccess<Bullet, float>("stateTime");
        static readonly AccessTools.FieldRef<Bullet, float> _bExistTime = AccessTools.FieldRefAccess<Bullet, float>("exsitTime");
        static readonly AccessTools.FieldRef<Bullet, EnemyStateData_SO> _bEnemyState = AccessTools.FieldRefAccess<Bullet, EnemyStateData_SO>("enemyState");
        static readonly AccessTools.FieldRef<Bullet, Tower> _bTower = AccessTools.FieldRefAccess<Bullet, Tower>("tower1");

        /// <summary>当前关卡在组内的下标；取不到返回 -1（不要拿 0 兜底，0 可能正好是别的关卡）。</summary>
        /// <summary>
        /// 关卡身份。<c>LevelData_SO.name</c> 在"地图替换"类 mod 造出来的关卡上是空的
        /// （实测一统日不落的 5-8：组名、关卡资源名都空），那时退回显示名当身份，
        /// 前缀"名:" 标明这不是资源名。
        /// </summary>
        /// <summary>
        /// 选中塔：详情页开着的那一座（关掉详情页时 currentTower 也是 null，两者等价）。
        /// </summary>
        static void CaptureSelectedTower(Snapshot snap)
        {
            try
            {
                var ip = UnityEngine.Object.FindObjectOfType<TowerInfoPanelController>();
                Tower t = null;
                if (ip != null) t = AccessTools.FieldRefAccess<TowerInfoPanelController, Tower>("currentTower")(ip);
                if (t != null)
                {
                    snap.HasSelectedTower = true;
                    snap.SelectedTowerName = t.TowerData != null ? t.TowerData.towerName : t.name.Replace("(Clone)", "");
                    snap.SelectedTowerX = t.transform.position.x;
                    snap.SelectedTowerY = t.transform.position.y;
                }
                ModLog.I("[Capture] 选中塔=" + (t == null ? "无" : snap.SelectedTowerName
                    + " @(" + snap.SelectedTowerX.ToString("0.0") + "," + snap.SelectedTowerY.ToString("0.0") + ")"));
            }
            catch (System.Exception e) { ModLog.W("[Capture] 选中塔读取失败: " + e.Message); }
        }

        /// <summary>
        /// 卡槽：把 profile 里的 currentTowerList 按槽位顺序记成塔名。
        /// 存名字不存引用 —— 读档时预制体可能已经换了一份（跨实例/换关卡），按名字找最稳。
        /// </summary>
        static List<string> CaptureCardSlots()
        {
            var result = new List<string>();
            try
            {
                var gd = Singleton<GameDataManager>.Instance;
                if (gd == null || gd.CurrentTowerList == null) return result;
                foreach (var go in gd.CurrentTowerList)
                {
                    if (go == null) { result.Add(""); continue; }
                    string name = null;
                    try
                    {
                        var tw = go.GetComponent<Tower>() ?? go.GetComponentInChildren<Tower>(true);
                        if (tw != null && tw.TowerData != null) name = tw.TowerData.towerName;
                    }
                    catch { }
                    if (string.IsNullOrEmpty(name)) name = go.name.Replace("(Clone)", "");
                    result.Add(name);
                }
            }
            catch (System.Exception e) { ModLog.W("[Capture] 卡槽读取失败: " + e.Message); }
            ModLog.I("[Capture] 卡槽 " + result.Count + " 格：" + string.Join(",", result.ToArray()));
            return result;
        }

        public static string LevelDataKeyOf(GameManager gm)
        {
            if (gm == null) return "";
            if (gm.currentLevelData != null && !string.IsNullOrEmpty(gm.currentLevelData.name))
                return gm.currentLevelData.name;
            var g = gm.currentLevelDataGroup;
            if (g != null && !string.IsNullOrEmpty(g.levelNameText)) return "名:" + g.levelNameText;
            return "";
        }

        static object Prop(object o, string name)
        {
            if (o == null) return null;
            var p = o.GetType().GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (p != null) return p.GetValue(o);
            var f = o.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            return f?.GetValue(o);
        }

        static float ToF(object o) { try { return System.Convert.ToSingle(o); } catch { return 0f; } }

        /// <summary>循环音乐状态（BGM/BGS/ME 三个 AudioSource）。</summary>
        public static List<AudioSnap> AudioStateOf()
        {
            var res = new List<AudioSnap>();
            try
            {
                var am = Singleton<AudioManager>.Instance;
                if (am == null) return res;
                // AudioSource 在 UnityEngine.AudioModule 里，工程没引那个程序集 —— 全程走反射。
                var getSrc = am.GetType().GetMethod("GetAudioSource");
                foreach (var type in new[] { AudioType.BGM, AudioType.BGS, AudioType.ME })
                {
                    object src = null;
                    try { src = getSrc.Invoke(am, new object[] { type }); } catch { }
                    if (src == null) continue;
                    // AudioSource 是 UnityEngine.Object，被销毁时 == null 成立（走 Unity 的伪 null）
                    if (!(src is UnityEngine.Object uo) || uo == null) continue;
                    var clip = Prop(src, "clip");
                    if (clip == null) continue;
                    string clipName = Prop(clip, "name") as string;
                    if (string.IsNullOrEmpty(clipName)) continue;
                    res.Add(new AudioSnap
                    {
                        Type = (int)type,
                        Clip = clipName,
                        Time = ToF(Prop(src, "time")),
                        Volume = ToF(Prop(src, "volume")),
                        Loop = Prop(src, "loop") is bool lp ? lp : true,
                        // ★ 以前这里写的是「isPlaying 且音量>0.02 才算在放」，把「在播但音量被淡到 0」记成了没在放。
                        //   后果：读档时走"静音不动"分支 ⇒ 关卡音乐再也不回来（cris：战斗中读档音乐没了）。
                        //   现在如实记 isPlaying，音量另存原值；要不要出声由还原阶段决定（见 RestoreAudioLate）。
                        Playing = Prop(src, "isPlaying") is bool pl && pl,
                    });
                }
                if (res.Count > 0)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var a in res) sb.Append(sb.Length > 0 ? "；" : "").Append((AudioType)a.Type).Append("=").Append(a.Clip)
                        .Append(" ").Append(a.Time.ToString("0.00")).Append("s 播=" ).Append(a.Playing);
                    ModLog.I("[Capture] 音乐 " + sb);
                }
            }
            catch (System.Exception e) { ModLog.W("[Capture] 音乐状态读取失败: " + e.Message); }
            return res;
        }

        /// <summary>倍速按钮当前档位（暂停档=0）。找不到就 -1。</summary>
        public static int TimeScaleIndexOf()
        {
            try
            {
                TimeScaleController best = null;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TimeScaleController>())
                {
                    if (t == null) continue;
                    // 关卡里那个的 timePanel 是显示的；主菜单那个一直挂在场景里但面板关着
                    if (t.timePanel != null && t.timePanel.activeInHierarchy) { best = t; break; }
                    if (best == null) best = t;
                }
                if (best == null) return -1;
                return best.GetCurrentIndex();
            }
            catch { return -1; }
        }

        /// <summary>建造栏每张塔卡的冷却剩余/总量（BuildButton 的私有 cdTime/cdTimeTotal）。</summary>
        public static List<Snapshot.BuildCdState> BuildCooldownsOf()
        {
            var res = new List<Snapshot.BuildCdState>();
            try
            {
                var bpc = UnityEngine.Object.FindObjectOfType<BuildPanelController>();
                var list = bpc != null ? bpc.BuildButtonList : null;
                if (list == null) return res;
                foreach (var b in list)
                {
                    if (b == null) continue;
                    string n = null;
                    try { if (b.Tower != null && b.Tower.TowerData != null) n = b.Tower.TowerData.towerName; } catch { }
                    if (string.IsNullOrEmpty(n)) n = b.name;
                    res.Add(new Snapshot.BuildCdState { Tower = n, Cd = CdOf(b), Total = CdTotalOf(b) });
                }
            }
            catch (System.Exception e) { ModLog.W("[Capture] 卡槽冷却读取失败: " + e.Message); }
            int active = 0;
            foreach (var x in res) if (x.Cd > 0.01f) active++;
            ModLog.I("[Capture] 卡槽冷却 " + res.Count + " 个（在冷却 " + active + " 个）");
            return res;
        }

        internal static readonly HarmonyLib.AccessTools.FieldRef<BuildButton, float> _bbCd =
            HarmonyLib.AccessTools.FieldRefAccess<BuildButton, float>("cdTime");
        internal static readonly HarmonyLib.AccessTools.FieldRef<BuildButton, float> _bbCdTotal =
            HarmonyLib.AccessTools.FieldRefAccess<BuildButton, float>("cdTimeTotal");
        internal static float CdOf(BuildButton b) { try { return _bbCd(b); } catch { return 0f; } }
        internal static float CdTotalOf(BuildButton b) { try { return _bbCdTotal(b); } catch { return 0f; } }

        /// <summary>固定选卡时的塔名列表（GameDataManager.CurrentTowerList）。</summary>
        public static List<string> LockTowerNamesOf(GameManager gm)
        {
            var res = new List<string>();
            try
            {
                var gd = Singleton<GameDataManager>.Instance;
                var list = gd?.CurrentTowerList;
                if (list == null) return res;
                foreach (var go in list)
                {
                    if (go == null) continue;
                    string n = null;
                    try { var tw = go.GetComponent<Tower>(); if (tw != null && tw.TowerData != null) n = tw.TowerData.towerName; } catch { }
                    if (string.IsNullOrEmpty(n)) n = go.name.Replace("(Clone)", "");
                    res.Add(n);
                }
            }
            catch (System.Exception e) { ModLog.W("[Capture] 选卡清单读取失败: " + e.Message); }
            if (res.Count > 0) ModLog.I("[Capture] 选卡清单 " + res.Count + "：" + string.Join(",", res.ToArray()));
            return res;
        }

        public static int CurrentLevelIndex(GameManager gm)
        {
            if (gm == null || gm.currentLevelDataGroup?.levelDatas == null) return -1;
            var arr = gm.currentLevelDataGroup.levelDatas;
            var cur = gm.currentLevelData;
            int idx = cur == null ? -1 : System.Array.IndexOf(arr, cur);
            if (idx >= 0) return idx;
            // 战役/挑战关是运行时拼出来的关卡数据，不是组里那个资源实例（IndexOf 必然 -1）。
            // 这关组里只有一关时，索引根本不用猜；多关就按名字对一遍。
            if (arr.Length == 1) return 0;
            if (cur != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    var ld = arr[i];
                    if (ld == null) continue;
                    if (ld.name == cur.name) return i;
                    if (ld.levelPrefab != null && cur.levelPrefab != null && ld.levelPrefab.name == cur.levelPrefab.name) return i;
                }
            }
            return -1;
        }

        public static Snapshot Capture()
        {
            var __sw = System.Diagnostics.Stopwatch.StartNew();
            try { return CaptureInner(); }
            finally
            {
                __sw.Stop();
                ModLog.I("[性能] 存档抓拍耗时 " + __sw.ElapsedMilliseconds + "ms（首次会明显更久：反射/序列化还没预热）");
            }
        }

        internal static long MsTemplate, MsComponent;

        static Snapshot CaptureInner()
        {
            MsTemplate = MsComponent = 0;
            var gm = Singleton<GameManager>.Instance;
            if (gm?.currentLevelDataGroup == null) return null;

            UniversalSerializer.ResetInlineOrdinals();
            ObjectRegistry.BeginCapture();

            var snap = new Snapshot
            {
                Area = AreaStateIO.Capture(),
                ModManagers = ManagerStateIO.Capture(),
            SceneMods = SceneModStateIO.Capture(),
            StaticFields = StaticModStateIO.Capture(),
                ModObjectDicts = ModObjectDictIO.Capture(),
                SavedAt = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ModVersion = Plugin.Version,
                LevelName = gm.currentLevelDataGroup.levelNameText,
                LevelGroup = gm.currentLevelDataGroup.name,
                LevelIndex = CurrentLevelIndex(gm),   // -1 = 这关不在组的 levelDatas 里（战役/挑战变体是运行时拼的）
                LevelDataKey = LevelDataKeyOf(gm),
                MapMod = MapModProbe.CurrentProvider(),
                RandomState = RngState.Capture(),   // 全局随机数状态：读档后接着同一条序列走   // 这张地图是不是 .mapmod 造的；是就把文件名记下来（列表/读档只看这个）
                Plugins = PluginFiles.Current(),           // 存档时的 mod 文件名单：之后对比就知道哪些 mod 被删了
                LockTowerNames = LockTowerNamesOf(gm),
                BuildCooldowns = BuildCooldownsOf(),
                Audio = AudioStateOf(),
                ChapterName = gm.currentLevelDataGroup.levelChapterNameText,
                ChallengeIdx = gm.currentChallengeIndex,
                Difficulty = (int)Singleton<GameDataManager>.Instance.LevelDifficulty,
            };
            ModLog.I("[地图mod] 本次存档的关卡来源="
                + (string.IsNullOrEmpty(snap.MapMod) ? "原版关卡（不需要地图 mod）" : snap.MapMod));

            // 资源
            var lm = Singleton<LevelDataManager>.Instance;
            snap.Money = lm.Money;
            snap.Rock = lm.Rock;
            snap.TechLevel = lm.TechLevel;
            snap.KillCount = lm.EnemyKillCount;

            // 时间
            var tm = Singleton<LevelTimeManager>.Instance;
            snap.Day = ReflectionCache.Time_Day(tm);
            snap.Second = ReflectionCache.Time_Second(tm);
            snap.TimeState = (int)ReflectionCache.Time_State(tm);

            // 波次
            var sm = Singleton<LevelSpawnManager>.Instance;
            // 这一时刻"一波的间隔"本身是关卡配置（dayData.waveCD × 难度/时段系数），
            // 读档时关卡资源会重新载入，所以只记下来核对，不用写回。
            snap.SpawnPerWave = ReflectionCache.Spawn_PerWave(sm);
            snap.SpawnMul = ReflectionCache.Spawn_Mul(sm);
            snap.EveningWaveCount = ReflectionCache.Spawn_WaveCount(sm);
            snap.WaveCooldown = ReflectionCache.Spawn_WaveCooldown(sm);
            snap.FirstWave = ReflectionCache.Spawn_FirstWave(sm);
            snap.SpawnStrength = ReflectionCache.Spawn_Strength(sm);
            snap.LevelStrength = ReflectionCache.Spawn_LevelStrength(sm);
            snap.LevelStrengthPerWave = ReflectionCache.Spawn_LevelPerWave(sm);
            snap.SpawnDay = ReflectionCache.Spawn_Day(sm);
            snap.SpawnTimeState = (int)ReflectionCache.Spawn_TimeState(sm);

            // v4：刷怪开关 / 血量倍率 / 出生点权重
            snap.SpawnLevelStart = ReflectionCache.Spawn_LevelStart(sm);
            snap.HpExtraMulRate = ReflectionCache.Spawn_HpMul(sm);
            snap.Spawnpoints.Clear();
            foreach (var sp in Object.FindObjectsOfType<EnemySpawnpoint>())
            {
                if (sp == null) continue;
                snap.Spawnpoints.Add(new SpawnpointSnap
                {
                    X = sp.transform.position.x,
                    Y = sp.transform.position.y,
                    SpawnValue = sp.spawnValue,
                    SpawnRadio = sp.spawnRadio,
                });
            }
            // v4 兜底层：两个管理器上的全部数值字段（含增长值 / 轮次 / 冷却 / 倍率 / 开关）
            snap.SpawnFields = FieldBag.Capture(sm);
            snap.TimeFields = FieldBag.Capture(tm);
            ModLog.I("[Capture] 刷怪管理器字段：" + FieldBag.Describe(snap.SpawnFields));
            ModLog.I("[Capture] 时间管理器字段：" + FieldBag.Describe(snap.TimeFields));

            string waveCdText;
            try { waveCdText = sm.GetWaveCD(ReflectionCache.Spawn_Day(sm), ReflectionCache.Spawn_TimeState(sm)).ToString("0.00"); }
            catch { waveCdText = "?"; }
            ModLog.I($"[Capture] 波次 第{snap.SpawnDay + 1}天 {(TimeState)snap.SpawnTimeState} 冷却={snap.WaveCooldown:F2}" +
                $" 冷却间隔={waveCdText} 首波={snap.FirstWave} 强度={snap.SpawnStrength:F2}/{snap.SpawnPerWave:F2}" +
                $" 傍晚波={snap.EveningWaveCount} hp倍率={snap.HpExtraMulRate:F2} 开刷={snap.SpawnLevelStart} 出生点={snap.Spawnpoints.Count}");

            // 游戏状态本身也要存：读档时按存档那一刻还原，而不是按"点读档时的现值"
            snap.TimeScale = Time.timeScale;
            snap.TimeScaleIndex = TimeScaleIndexOf();
            snap.LevelState = (int)Singleton<LevelStateManager>.Instance.CurrentLevelState;

            var cam = Camera.main;
            if (cam != null)
            {
                snap.Coroutines = CoroutineTimers.Enabled ? CoroutineTimers.Capture() : new System.Collections.Generic.List<CoroutineState>();
            snap.HasCamera = true;
                var cp = cam.transform.position;
                snap.CamX = cp.x; snap.CamY = cp.y; snap.CamZ = cp.z;
                snap.CamSize = cam.orthographicSize;
            try
            {
                var cc = Singleton<CameraController>.Instance;
                if (cc != null) snap.CamState = HarmonyLib.AccessTools.FieldRefAccess<CameraController, int>("cameraState")(cc);
            }
            catch { }
            }

            // 关卡内界面状态（字幕/横幅/可见性）
            snap.UI = UISnapshot.Capture();
            snap.UITruncated = UISnapshot.LastTruncated;
            snap.UINodes = UISnapshot.CaptureNodes();
            snap.Broadcasts = UISnapshot.CaptureBroadcasts();
            snap.CardSlots = CaptureCardSlots();
            CaptureSelectedTower(snap);
            snap.PrepareBarIn = PrepareBarProbe.IsIn();

            // 场景中预先存在的对象（路径点 / 出生点）：必须登记 ID，
            // 否则敌人 targetList 里的 ObjectRef 在读档时解析成 null。
            foreach (var tp in Object.FindObjectsOfType<TargetPosition>())
            {
                if (tp == null) continue;
                snap.SceneObjects.Add(new SceneObjRef
                {
                    Id = ObjectRegistry.Assign(tp),
                    TypeName = "TargetPosition",
                    X = tp.transform.position.x,
                    Y = tp.transform.position.y,
                    Z = tp.transform.position.z,
                });
            }

            foreach (var sp in Object.FindObjectsOfType<EnemySpawnpoint>())
            {
                if (sp == null) continue;
                snap.SceneObjects.Add(new SceneObjRef
                {
                    Id = ObjectRegistry.Assign(sp),
                    TypeName = "EnemySpawnpoint",
                    X = sp.transform.position.x,
                    Y = sp.transform.position.y,
                    Z = sp.transform.position.z,
                });
            }

            // SunTower
            var sun = Object.FindObjectOfType<SunTower>();
            if (sun != null)
                snap.SunTower = ComponentSnapshotter.Capture(sun.gameObject, "SunTower");

            // 塔
            // ★ 必须按位置排序：FindObjectsOfType 返回的是"场景内部顺序"，读档重建后顺序会变，
            //   于是"存档里的第 0 个塔"在重新捕获时变成第 10 个 ⇒ 逐字段比对满屏都是位置差
            //   （实测 12.9161 出现在 Towers[0] 又出现在 Towers[10]，只是顺序不同）。
            //   排序后存档内容可复现，幂等比对才有意义。
            // ★ 不能按 TowerActiveState.Death 裁人：清场（ClearAll）会删掉**所有**非太阳塔，
            //   而还原只建存档里的那些 ⇒ 不对称就凭空少塔。实测 DebugLevelGroup 里少了一座
            //   FrostNovaTower：场上 20 座 → 存档 18 座 → 还原 19 座，塔数永远对不上。
            //   状态只是普通字段，原样存、原样还原即可。
            // 太阳塔单独存一份给"太阳塔字段"用，其余塔全部按普通塔存 ——
            // 只按实例排除那一个，不按类型排除：mod 常拿 SunTower 当基类/占位符
            // （灰白里程的 MiniSunTower 占位塔就是 SunTower），按类型一刀切会把它们整个漏掉。
            // 太阳塔也按普通塔存进 Towers（它同样有等级/血量/buff，漏掉就是"读档后少一座塔"），
            // 另外单独再存一份 snap.SunTower 给太阳塔专用字段用。重复存没关系：
            // 还原时先按 Towers 建齐，再按位置认领，最后把多余的清掉。
            snap.TowerLocks.Clear();
            var towerList = Object.FindObjectsOfType<Tower>()
                .Where(t => t != null && !HierarchyBuilder.IsTemplate(t))
                .OrderBy(t => Mathf.Round(t.transform.position.y * 1000f))
                .ThenBy(t => Mathf.Round(t.transform.position.x * 1000f))
                .ToArray();
            foreach (var t in towerList)
            {
                // ★ TowerData 可能为空：骨架重建出来的塔、或某个 mod 造的半成品塔都没有。
                //   以前这里直接 t.TowerData.towerName ⇒ 一次 NullReferenceException 就把整次存档废掉
                //   （实测：模板自检造出骨架塔的那一帧存档直接抛 NRE）。泛用性第一要求是"不崩"，
                //   认不出来就退回物体名 + 留痕，而不是把整个存档丢掉。
                var twName = (t.TowerData != null && !string.IsNullOrEmpty(t.TowerData.towerName))
                    ? t.TowerData.towerName
                    : t.gameObject.name.Replace("(Clone)", "");
                if (t.TowerData == null)
                    ModLog.W("[Capture] 塔 " + t.gameObject.name + " 没有 TowerData，按物体名存 " + twName);
                else
                    ModLog.I("[DBG-cap] 塔=" + twName + " 类型=" + t.GetType().Name
                        + " dataId=" + t.TowerData.GetInstanceID() + " dataName=" + t.TowerData.name
                        + " data塔名=" + t.TowerData.towerName);

                var inst = new TowerInstance
                {
                    Id = ObjectRegistry.Assign(t),
                    PrefabName = twName,
                    Template = TemplateRegistry.Capture(t.gameObject, twName),
                    Object = ComponentSnapshotter.Capture(t.gameObject, twName),
                };
                // 锁定目标：塔的 lockTarget 是一个 Transform 引用（底层 Enemy），
                // 引用没法直接存（读档后敌人是新实例），所以按"敌人类型+坐标"记下来，还原时再认回去。
                try
                {
                    var lk = _fTowerLock != null ? _fTowerLock.GetValue(t) as Transform : null;
                    var lkEnemy = lk != null ? lk.GetComponent<Enemy>() : null;
                    if (lkEnemy != null)
                        snap.TowerLocks.Add(new Snapshot.TowerLockRef
                        {
                            TowerX = t.transform.position.x,
                            TowerY = t.transform.position.y,
                            EnemyX = lkEnemy.transform.position.x,
                            EnemyY = lkEnemy.transform.position.y,
                            EnemyType = lkEnemy.GetType().Name,
                        });
                }
                catch { }

                inst.HasTiming = true;
                inst.ActiveState = (int)t.TowerActiveState;
                inst.StateTime = ReflectionCache.Tower_StateTime(t);
                inst.AttackCooldown = ReflectionCache.Tower_AtkCd(t);

                var tr = t.GetComponent<AttackTracker>();
                if (tr != null && tr.InProgress && tr.ComboTimeAtYield > 0.001f)
                {
                    inst.AttackInProgress = true;
                    inst.CoroutineStartAge = Time.time - tr.CoroutineStartTime;
                    inst.ComboTime = tr.ComboTimeAtYield;
                    inst.ComboCountAtStart = t.ComboCount;
                }

                snap.Towers.Add(inst);
            }

            // 别的 mod 挂在塔上的自定义数据（塔配置编辑器的升级历史等）：不在 Tower 的字段链上，单独存
            try { ModTowerDataIO.Capture(snap); } catch (System.Exception e) { ModLog.W("[mod塔数据] 采集异常 " + e.GetType().Name + " " + e.Message); }

            ModLog.I($"[Capture] 塔={snap.Towers.Count} 太阳塔={(snap.SunTower == null ? 0 : 1)}"
                + $" 场上塔={Object.FindObjectsOfType<Tower>().Length} 敌={snap.Enemies.Count} 弹={snap.Bullets.Count}");
            if (snap.TowerLocks.Count > 0)
                ModLog.I("[Capture] 塔的锁定目标 " + snap.TowerLocks.Count + " 座（读档后按敌人类型+坐标认回）");

            // 敌人（同样排序，理由同上）
            var enemyList = Object.FindObjectsOfType<Enemy>()
                .Where(e => e != null && e.EnemyState != EnemyState.Death && !HierarchyBuilder.IsTemplate(e))
                .OrderBy(e => Mathf.Round(e.transform.position.y * 1000f))
                .ThenBy(e => Mathf.Round(e.transform.position.x * 1000f))
                .ToArray();
            foreach (var e in enemyList)
            {
                var eType = e.enemyData != null ? e.enemyData.enemyType : null;
                var eAsset = e.enemyData != null ? e.enemyData.name : null;
                var eKey = !string.IsNullOrEmpty(eType) ? eType : (eAsset ?? e.gameObject.name);

                var hadData = e.enemyData != null;
                var goName = CloneRootName(e);
                var inst = new EnemyInstance
                {
                    Id = ObjectRegistry.Assign(e),
                    PrefabName = eKey,
                    DataName = eAsset,
                    TypeName = e.GetType().Name,
                    HadData = hadData,
                    GoName = goName,
                    Template = TemplateRegistry.Capture(e.gameObject, eKey),
                    Object = ComponentSnapshotter.Capture(e.gameObject, eKey),
                };
                // 敌人的动量：以前只给子弹存，敌人一律 HasRbVel=false ⇒ 读档后速度归零。
                var rbE = e.GetComponent<Rigidbody2D>() ?? e.GetComponentInChildren<Rigidbody2D>(true) ?? e.GetComponentInParent<Rigidbody2D>();
                if (rbE != null && inst.Object != null)
                {
                    inst.Object.HasRbVel = true;
                    inst.Object.RbVelX = rbE.velocity.x;
                    inst.Object.RbVelY = rbE.velocity.y;
                    inst.Object.RbAngularVel = rbE.angularVelocity;
                }
                snap.Enemies.Add(inst);
            }

            // 关卡是不是已经结算完了（Win/Lose 动画窗口）。这种时刻本来就不该允许存档，
            // 这里只是把它记下来，给老存档报警用。
            try { snap.LevelOver = SnapshotRestore.LevelIsOver(); } catch { }

            // 剧情信息面板是否开着（第三方插件会重放剧情，读档后要按这个状态收回去）
            try
            {
                foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || mb.GetType().Name != "InfoPanelController") continue;
                    var f = mb.GetType().GetField("panelExsit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (f != null) snap.InfoPanelOpen = (bool)f.GetValue(mb);
                    break;
                }
            }
            catch { }

            // 子弹
            if (Plugin.IncludeBullets.Value)
            {
                foreach (var b in Object.FindObjectsOfType<Bullet>())
                {
                    if (b == null || b.BulletState == BulletState.Death) continue;
                    if (HierarchyBuilder.IsTemplate(b)) continue;   // 模板不是场上的子弹

                    var bi = new BulletInstance
                    {
                        Id = ObjectRegistry.Assign(b),
                        PrefabName = b.gameObject.name.Replace("(Clone)", ""),
                        Template = TemplateRegistry.Capture(b.gameObject, b.gameObject.name.Replace("(Clone)", "")),
                        Object = ComponentSnapshotter.Capture(b.gameObject, b.gameObject.name),
                    };
                    if (b.rigidbody2D != null)
                    {
                        bi.VelX = b.rigidbody2D.velocity.x;
                        bi.VelY = b.rigidbody2D.velocity.y;
                    }

                    // 子弹的身份：伤害/穿透/反弹/飞行计时/状态/发射它的塔
                    bi.AttackPower = _bAttackPower(b);
                    bi.PenetrationTimes = _bPenetration(b);
                    bi.BounceTimes = _bBounce(b);
                    bi.FlyingTime = _bFlyingTime(b);
                    bi.StateTime = _bStateTime(b);
                    bi.ExistTime = _bExistTime(b);
                    var esc = _bEnemyState(b);
                    bi.EnemyStateName = esc != null ? esc.name : null;
                    var owner = _bTower(b);
                    if (owner != null)
                    {
                        bi.HasOwner = true;
                        bi.OwnerType = owner.GetType().Name;
                        bi.OwnerX = owner.transform.position.x;
                        bi.OwnerY = owner.transform.position.y;
                    }

                    snap.Bullets.Add(bi);
                }
            }

            // Buff
            var bm = Singleton<LevelBuffEventManager>.Instance;
            if (bm?.CurrentBuffList != null)
                foreach (var b in bm.CurrentBuffList)
                    if (bm.BuffTypeDict.TryGetValue(b, out var st) && st.Count > 0)
                    {
                        var bs = new BuffSnap { Type = (int)b };
                        foreach (var v in st) bs.Stack.Add(v);       // Stack 枚举顺序 = 栈顶 → 栈底
                        bs.Param = bs.Stack.Count > 0 ? bs.Stack[0] : 0f;
                        snap.Buffs.Add(bs);
                    }

            // VFX
            if (Plugin.IncludeVFX.Value)
            {
                snap.GameFlags = GameFlagIO.Capture();
                snap.OneShotVfx = OneShotVfxIO.Capture();
                snap.Particles = VFSCapture.CaptureParticles();
                snap.Lines = VFSCapture.CaptureLines();
                snap.Screen = VFSCapture.CaptureScreen();
            }

            ModLog.I($"[Capture] 塔{snap.Towers.Count} 敌{snap.Enemies.Count} 弹{snap.Bullets.Count} 粒子{snap.Particles.Count}");
            return snap;
        }
    }
}
