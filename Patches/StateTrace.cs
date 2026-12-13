using System.Diagnostics;
using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 共享状态的"谁改的"记录器：SetTimeScale / CurrentLevelState 每次真的变化，
    /// 都打印 旧→新 + 调用栈（含游戏帧），这样报错里出现一个方法名就能顺着栈看到整条事件链。
    /// 只有这两个 setter（极少调用）挂它，开销可以忽略。
    /// </summary>
    internal static class StateTrace
    {
        internal static bool Enabled = true;

        internal static string Stack(int frames)
        {
            var st = new StackTrace(2, false);
            var sb = new System.Text.StringBuilder();
            int used = 0;
            for (int i = 0; i < st.FrameCount && used < frames; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                if (m == null || m.DeclaringType == null) continue;
                string ns = m.DeclaringType.Namespace ?? "";
                if (m.Name == "Stack" || m.Name == "Log") continue;
                sb.Append(used == 0 ? "" : " ← ").Append(m.DeclaringType.Name).Append('.').Append(m.Name);
                if (ns.StartsWith("LevelSaveMod")) sb.Append("[mod]");
                used++;
            }
            return sb.ToString();
        }

        internal static void Log(string what, string oldV, string newV)
        {
            if (!Enabled) return;
            if (oldV == newV) return;
            ModLog.I("[状态变更] " + what + "：" + oldV + " → " + newV + " ← 栈: " + Stack(8));
        }
    }

    [HarmonyPatch(typeof(LevelStateManager), "SetTimeScale")]
    public static class Trace_TimeScale
    {
        static void Prefix(out float __state) { __state = UnityEngine.Time.timeScale; }
        static void Postfix(float timeScale, float __state)
        {
            StateTrace.Log("Time.timeScale", __state.ToString("0.##"), timeScale.ToString("0.##"));
        }
    }

    [HarmonyPatch(typeof(LevelStateManager), "CurrentLevelState", MethodType.Setter)]
    public static class Trace_LevelState
    {
        static bool _in;
        static void Prefix(LevelStateManager __instance, out LevelState __state) { __state = __instance.CurrentLevelState; }
        static void Postfix(LevelState value, LevelState __state)
        {
            if (_in) return;
            _in = true;
            try { StateTrace.Log("CurrentLevelState", __state.ToString(), value.ToString()); }
            finally { _in = false; }
        }
    }
}
