using HarmonyLib;
using LevelSaveMod.Core;
using UnityEngine;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// ★ 精确守卫（替代早先的"无脑吞异常"）。
    ///
    /// 游戏原逻辑的缺陷：TowerInfoPanelController.OnEndSelectTowerEvent() 会无条件刷新卖出/降级按钮文本，
    /// 而这两个按钮的 currentTower 只在 UpdatePanel() 里被赋值。当前没有选中塔（面板从未打开、或读档后
    /// 面板刚被重建）时 currentTower == null，SellButton.UpdateValue() 第 79 行直接 currentTower.TotalMoneyCost
    /// 抛空引用。
    ///
    /// 它为什么是致命的：EndSelectTowerEvent 是多播事件，ContinueGame() 触发它；链上 UIManager 排在
    /// LevelManager 之前，UIManager.OnEndSelectTowerEvent() 里第 148..151 行按顺序调用四个子面板，
    /// TowerInfoPanelController 抛异常 ⇒ UIManager 后半段（含自己的收尾）与 LevelManager 的
    /// levelStateManager.OnEndSelectTowerEvent() 全部不执行 ⇒ 预部署面板不消失、状态停在"准备"、
    /// Time.timeScale 停在 0。这正是用户报的「预部署状态未去」。
    ///
    /// 修法：没有选中塔时这几处刷新本来就无事可做 —— 直接跳过，事件链照常走完。
    /// </summary>
    [HarmonyPatch(typeof(TowerInfoPanelController), "OnEndSelectTowerEvent")]
    internal static class Guard_TowerInfoPanelEndSelect
    {
        private static readonly AccessTools.FieldRef<TowerInfoPanelController, Tower> _cur =
            AccessTools.FieldRefAccess<TowerInfoPanelController, Tower>("currentTower");

        static bool Prefix(TowerInfoPanelController __instance)
        {
            if (__instance == null) return true;
            if (_cur(__instance) == null)
            {
                ExceptionCounter.Note("TowerInfoPanelController.OnEndSelectTowerEvent 跳过（currentTower=null）");
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(SellButton), "UpdateValue")]
    internal static class Guard_SellButtonUpdateValue
    {
        private static readonly AccessTools.FieldRef<SellButton, Tower> _cur =
            AccessTools.FieldRefAccess<SellButton, Tower>("currentTower");

        static bool Prefix(SellButton __instance)
        {
            if (__instance == null) return true;
            if (_cur(__instance) == null) return false;
            return true;
        }
    }

    [HarmonyPatch(typeof(DegradeButton), "UpdateValue")]
    internal static class Guard_DegradeButtonUpdateValue
    {
        private static readonly AccessTools.FieldRef<DegradeButton, Tower> _cur =
            AccessTools.FieldRefAccess<DegradeButton, Tower>("currentTower");

        static bool Prefix(DegradeButton __instance)
        {
            if (__instance == null) return true;
            if (_cur(__instance) == null) return false;
            return true;
        }
    }
}
