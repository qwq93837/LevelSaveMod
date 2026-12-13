using BepInEx.Logging;
using HarmonyLib;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 记下"游戏自己的关卡载入协程走完了"（LoadLevelIE 的最后一步就是 CallEnableUIEvent）。
    /// 读档走原版 LoadLevel 之后，靠这个回调判断什么时候可以开始还原，不再自己拼一遍载入流程。
    /// </summary>
    [HarmonyPatch(typeof(LevelEventHander), "CallEnableUIEvent")]
    internal static class LevelReadyProbe
    {
        [HarmonyPostfix]
        static void Postfix()
        {
            LevelSaveMod.Core.SlotLoader.NotifyLevelReady();
        }
    }
}
