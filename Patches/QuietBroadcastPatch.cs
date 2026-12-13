using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 读档流程中静默字幕：关卡名、章节名、任务描述、天气播报（"阴天 / 资源枯竭"这类）
    /// 全都走 DamageNumberManager 的这两个方法。静默窗口内直接不生成，逻辑照旧
    /// （buff 已经由 RestoreBuffs 按存档写回去了，不需要靠播报来"生效"）。
    /// </summary>
    [HarmonyPatch(typeof(DamageNumberManager), "CreateTitleText")]
    internal static class Suppress_TitleText
    {
        static bool Prefix() => !SlotLoader.SuppressBroadcast;
    }

    [HarmonyPatch(typeof(DamageNumberManager), "CreateDescribeText")]
    internal static class Suppress_DescribeText
    {
        static bool Prefix() => !SlotLoader.SuppressBroadcast;
    }
}
