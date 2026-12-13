using System.Diagnostics;
using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 游戏改倍速只有一个漏斗：LevelStateManager.SetTimeScale(float) → Time.timeScale = v。
    /// TimeScaleController 的每个按钮（含 ResetData / OnLevelLoadedEvent / OnStartSelectTowerEvent /
    /// OnEndSelectTowerEvent / OnDisableUIEvent）最终都调它。
    /// 所以"暂停启动/预备启动"只需要在这里按住：读档后 4 秒内的任何一次设置都压回 0，
    /// 并打印到底是谁要改 —— 不用靠轮询猜，也不用反复跟玩家抢。
    /// </summary>
    [HarmonyPatch(typeof(LevelStateManager), "SetTimeScale")]
    public static class Hold_TimeScaleFunnel
    {
        static void Postfix(float timeScale)
        {
            if (!SlotLoader.HoldPauseActive) return;
            if (timeScale <= 0.01f) return;
            UnityEngine.Time.timeScale = 0f;
            if (SlotLoader._holdPauseLogs++ < 8)
                ModLog.I("[读档] 停表看护：拦住 " + Caller() + " 想把倍速设成 x" + timeScale.ToString("0.##") + " ⇒ 仍是 0");
        }

        internal static string Caller()
        {
            var st = new StackTrace(2, false);
            for (int i = 0; i < st.FrameCount; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                if (m == null) continue;
                var t = m.DeclaringType;
                if (t == null) continue;
                if (t.Namespace != null && t.Namespace.StartsWith("LevelSaveMod")) continue;   // 跳过自己的帧
                return t.Name + "." + m.Name;
            }
            return "?";
        }
    }

    /// <summary>
    /// 关卡状态同理：LevelStateManager.CurrentLevelState 是唯一出口（OnStartSelectTowerEvent 设 Preparation、
    /// OnEndSelectTowerEvent 设 Fight）。勾了"预备启动"就把 Fight 按回 Preparation，并打印是谁推的。
    /// </summary>
    [HarmonyPatch(typeof(LevelStateManager), "CurrentLevelState", MethodType.Setter)]
    public static class Hold_LevelStateFunnel
    {
        static void Postfix(LevelState value)
        {
            if (SlotLoader.HoldSelfWrite) return;
            if (!SlotLoader.HoldPrepareActive) return;
            if (value == LevelState.Preparation) return;
            SlotLoader.HoldSelfWrite = true;
            try
            {
                Singleton<LevelStateManager>.Instance.CurrentLevelState = LevelState.Preparation;
                try { PrepareBarProbe.MoveIn(); } catch { }
                if (SlotLoader._holdPauseLogs++ < 8)
                    ModLog.I("[读档] 预备启动看护：拦住 " + Hold_TimeScaleFunnel.Caller() + " 想把关卡状态设成 " + value + " ⇒ 仍是 Preparation");
            }
            finally { SlotLoader.HoldSelfWrite = false; }
        }
    }
}