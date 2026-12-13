using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 黑幕期间把一次性音效丢掉。
    ///
    /// 为什么需要：读档是"重建"——塔是新的，还原时游戏自己会给塔补升级/建造的音效
    /// （UpgradeTower 那条链会 PlaySoundEffect），而那时幕布还盖着、画面全黑。
    /// 玩家听到的就是「黑幕里莫名其妙冒出一声塔升级音」，cris 管它叫"上本的声音"。
    ///
    /// 只掐 PlaySoundEffect（一次性音效），不动 PlayLoopMusic：关卡 BGM 是游戏自己
    /// 在载入时开始播的，掐掉它游戏不会补播，那就真成静音了。
    /// </summary>
    [HarmonyPatch]
    internal static class CurtainSfxPatch
    {
        static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            var list = new System.Collections.Generic.List<System.Reflection.MethodBase>();
            foreach (var m in AccessTools.GetDeclaredMethods(typeof(AudioManager)))
            {
                if (m.Name != "PlaySoundEffect") continue;
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(AudioType)) list.Add(m);
            }
            return list;
        }

        static bool Prefix(AudioType audioType)
        {
            if (!CurtainKeeper.BlockSfxDuringCurtain) return true;
            if (!CurtainKeeper.Visible) return true;
            CurtainKeeper.CountBlockedSfx(audioType);
            return false;
        }
    }
}
