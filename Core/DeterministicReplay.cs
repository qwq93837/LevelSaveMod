using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 接管 <c>Time.deltaTime</c>，让"按帧推进"的逻辑也变成定步长。
    ///
    /// 为什么：读档只能把"刷怪时刻"（Patches/DeterministicSpawnClock.cs）和"移动"
    /// （Rigidbody2D + 固定 fixedDeltaTime）钉住；游戏里还有一批纯 Update 计时：
    ///   · <c>LevelTimeManager.TimeUpdate()</c> — CurrentSecond += Time.deltaTime（LevelTimeManager.cs:141）
    ///   · <c>Tower.OnCoolDownState()</c> — attackCooldown -= Time.deltaTime（Tower.cs:432）
    ///   · <c>Bullet.OnFlying()</c> — exsitTime -= Time.deltaTime（Bullet.cs:147）
    /// 帧长一变这些相位就变。要长期逐位一致，只能把 deltaTime 本身固定住。
    ///
    /// 做法：<c>Time.captureDeltaTime = 1/fixedDeltaTime</c>（Unity 2020+ 的属性，优先用它；
    /// 没有就退回 <c>captureFramerate</c>）。之后每帧 deltaTime 恒为 0.02s，
    /// Update 与 FixedUpdate 1:1，所有按帧的计时都确定。
    ///
    /// 代价（必须说清楚）：帧率与真实时间解耦 —— 渲染 60fps 时游戏会以 60×0.02=1.2 倍速推进；
    /// 机器卡到 30fps 就变成 0.6 倍速。所以给三档，默认"读档后自动开"。
    /// </summary>
    public static class DeterministicReplay
    {
        /// <summary>0 = 关；1 = 读档后自动开（默认）；2 = 一直开。</summary>
        public static int Mode = 1;

        static bool _enabled;
        static int _state;      // 0 未动 / 1 已接管 / -1 已还原

        public static bool Enabled => _enabled;

        /// <summary>读档还原完成时调用：模式 1 在这里开始接管。</summary>
        /// <summary>自定义地图上是否也强制接管（默认否：模组地图里大量脚本按真实帧长写，接管会放大速度差）。</summary>
        public static bool ForceOnModLevels;

        static bool IsModLevel()
        {
            try { return MapModProbe.IsLiveLevelFromMapMod(); } catch { return false; }
        }

        public static void OnLoadDone()
        {
            if (Mode >= 1)
            {
                if (IsModLevel() && !ForceOnModLevels)
                    ModLog.I("[定步长] 自定义地图（MapMod）⇒ 不接管 deltaTime（兼容优先；Advanced/DeterministicOnModMaps 可强制）");
                else _enabled = true;
            }
            // ★ 把"游戏秒"也量化到物理步长网格：读档到接管之间那几十帧是按真实帧长跑的，
            //   不量化的话两次读档的起点会差 0.1~0.5 秒，之后的采样就永远对不齐
            //   （实测定位差 = 采样时差 × 速度，正是这个起点差造成的）。
            //   只在接管开启时才做 —— 关掉时它属于"无谓地动游戏时间"。
            if (!_enabled) return;
            try
            {
                var tm = Singleton<LevelTimeManager>.Instance;
                if (tm != null)
                {
                    float dt = Time.fixedDeltaTime > 0.001f ? Time.fixedDeltaTime : 0.02f;
                    float before = tm.CurrentSecond;
                    float q = Mathf.Round(before / dt) * dt;
                    tm.CurrentSecond = q;
                    ModLog.I("[定步长] 时间秒量化：" + before.ToString("0.000") + " → " + q.ToString("0.000")
                        + "（步长 " + dt.ToString("0.000") + "s，偏差 " + (q - before).ToString("0.000") + "）");
                }
            }
            catch (System.Exception e) { ModLog.W("[定步长] 时间秒量化失败: " + e.Message); }
        }

        /// <summary>关卡卸载时立刻放掉（别等到场景名变化那一拍）。</summary>
        public static void OnLevelExited()
        {
            if (!_enabled) return;
            _enabled = false;
            if (_state == 1) Restore();
        }

        public static void Tick()
        {
            try
            {
                if (Mode == 2) _enabled = true;
                bool want = _enabled && SlotLoader.InLevel;
                if (want && _state != 1) Apply();
                else if (!want && _state == 1) Restore();
            }
            catch { }
        }

        static void Apply()
        {
            float dt = Time.fixedDeltaTime > 0.001f ? Time.fixedDeltaTime : 0.02f;
            bool ok = false;
            try
            {
                var p = typeof(Time).GetProperty("captureDeltaTime", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (p != null && p.CanWrite) { p.SetValue(null, dt); ok = true; }
            }
            catch { }
            if (!ok)
            {
                try { Time.captureFramerate = Mathf.Clamp(Mathf.RoundToInt(1f / dt), 10, 240); ok = true; } catch { }
            }
            _state = 1;
            ModLog.I("[定步长] 接管 deltaTime：" + (ok ? "captureDeltaTime=" + dt.ToString("0.000") : "设置失败")
                + "（模式=" + Mode + " 当前 deltaTime=" + Time.deltaTime.ToString("0.0000") + "）");
        }

        static void Restore()
        {
            try
            {
                var p = typeof(Time).GetProperty("captureDeltaTime", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (p != null && p.CanWrite) p.SetValue(null, 0f);
            }
            catch { }
            try { Time.captureFramerate = 0; } catch { }
            _state = -1;
            ModLog.I("[定步长] 还原 deltaTime（离开关卡）");
        }

        public static string State()
        {
            return "模式=" + Mode + " 启用=" + (_enabled ? "是" : "否") + " captureDeltaTime=" + Time.captureDeltaTime.ToString("0.000")
                + " captureFramerate=" + Time.captureFramerate + " deltaTime=" + Time.deltaTime.ToString("0.0000")
                + " fixed=" + Time.fixedDeltaTime.ToString("0.0000");
        }
    }
}
