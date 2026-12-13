using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// **把"刷怪"钉在游戏时间上，而不是钉在真实帧时长上。**
    ///
    /// 游戏的刷怪是 <c>LevelSpawnManager.SpawnEnemyUpdate()</c> 里
    /// <c>waveCooldown -= Time.deltaTime;</c>（LevelSpawnManager.cs:232），
    /// 到点再 <c>waveCooldown = GetWaveCD(…)</c>。
    /// <c>Time.deltaTime</c> 是真实帧时长 ⇒ **同一张档读两次，波次落在第几帧不一样**，
    /// 于是"同一存档两种走向"里刷怪这一半永远对不上。
    ///
    /// 这里把它换成"绝对游戏时刻表"：
    ///   每帧进入前先把 waveCooldown 写成 <c>下一波绝对秒 - CurrentSecond</c>，
    ///   于是"到点"只取决于 <c>CurrentSecond</c>（游戏秒，可由存档还原），与帧时长无关；
    ///   游戏自己刷完一波后会重设 waveCooldown，postfix 再把新的绝对时刻记下来。
    ///
    /// 读档时由 <see cref="Arm"/> 用"存档秒 + 存档里的冷却"算出下一波绝对秒，
    /// 并把两个数都量化到 <c>Time.fixedDeltaTime</c> 网格上（默认 0.02s），
    /// 这样两次读档的起点逐位相同。
    /// </summary>
    [HarmonyPatch(typeof(LevelSpawnManager), "SpawnEnemyUpdate")]
    internal static class DeterministicSpawnClock
    {
        static double _nextWaveAt = -1;      // 绝对游戏秒；-1 = 未接管
        static int _fired;
        static double _quantStep = 0.02;
        /// <summary>存档时冷却≈0（正好卡在"该刷了"那一拍）时，第一帧别抢——让游戏自己刷这一次，
        /// 否则会连着刷两波（cris 报的"读档刷兵双倍"就是这个）。</summary>
        static bool _skipFirstFrame;

        internal static bool Armed => _nextWaveAt >= 0;

        /// <summary>离开关卡就撒手：否则下一关还用上一关的"绝对时刻"去压 waveCooldown，直接把刷怪搞乱。</summary>
        internal static void Tick()
        {
            try { if (Armed && !Core.SlotLoader.InLevel) Disarm("离开关卡"); }
            catch { }
        }

        /// <summary>自定义地图（MapMod）里不接管：那张地图自己就 patch 了 SpawnEnemyUpdate
        /// （如 SilverWhiteJourneyMapPack 的 SpawnPointStopRules），我们再压 waveCooldown 会和它打架。</summary>
        static bool IsModLevel()
        {
            try { return Core.MapModProbe.IsLiveLevelFromMapMod(); } catch { return false; }
        }

        /// <summary>读档收尾调用：按"存档秒 + 存档冷却"算出下一波绝对时刻（量化到物理步长网格）。</summary>
        /// <summary>总开关（Advanced/DeterministicSpawnClock，默认关）。默认关的理由：接管会改变
        /// "第一波什么时候刷"，cris 报过"读档刷兵更多"；在没彻底证明它与原版刷怪逐波一致前，不能默认开。</summary>
        internal static bool Enabled;

        internal static void Arm(float savedSecond, float savedCooldown)
        {
            if (!Enabled)
            {
                ModLog.I("[刷怪时钟] 开关关着（Advanced/DeterministicSpawnClock）⇒ 不接管，按原版 waveCooldown 走");
                return;
            }
            if (IsModLevel() && !Core.DeterministicReplay.ForceOnModLevels)
            {
                ModLog.I("[刷怪时钟] 自定义地图（MapMod）⇒ 不接管刷怪（兼容优先；Advanced/DeterministicOnModMaps 可强制）");
                return;
            }
            _quantStep = UnityEngine.Time.fixedDeltaTime > 0f ? UnityEngine.Time.fixedDeltaTime : 0.02f;
            double qs = Quant(savedSecond);
            double qc = Quant(savedCooldown);
            _nextWaveAt = qs + qc;
            _skipFirstFrame = qc <= 0.05;      // 冷却为 0：这一波是游戏自己的，别重复触发
            _fired = 0;
            ModLog.I("[刷怪时钟] 接管：存档秒=" + savedSecond.ToString("0.000") + " 冷却=" + savedCooldown.ToString("0.000")
                + " ⇒ 下一波绝对秒=" + _nextWaveAt.ToString("0.000")
                + "（量化步长=" + _quantStep.ToString("0.000") + "s，量化偏差秒=" + (qs - savedSecond).ToString("0.000")
                + " 冷却=" + (qc - savedCooldown).ToString("0.000") + "）"
                + (_skipFirstFrame ? "｜冷却为 0：首帧交给游戏自己刷，避免连刷两波" : ""));
        }

        internal static void Disarm(string why)
        {
            if (!Armed) return;
            _nextWaveAt = -1;
            ModLog.I("[刷怪时钟] 停止接管（" + why + "），共刷 " + _fired + " 波");
        }

        static double Quant(double v)
        {
            if (_quantStep <= 0.0) return v;
            return System.Math.Round(v / _quantStep) * _quantStep;
        }

        static void Prefix(LevelSpawnManager __instance)
        {
            if (!Armed) return;
            if (_skipFirstFrame) { _skipFirstFrame = false; return; }   // 这一帧不插手（见 Arm 里的说明）
            try
            {
                // 游戏自己已经把当前秒推到哪了：用"绝对目标 - 当前秒"覆盖它的倒计时，
                // 于是"到点"只由游戏秒决定，不受帧长影响。
                float now = Singleton<LevelTimeManager>.Instance != null
                    ? Singleton<LevelTimeManager>.Instance.CurrentSecond : 0f;
                LevelSaveMod.Core.ReflectionCache.Spawn_WaveCooldown(__instance) = (float)(_nextWaveAt - now);
            }
            catch { }
        }

        static void Postfix(LevelSpawnManager __instance)
        {
            if (!Armed) return;
            try
            {
                float cd = LevelSaveMod.Core.ReflectionCache.Spawn_WaveCooldown(__instance);
                float now = Singleton<LevelTimeManager>.Instance != null
                    ? Singleton<LevelTimeManager>.Instance.CurrentSecond : 0f;
                // 游戏刚刷完一波会把冷却重设成 GetWaveCD(...)（正数）—— 这时把新的绝对时刻记下来。
                if (cd > 0f && now >= _nextWaveAt - 1e-4)
                {
                    // 用"绝对节奏"累加，而不是"当前秒 + 冷却"：后者每波会多漂一个物理步
                    // （实测 18.000 → 33.020 → 48.040），累加则恒为 18 → 33 → 48。
                    // 只有落后超过 0.5 秒（长卡顿/暂停）时才重新锚定，避免一口气补算好几波。
                    double anchored = _nextWaveAt + Quant(cd);
                    _nextWaveAt = (now - anchored > 0.5) ? (Quant(now) + Quant(cd)) : anchored;
                    _fired++;
                    ModLog.I("[刷怪时钟] 第 " + _fired + " 波 @游戏秒=" + now.ToString("0.000")
                        + " 新冷却=" + cd.ToString("0.000") + " ⇒ 下一波绝对秒=" + _nextWaveAt.ToString("0.000"));
                }
            }
            catch { }
        }
    }
}
