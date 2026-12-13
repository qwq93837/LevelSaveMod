using HarmonyLib;
using LevelSaveMod.Core;
using UnityEngine;

namespace LevelSaveMod.Patches
{
    /// <summary>取池子对象时记下"最近一个"。</summary>
    [HarmonyPatch(typeof(PoolManager), "GetObject")]
    public static class PoolGetObjectPatch
    {
        static void Postfix(GameObject __result)
        {
            try { VfxSpawnRegistry.LastHooked = __result; } catch { }
        }
    }

    /// <summary>游戏放一次性特效的入口：把刚取出的那个对象标记成"特效"。</summary>
    [HarmonyPatch(typeof(VFXManager), "InitVFX")]
    public static class VfxInitMarkPatch
    {
        static void Postfix()
        {
            try { VfxSpawnRegistry.Mark(VfxSpawnRegistry.LastHooked); } catch { }
        }
    }
}
