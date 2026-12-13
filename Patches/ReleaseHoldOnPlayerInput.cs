using HarmonyLib;
using LevelSaveMod.Core;
using UnityEngine;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 玩家点倍速按钮 = 他要自己控制时间，立刻停止"停表看护"，绝不再把它按回 0。
    /// 注意：游戏自己也会调 OnClickButton（ResetData / OnDisableUIEvent / OnStartSelectTowerEvent /
    /// AlignTimeScaleButton 都会），那些是程序调用、不是玩家操作，绝不能因此放开看护 ——
    /// 所以这里只在"真的有鼠标按下 / 按了 Tab 快捷键"时才释放。
    /// </summary>
    [HarmonyPatch(typeof(TimeScaleController), "OnClickButton")]
    public static class ReleaseHold_OnTimeScaleClick
    {
        static void Prefix()
        {
            if (Input.GetMouseButton(0) || Input.GetMouseButtonDown(0) || Input.GetKeyDown(KeyCode.Tab))
                SlotLoader.ReleaseHold("玩家点了倍速");
        }
    }

    /// <summary>玩家点「开始游戏」= 他要开打；同样只认真实输入。</summary>
    [HarmonyPatch(typeof(PreparePanelController), "ClickStartButton")]
    public static class ReleaseHold_OnStartBattle
    {
        static void Prefix()
        {
            if (Input.GetMouseButton(0) || Input.GetMouseButtonDown(0))
                SlotLoader.ReleaseHold("玩家点了开始游戏");
        }
    }

    /// <summary>测试用：直接放开看护（让自动化脚本能验证"放开之后不再被按回去"）。</summary>
    public static class HoldReleaseApi
    {
        public static void ReleaseForTest() { SlotLoader.ReleaseHold("测试放行"); }
    }
}
