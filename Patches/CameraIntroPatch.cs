using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 读档时跳过 CameraController 的"入场"处理。
    ///
    /// 原版 CameraController.OnLevelStartEvent（CameraController.cs:154）会做三件事：
    ///     SetCameraState(CameraState.Locked);
    ///     SetMoveBound();
    ///     Camera.main.transform.position = GetMainSunnyTowerPosition() + (0,0,-10);
    ///     Camera.main.DOOrthoSize(targetSize, scaleDuration)...   ← 入场缩放动画
    /// 也就是说它会把镜头强行拉到太阳塔、播一遍从 startSize 到 targetSize 的缩放，
    /// 播完才把状态放回 Free。读档时这三样都不能要：位置要按存档、不要动画、相机要能拖动。
    ///
    /// 但 CallLevelStartEvent 本身不能删 —— LevelManager.OnLevelStartEvent 靠它初始化天气/数据/
    /// 时间/状态/刷新/音频六个管理器。所以只掐掉相机这一个订阅者。
    /// </summary>
    [HarmonyPatch(typeof(CameraController), "OnLevelStartEvent")]
    internal static class Suppress_CameraIntro
    {
        static bool Prefix()
        {
            if (!SlotLoader.SuppressBroadcast) return true;
            ModLog.I("[读档] 跳过相机入场（不拉镜头、不播缩放）");
            return false;
        }
    }
}
