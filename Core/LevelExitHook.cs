using System;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 关卡卸载（回菜单 / 退关 / 换关）的统一出口。
    ///
    /// 为什么需要：`SlotLoader.InLevel` 只是"当前活动场景名 == 战斗场景"，卸载过程中场景还叫
    /// BattleScene，所以靠它判断"已经离开关卡"会晚一拍 —— 实测回菜单之后
    /// `[音乐守]` 还在把战斗曲顶回菜单音乐上，刷怪时钟/定步长也没有及时撒手。
    /// 游戏自己在卸载时会 `LevelEventHander.CallLevelUnloadEvent()`（LevelEventHander.cs:108），
    /// 这里直接挂这个事件：一触发就把三处接管全部关掉。
    /// </summary>
    internal static class LevelExitHook
    {
        static bool _bound;

        /// <summary>正在退关（UnloadLevel 之后、下一关就绪之前）。存档端靠它拒绝写入。</summary>
        internal static bool Leaving;

        internal static void ClearLeaving(string why)
        {
            if (!Leaving) return;
            Leaving = false;
            ModLog.I("[离关] 退出途中状态解除（" + why + "）");
        }

        internal static void Bind()
        {
            if (_bound) return;
            _bound = true;
            try { LevelEventHander.LevelUnloadEvent += OnLevelUnloaded; }
            catch (Exception e) { ModLog.W("[离关] 订阅卸载事件失败: " + e.Message); }
            ModLog.I("[离关] 已挂关卡卸载事件（回菜单/退关/换关都会走这里）");
        }

        /// <summary>兜底：`GameManager.UnloadLevel(...)` 是退关卡的实际入口，事件万一没发也能在这里放掉。</summary>
        [HarmonyLib.HarmonyPatch(typeof(GameManager), "UnloadLevel")]
        internal static class Release_OnUnloadLevel
        {
            static void Prefix()
            {
                // 新本体（2026-11-29）的 UnloadLevel 整段被 if (isManagerInited) 门住，而 Prefix 跑在闸门之前 ——
                // 所以这行日志是"闸门到底有没有放行"的唯一现场证据：进了这里却没出现后续卸载日志，就是被吞了。
                try
                {
                    string st = "?";
                    try { st = Singleton<LevelStateManager>.Instance.CurrentLevelState.ToString(); } catch { }
                    ModLog.I("[离关] 捕到 UnloadLevel，放掉接管（isManagerInited=" + (SlotLoader.ManagerInited() ? "true" : "false")
                        + " 关卡状态=" + st + " timeScale=" + UnityEngine.Time.timeScale.ToString("0.##") + "）");
                }
                catch { }
                OnLevelUnloaded();
            }
        }

        static void OnLevelUnloaded()
        {
            Leaving = true;
            try { SnapshotRestore.OnLevelUnloaded(); } catch { }
            try { LevelSaveMod.Patches.DeterministicSpawnClock.Disarm("关卡卸载事件"); } catch { }
            try { DeterministicReplay.OnLevelExited(); } catch { }
        }
    }
}
