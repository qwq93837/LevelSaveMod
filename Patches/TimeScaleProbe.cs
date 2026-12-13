using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 记录"时间倍速按钮被谁按了"。读档后玩家看到的倍速档和实际 timeScale 对不上时，
    /// 靠这条日志定位是哪个游戏事件把按钮状态改回去了。
    /// </summary>
    [HarmonyPatch(typeof(TimeScaleController), "OnClickButton")]
    internal static class Probe_TimeScaleClick
    {
        static void Postfix(TimeScaleController __instance, int index)
        {
            try
            {
                if (__instance == null || __instance.scales == null) return;
                float scale = (index >= 0 && index < __instance.scales.Length) ? __instance.scales[index] : float.NaN;
                string who = "-";
                try
                {
                    var lines = Environment.StackTrace.Split('\n');
                    who = string.Join(" <- ", lines
                        .Skip(3)
                        .Where(l => l.Contains("at ") && !l.Contains("Probe_TimeScaleClick") && !l.Contains("HarmonyLib"))
                        .Take(3)
                        .Select(l => l.Trim().Replace("at ", "")));
                }
                catch { }
                ModLog.I($"[TSC] OnClickButton({index}) 倍速={scale:0.##} 结果timeScale={Time.timeScale:0.##} 当前档={__instance.GetCurrentIndex()} 调用方={who}");
            }
            catch (Exception e) { ModLog.W("[TSC] 记录失败: " + e.Message); }
        }
    }
}
