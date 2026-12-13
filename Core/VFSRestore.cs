using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class VFSRestore
    {
        static readonly FieldInfo _linePhrase = AccessTools.Field(typeof(LineVFX), "phrase");
        static readonly FieldInfo _lineStartDelay = AccessTools.Field(typeof(LineVFX), "startDelay");
        static readonly FieldInfo _lineDisplay = AccessTools.Field(typeof(LineVFX), "displayDuration");
        static readonly FieldInfo _lineFadeIn = AccessTools.Field(typeof(LineVFX), "fadeInDuration");
        static readonly FieldInfo _lineFadeOut = AccessTools.Field(typeof(LineVFX), "fadeOutDuration");

        static readonly FieldInfo _autoPushDuration = AccessTools.Field(typeof(AutoPushIntoPool), "duration");

        static VFXConfig Cfg => Singleton<VFXManager>.Instance != null ? Singleton<VFXManager>.Instance.VFXData : null;

        static bool _verifying;
        static float _verifyAt;
        static string _expect;
        static int _requested, _restored;
        internal static int RestoredCount => _restored;

        // ---------- 清理 ----------

        public static void ClearAllVFX()
        {
            foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
            {
                if (ps == null) continue;
                // 跳过屏幕天气（由 CameraController 挂载的雪/风/雨）
                if (IsWeatherParticle(ps)) continue;
                // 跳过挂在塔/敌人身上的特效：它们属于那个实体，回收会把它拆掉
                if (IsOwnedByEntity(ps.transform)) continue;

                Singleton<PoolManager>.Instance.PushObject(ps.gameObject);
            }

            foreach (var lv in UnityEngine.Object.FindObjectsOfType<LineVFX>())
            {
                if (lv == null) continue;
                if (IsOwnedByEntity(lv.transform)) continue;
                Singleton<PoolManager>.Instance.PushObject(lv.gameObject);
            }
        }

        static bool IsOwnedByEntity(Transform tr)
        {
            return tr.GetComponentInParent<Tower>() != null
                || tr.GetComponentInParent<Enemy>() != null;
        }

        /// <summary>天气/环境粒子（雪、风、暴风雨）——**不属于存档内容**：它们由天气系统自己持续生成，
        /// 存下来再还原只会得到"一堆停在原地永远不动的粒子"（实测就是这样）。
        /// 采集侧和还原侧都用这一条判断。</summary>
        internal static bool IsWeatherParticle(ParticleSystem ps)
        {
            var cam = Singleton<ScreenVFXManager>.Instance?.cameraVFX;
            if (cam == null) return false;
            // 检查是否属于雪/风/暴风雨数组
            foreach (var p in cam.snowParticle) if (p == ps) return true;
            foreach (var p in cam.windParticle) if (p == ps) return true;
            foreach (var p in cam.stormParticle) if (p == ps) return true;
            return false;
        }

        // ---------- 诊断 / 核对 ----------

        /// <summary>读档后过一会儿核对一次：场上到底还有几个带粒子的系统。</summary>
        static void ScheduleVerify(float delay = 1.0f)
        {
            _verifying = true;
            _verifyAt = Time.realtimeSinceStartup + delay;
        }

        /// <summary>还原出来的、游戏自己不回收的粒子对象：到点停发射再回池。</summary>
        static readonly Dictionary<GameObject, float> _fuse = new Dictionary<GameObject, float>();

        static void SweepFuse()
        {
            if (_fuse.Count == 0) return;
            if (Time.timeScale <= 0.001f) return;      // 暂停期间不动手，别替玩家清屏
            float now = Time.time;
            List<GameObject> gone = null;
            foreach (var kv in _fuse)
                if (kv.Key == null || now > kv.Value) (gone ??= new List<GameObject>()).Add(kv.Key);
            if (gone == null) return;
            foreach (var go in gone)
            {
                _fuse.Remove(go);
                if (go == null) continue;
                try
                {
                    var ps = go.GetComponent<ParticleSystem>();
                    if (ps != null) ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    var pool = Singleton<PoolManager>.Instance;
                    if (pool != null) pool.PushObject(go); else UnityEngine.Object.Destroy(go);
                }
                catch { }
            }
        }

        public static void Tick()
        {
            SweepStuckLines();
            SweepFuse();
            if (!_verifying) return;
            if (Time.realtimeSinceStartup < _verifyAt) return;
            _verifying = false;
            Dump("还原后核对");
        }

        /// <summary>
        /// 保险丝：LineVFX 停在"等补间回调"的两态（phrase 1 淡入 / 3 淡出）超过 1.5 秒，
        /// 说明推进它的 DOTween 已经没了（读档、暂停、或别的 mod 打断了补间），把它直接收回池子，
        /// 否则那条线会一直挂在画面上。
        /// </summary>
        static float _nextLineSweep;
        static readonly Dictionary<int, float> _lineStuckSince = new Dictionary<int, float>();

        static void SweepStuckLines()
        {
            // ★ 暂停/冻结（timeScale=0）期间一律不动手：DOTween 走的是缩放时间，
            //   暂停时补间本来就停着，这时候把线收掉等于替玩家"清屏"，属于误伤。
            if (Time.timeScale <= 0.001f) { _lineStuckSince.Clear(); return; }
            float now = Time.realtimeSinceStartup;
            if (now < _nextLineSweep) return;
            _nextLineSweep = now + 0.5f;
            try
            {
                foreach (var lv in UnityEngine.Object.FindObjectsOfType<LineVFX>())
                {
                    if (lv == null) continue;
                    int id = lv.GetInstanceID();
                    object ph = _linePhrase != null ? _linePhrase.GetValue(lv) : null;
                    int phrase = ph is int ? (int)ph : -1;
                    if (phrase != 1 && phrase != 3) { _lineStuckSince.Remove(id); continue; }
                    // 时间用"游戏时间"（Time.time，随缩放走）量：正常线的 1/3 两态只持续
                    // 淡入 0.03s / 淡出 0.15s，跑到 1.5 秒游戏时间说明推进它的补间真的没了。
                    float t0;
                    if (!_lineStuckSince.TryGetValue(id, out t0)) { _lineStuckSince[id] = Time.time; continue; }
                    if (Time.time - t0 < 1.5f) continue;
                    _lineStuckSince.Remove(id);
                    ModLog.W("[VFX] 连线卡在 phrase=" + phrase + " 超过 1.5 秒游戏时间（推进它的补间没了），直接收回池子: " + lv.gameObject.name
                        + "（正常线这两态只占 0.03~0.15 秒，暂停期间不扫）");
                    var pool = Singleton<PoolManager>.Instance;
                    if (pool != null) { try { pool.PushObject(lv.gameObject); } catch { } }
                    else lv.gameObject.SetActive(false);
                }
            }
            catch { }
        }

        static Dictionary<string, GameObject> _assetVfx;

        /// <summary>
        /// 在"已加载的资源"里按名字找一个特效 prefab（不含场景实例）。
        /// CFX4 Rays / CFX4 Circle / Tower_starSpark 这些是别的 mod 从自己的 AssetBundle 里加载的，
        /// 既不在 VFXConfig 里、读档后场景里也没有实例，但资源本身还活着，按名字能捞回来。
        /// </summary>
        static GameObject FindPrefabAsset(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (_assetVfx == null)
            {
                _assetVfx = new Dictionary<string, GameObject>();
                try
                {
                    foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                    {
                        if (go == null) continue;
                        if (go.scene.IsValid()) continue;                       // 场景实例不要
                        if (go.GetComponent<ParticleSystem>() == null && go.GetComponent<LineVFX>() == null) continue;
                        if (!_assetVfx.ContainsKey(go.name)) _assetVfx[go.name] = go;
                    }
                }
                catch (Exception e) { ModLog.W("[VFX] 扫描资源里的特效 prefab 失败: " + e.Message); }
                ModLog.I($"[VFX] 资源里可当模板的特效 prefab {_assetVfx.Count} 个");
            }
            return _assetVfx.TryGetValue(name, out var g) ? g : null;
        }

        /// <summary>把场上所有粒子系统按名字聚合打一行日志（F8 也走这里）。</summary>
        public static void Dump(string tag)
        {
            try
            {
                var groups = new Dictionary<string, int>();
                int systems = 0, alive = 0, particles = 0;
                foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
                {
                    if (ps == null || !ps.gameObject.activeInHierarchy) continue;
                    systems++;
                    int c = ps.particleCount;
                    particles += c;
                    if (c <= 0) continue;
                    alive++;
                    var n = ps.gameObject.name;
                    groups.TryGetValue(n, out var k);
                    groups[n] = k + 1;
                }

                var top = groups.Count == 0
                    ? "无"
                    : string.Join("，", groups.OrderByDescending(kv => kv.Value).Take(10).Select(kv => kv.Key + "x" + kv.Value));

                ModLog.I($"[VFX核对:{tag}] 场上有粒子的系统 {alive}/{systems}，粒子共 {particles}｜{top}" +
                    (string.IsNullOrEmpty(_expect) ? "" : $"｜存档请求 {_requested} 还原成功 {_restored}（{_expect}）"));
            }
            catch (Exception e) { ModLog.W("[VFX核对] 失败: " + e.Message); }
        }

        static void Bump(Dictionary<string, int> d, string key)
        {
            d.TryGetValue(key, out var n);
            d[key] = n + 1;
        }

        static string Summary(Dictionary<string, int> d)
            => d.Count == 0 ? "无" : string.Join("，", d.OrderByDescending(kv => kv.Value).Take(8).Select(kv => kv.Key + "x" + kv.Value));

        // ---------- prefab 定位 ----------

        /// <summary>
        /// 按 1) 存档记下的 VFXConfig 位置 2) VFXConfig 里的同名 prefab 3) 场景池子 4) 场上同名活对象
        /// 的顺序找 prefab。关卡重载会把场景里的池子整体重建，所以"池子"只能当兜底。
        /// </summary>
        static GameObject ResolvePrefab(VFXInstance v)
        {
            var cfg = Cfg;

            if (cfg != null && !string.IsNullOrEmpty(v.ConfigField))
            {
                try
                {
                    var f = typeof(VFXConfig).GetField(v.ConfigField, BindingFlags.Public | BindingFlags.Instance);
                    if (f != null)
                    {
                        if (f.FieldType == typeof(GameObject))
                        {
                            var g = f.GetValue(cfg) as GameObject;
                            if (g != null) return g;
                        }
                        else if (f.FieldType == typeof(GameObject[]) && v.ConfigIndex >= 0)
                        {
                            var arr = f.GetValue(cfg) as GameObject[];
                            if (arr != null && v.ConfigIndex < arr.Length && arr[v.ConfigIndex] != null)
                                return arr[v.ConfigIndex];
                        }
                    }
                }
                catch (Exception e) { ModLog.W("[VFX] 按配置位置取 prefab 失败 " + v.ConfigField + ": " + e.Message); }
            }

            if (cfg != null)
            {
                foreach (var f in typeof(VFXConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (f.FieldType == typeof(GameObject))
                    {
                        var g = f.GetValue(cfg) as GameObject;
                        if (g != null && g.name == v.PrefabName) return g;
                    }
                    else if (f.FieldType == typeof(GameObject[]))
                    {
                        var arr = f.GetValue(cfg) as GameObject[];
                        if (arr == null) continue;
                        foreach (var g in arr) if (g != null && g.name == v.PrefabName) return g;
                    }
                }
            }

            var pool = GameObject.Find(v.PrefabName + "Pool");
            if (pool != null && pool.transform.childCount > 0) return pool.transform.GetChild(0).gameObject;

            var live = GameObject.Find(v.PrefabName);
            if (live != null && live.GetComponent<ParticleSystem>() != null) return live;

            // 5) 已加载资源里同名的特效 prefab。mod 造的特效（CFX4 Rays / Tower_starSpark 这类）
            //    不在 VFXConfig 里，场景里也已经没有实例了，只能去资源里按名字捞。
            var asset = FindPrefabAsset(v.PrefabName);
            if (asset != null) return asset;

            return null;
        }

        // ---------- 恢复粒子 ----------

        public static void RestoreParticles(List<VFXInstance> list)
        {
            _requested = list?.Count ?? 0;
            _restored = 0;
            _expect = null;

            if (list == null || list.Count == 0)
            {
                ModLog.I("[VFX] 存档里没有粒子，跳过");
                return;
            }

            var pool = Singleton<PoolManager>.Instance;
            if (pool == null)
            {
                ModLog.W($"[VFX] PoolManager 还没就绪，{list.Count} 个粒子全部跳过");
                return;
            }

            int ok = 0, simulatedEmpty = 0, reEmitted = 0, fused = 0;
            var done = new Dictionary<string, int>();
            var miss = new Dictionary<string, int>();

            // ★ 无条件做一次"名字可用性"体检：把资源扫描强制跑一遍，然后逐个存档名报
            //   「VFXConfig 里有没有 / 已加载资源里有没有」。这样任何一个关卡都能自证
            //   兜底那条路到底能不能走通，不用非等到某个 mod 特效真的解析失败才有日志。
            ProbeNames(list);

            foreach (var v in list)
            {
                var prefab = ResolvePrefab(v);
                if (prefab == null) { Bump(miss, v.PrefabName); continue; }

                GameObject go = null;
                try { go = pool.GetObject(prefab); }
                catch (Exception e) { ModLog.W("[VFX] 取实例异常 " + v.PrefabName + ": " + e.Message); continue; }
                if (go == null) { Bump(miss, v.PrefabName + "(池返回空)"); continue; }

                try
                {
                    go.transform.position = new Vector3(v.PosX, v.PosY, v.PosZ);
                    go.transform.rotation = new Quaternion(v.RotX, v.RotY, v.RotZ, v.RotW);
                    go.transform.localScale = new Vector3(v.ScaleX, v.ScaleY, v.ScaleZ);

                    var ps = go.GetComponent<ParticleSystem>();
                    if (ps != null)
                    {
                        // ★ 播放时机：先进入播放状态，再从 0 推到存档那一刻的年龄，然后**不要再 Play()**。
                        //   Unity 里 Simulate 之后调 Play() 会把系统拉回 0 重播一遍 ——
                        //   表现就是"读档瞬间所有特效同时重放一遍，之后才按存档的进程走"，时机全错。
                        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        ps.Play();
                        ps.Simulate(Mathf.Max(0f, v.Time), true, true, false);

                        // 只有"明确被暂停"才停住。isPlaying=false 但场上还有粒子，是"停止发射、残留粒子正在消散"，
                        // 这时如果 Pause() 会把这些粒子**冻在半空**——实测就是读档后雪/火花变成一片不会动、也永不消失的点。
                        if (v.IsPaused) ps.Pause();
                        else if (!v.IsPlaying) ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);

                        // 模拟出来是空的、而存档那一刻场上本来有粒子（常见于"一次性爆发"型特效）：
                        // 按存档的粒子数补发一批，密度对得上。位置无法逐颗搬运，这就是"近似"的那一半。
                        if (ps.particleCount == 0 && v.ParticleCount > 0)
                        {
                            // 一次性爆发型（攻击火花、爆炸）：模拟到那一刻是空的，因为它的粒子早就过期了。
                            // 正确做法不是"补几颗"，而是把这个爆发**整段重放一次** —— 位置对、形状对，
                            // 只是时间上从 0 开始（这一小段提前量肉眼看不出来，但至少画面上有东西）。
                            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                            ps.Play();
                            if (v.ParticleCount > 1)
                            {
                                try { ps.Emit(Mathf.Clamp(v.ParticleCount, 1, 128)); } catch { }
                            }
                            if (ps.particleCount > 0) reEmitted++;
                        }

                        if (ps.particleCount == 0 && !ps.main.loop) simulatedEmpty++;
                    }

                    // 恢复 AutoPushIntoPool 的剩余时间（0 会让它在下一帧就被回收）
                    if (v.HasAutoPush)
                    {
                        var ap = go.GetComponent<AutoPushIntoPool>();
                        if (ap != null)
                            _autoPushDuration?.SetValue(ap, Mathf.Max(v.RemainingLife, 0.05f));
                    }

                    // ★ 寿终兜底：没有 AutoPushIntoPool 的系统（实测 CFX4 Rays / CFX4 Circle 这类
                    //   mod 特效：存档里 HasAutoPush=false、RemainingLife=0），游戏自己没有回收它的脚本，
                    //   读档后就一直挂在场上 —— 表现就是"特效不消失"/一堆不动的方块。
                    //   按存档的剩余播放时间给一根保险丝；循环型没有"剩余时间"可言，封顶 3 秒。
                    if (go.GetComponent<AutoPushIntoPool>() == null)
                    {
                        float left = v.Duration > 0.01f ? Mathf.Max(0f, v.Duration - v.Time) : 1f;
                        _fuse[go] = Time.time + Mathf.Clamp(left + 0.5f, 0.3f, 3f);
                        fused++;
                    }

                    ok++;
                    Bump(done, v.PrefabName);
                }
                catch (Exception e) { ModLog.W("[VFX] 粒子还原异常 " + v.PrefabName + ": " + e.Message); }
            }

            if (fused > 0) ModLog.I("[VFX] 寿终兜底 " + fused + " 个（没有 AutoPushIntoPool，靠我们的保险丝收走）");
            _restored = ok;
            _expect = Summary(done);

            var msg = $"[VFX] 粒子还原 {ok}/{list.Count}｜{_expect}";
            if (miss.Count > 0)
            {
                msg += $"｜未解析 {Summary(miss)}（VFXConfig={(Cfg != null ? "有" : "空")} PoolManager=有）";
                var names = VFSCapture.ConfigNames();
                if (names.Count > 0)
                    msg += "｜配置里可用的：" + string.Join("，", names.Distinct().Take(20));
            }
            if (reEmitted > 0) msg += $"｜按存档粒子数补发 {reEmitted} 个系统";
            if (simulatedEmpty > 0) msg += $"｜模拟后仍为空 {simulatedEmpty}";
            ModLog.I(msg);

            ScheduleVerify();
        }

        /// <summary>把存档里每个特效名在三处（VFXConfig / 已加载资源 / 场上实例）的可用性打一行。</summary>
        static void ProbeNames(List<VFXInstance> list)
        {
            try
            {
                var probe = new List<string>();
                var seen = new HashSet<string>();
                foreach (var v in list)
                {
                    if (v == null || string.IsNullOrEmpty(v.PrefabName)) continue;
                    if (!seen.Add(v.PrefabName)) continue;
                    probe.Add(v.PrefabName);
                }
                FindPrefabAsset("");                                   // 强制建缓存并打印扫描到的数量
                var cfgNames = new HashSet<string>(VFSCapture.ConfigNames() ?? new List<string>());
                var parts = new List<string>();
                int cfgOk = 0, resOk = 0, none = 0;
                foreach (var n in probe)
                {
                    bool inCfg = cfgNames.Contains(n);
                    var res = FindPrefabAsset(n);
                    // 还有第三、四条老路：场上的同名实例，以及 "名字+Pool" 的池物体
                    bool live = res == null && (GameObject.Find(n) != null || GameObject.Find(n + "Pool") != null);
                    var where = res != null ? "资源" : (inCfg ? "配置" : (live ? "池/场上" : "都没有"));
                    if (res != null) resOk++;
                    else if (inCfg) cfgOk++;
                    else if (!live) none++;
                    parts.Add(n + "=" + where);
                }
                ModLog.I($"[VFX] 名字可用性 {probe.Count} 个（资源 {resOk}／仅配置路径 {cfgOk}／都没有 {none}）：" + string.Join("，", parts));
            }
            catch (Exception e) { ModLog.W("[VFX] 名字体检失败: " + e.Message); }
        }

        // ---------- 恢复连线 ----------

        public static void RestoreLines(List<LineVFXInstance> list)
        {
            if (list == null || list.Count == 0) return;

            var pool = Singleton<PoolManager>.Instance;
            if (pool == null) return;

            int ok = 0;
            var miss = new Dictionary<string, int>();

            foreach (var s in list)
            {
                if (s.Phrase >= 4) continue;      // 存档时已经淡完、正在回池的，不必再点一次
                var prefab = ResolveLinePrefab(s.PrefabName);
                if (prefab == null) { Bump(miss, s.PrefabName); continue; }

                var go = pool.GetObject(prefab);
                if (go == null) { Bump(miss, s.PrefabName + "(池返回空)"); continue; }

                var lv = go.GetComponent<LineVFX>();
                if (lv == null) { Bump(miss, s.PrefabName + "(无LineVFX)"); continue; }

                // 先用 Init 建立基础结构
                var start = new Vector3(s.StartX, s.StartY, s.StartZ);
                var end = new Vector3(s.EndX, s.EndY, s.EndZ);
                lv.Init(start, end,
                    s.StartDelay, s.DisplayDuration,
                    s.FadeInDuration, s.FadeOutDuration);

                // ★ 不再还原 phrase（原来照抄存档时的 phrase，就是"灰线一直不消失"的根因）：
                //   LineVFX 的状态机是 0 等 startDelay → 1 淡入(DOTween) → 2 显示 → 3 淡出(DOTween) → 4 回池。
                //   phrase=1/3 是在等 DOTween 的 OnComplete 回调推进；读档时把 phrase 硬写成 1/3，
                //   却没有任何补间在跑，回调永远不会来 ⇒ 那条线焊在屏幕上（CRISPER 报的灰色光束）。
                //   现在让它从头完整跑一遍：立刻开始、显示时间夹短，保证几百毫秒内自己回池。
                _linePhrase?.SetValue(lv, 0);
                _lineStartDelay?.SetValue(lv, -0.01f);
                _lineDisplay?.SetValue(lv, Mathf.Clamp(s.DisplayDuration, 0.05f, 0.5f));
                _lineFadeIn?.SetValue(lv, Mathf.Clamp(s.FadeInDuration, 0.01f, 0.08f));
                _lineFadeOut?.SetValue(lv, Mathf.Clamp(s.FadeOutDuration, 0.02f, 0.15f));

                // 恢复颜色
                var lr = go.GetComponent<LineRenderer>();
                if (lr != null)
                {
                    lr.startColor = new Color(s.R1, s.G1, s.B1, s.A1);
                    lr.endColor = new Color(s.R2, s.G2, s.B2, s.A2);
                }
                ok++;
            }

            ModLog.I($"[VFX] 连线还原 {ok}/{list.Count}" + (miss.Count > 0 ? "｜未解析 " + Summary(miss) : ""));
        }

        /// <summary>按 prefab 名在 VFXConfig / 已加载资源里找一个特效 prefab（一次性特效还原用）。</summary>
        public static GameObject FindVfxPrefab(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                var cfg = Cfg;
                if (cfg != null)
                {
                    foreach (var f in typeof(VFXConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    {
                        var go = f.GetValue(cfg) as GameObject;
                        if (go != null && (go.name == name || go.name == name + "(Clone)")) return go;
                        var arr = f.GetValue(cfg) as System.Collections.IEnumerable;
                        if (arr == null || f.GetValue(cfg) is string) continue;
                        foreach (var e in arr)
                        {
                            var g2 = e as GameObject;
                            if (g2 != null && (g2.name == name || g2.name == name + "(Clone)")) return g2;
                        }
                    }
                }
            }
            catch { }
            return FindPrefabAsset(name);
        }

        static GameObject ResolveLinePrefab(string name)
        {
            var cfg = Cfg;
            if (cfg != null && !string.IsNullOrEmpty(name))
            {
                // lineVFX / lineVFX2 / lineVFX3 / lineVFX4 / lineVFXEnemy 都是 GameObject 字段
                var f = typeof(VFXConfig).GetField(name, BindingFlags.Public | BindingFlags.Instance);
                if (f != null && f.FieldType == typeof(GameObject))
                {
                    var g = f.GetValue(cfg) as GameObject;
                    if (g != null) return g;
                }
                foreach (var ff in typeof(VFXConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (ff.FieldType != typeof(GameObject)) continue;
                    var g = ff.GetValue(cfg) as GameObject;
                    if (g != null && g.name == name) return g;
                }
            }
            return cfg?.lineVFX;
        }

        // ---------- 恢复屏幕特效 ----------

        public static void RestoreScreen(ScreenVFXState s)
        {
            if (s == null) return;
            try
            {
                var fade = Singleton<ScreenVFXManager>.Instance?.fadeVFX;
                if (fade == null) return;

                // 关闭所有 DOTween（防止它继续动画覆盖我们的设置）
                var fadeGroup = fade.fadeUI?.GetComponent<CanvasGroup>();
                if (fadeGroup != null)
                {
                    fadeGroup.DOKill();
                    fadeGroup.alpha = s.FadeAlpha;
                    fade.fadeUI.color = new Color(s.FadeR, s.FadeG, s.FadeB, s.FadeA);
                }

                var flashGroup = fade.flashUI?.GetComponent<CanvasGroup>();
                if (flashGroup != null)
                {
                    flashGroup.DOKill();
                    flashGroup.alpha = s.FlashAlpha;
                    fade.flashUI.color = new Color(s.FlashR, s.FlashG, s.FlashB, s.FlashA);
                }

                var fairyGroup = fade.fairyUI?.GetComponent<CanvasGroup>();
                if (fairyGroup != null)
                {
                    fairyGroup.DOKill();
                    fairyGroup.alpha = s.FairyAlpha;
                }
            }
            catch { }
        }
    }
}
