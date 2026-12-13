using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 倍速是玩家当下的选择，不是关卡状态：任何"把时间跑起来"的地方都不许把它按回 1。
    /// 游戏自己在 TimeScaleController 里记着当前档位（scales + GetCurrentIndex）。
    /// </summary>
    public static class SpeedKeeper
    {
        /// <summary>玩家当前选的倍速；读不到返回 -1。</summary>
        public static float Chosen()
        {
            try
            {
                var c = Object.FindObjectOfType<TimeScaleController>();
                if (c == null || c.scales == null || c.scales.Length == 0) return -1f;
                int i = c.GetCurrentIndex();
                if (i < 0 || i >= c.scales.Length) return -1f;
                return c.scales[i];
            }
            catch { return -1f; }
        }

        /// <summary>没有玩家档位时用 fallback。</summary>
        public static float ChosenOr(float fallback)
        {
            float v = Chosen();
            return v > 0f ? v : fallback;
        }

        /// <summary>把关卡时间跑起来，但不改玩家的倍速。</summary>
        public static void Resume(LevelStateManager lsm, float fallback) => Apply(ChosenOr(fallback), lsm);

        /// <summary>把倍速设成 want：优先走游戏自己的按钮（连 UI 一起对），再兜底设时间缩放。</summary>
        public static void Apply(float want, LevelStateManager lsm = null)
        {
            if (want <= 0f) return;
            try
            {
                var all = Object.FindObjectsOfType<TimeScaleController>();
                if (all != null)
                    foreach (var tsc in all)
                    {
                        if (tsc == null || tsc.scales == null) continue;
                        for (int i = 0; i < tsc.scales.Length; i++)
                        {
                            if (!Mathf.Approximately(tsc.scales[i], want)) continue;
                            try { tsc.OnClickButton(i); } catch { }
                            break;
                        }
                    }
            }
            catch { }
            if (lsm == null) lsm = Singleton<LevelStateManager>.Instance;
            // 必须走游戏的唯一出口（LevelStateManager.SetTimeScale），别直接写 Time.timeScale：
            // 直接写会绕开按钮对齐与我们的停表看护，是"同一份状态两个写入点"的来源之一。
            if (lsm != null) { try { lsm.SetTimeScale(want); } catch { } }
            else Time.timeScale = want;
        }
    }
}
