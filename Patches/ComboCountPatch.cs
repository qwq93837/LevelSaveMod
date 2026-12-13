using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    [HarmonyPatch(typeof(Tower), "get_ComboCount")]
    public static class ComboCountPatch
    {
        [HarmonyPrefix]
        static bool Prefix(Tower __instance, ref int __result)
        {
            if (ComboCountOverride.TryGet(__instance, out int v))
            {
                __result = v;
                return false;
            }
            return true;
        }
    }
}
