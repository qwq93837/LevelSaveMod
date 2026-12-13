using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 读别的关卡的存档时，必须先退掉当前关卡；游戏原生的退关路径会 CallLevelOverEvent(false, true)，
    /// 等于把"玩家自己放弃这一关"记成一次失败（星级/成就都会受影响）。
    /// 这里在 SlotLoader 的退关窗口内跳过该事件，窗口结束立刻恢复。
    /// </summary>
    [HarmonyPatch(typeof(LevelEventHander), "CallLevelOverEvent")]
    public static class Guard_LevelOverWhileLoading
    {
        static bool Prefix()
        {
            // ★ 关卡一结束就必须放开剧情卡片压制：胜利流程里 LevelEventManager.AfterLevelInfo()
            //   要弹"通关"信息面板，被我们拦住的话 UnloadLevelIE 会一直等下去 ——
            //   表现就是"过关后不切出去"，只剩放大的镜头（真机复现过，cris 报的就是这条）。
            LevelSaveMod.Core.SnapshotRestore.ReleaseInfoSuppression("关卡结束");
            return !SlotLoader.SuppressLevelOver;
        }
    }
}