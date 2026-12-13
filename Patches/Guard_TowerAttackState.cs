using System.Collections;
using HarmonyLib;
using UnityEngine;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// **通用**守卫：所有塔开火都走 `Tower.OnAttackState()`（Tower.cs:419）这一个出口，它只查
    /// `TargetExsit(lockTarget)` —— 而 `TargetExsit` 只判断 `!= null &amp;&amp; gameObject.activeSelf`（Tower.cs:688）。
    /// 于是"lockTarget 是个活着、但没有 Enemy 组件的 Transform"（典型：被组件引用回填绑成了塔自己、
    /// 或绑到敌人身上的视觉子节点）能一路走到各塔自己的 `Attack()` 里，第一句
    /// `lockTarget.GetComponent&lt;Enemy&gt;()...` 就每帧抛 NullReferenceException。
    ///
    /// 这不是某一座塔的问题：任何 `TowerData.needTarget` 的塔都会中。所以修在出口上，而不是给某个
    /// 塔类打针对性补丁 —— 这里统一校验"目标还在、而且真的是个带 Enemy 的对象"，不满足就清空目标、
    /// 打回索敌态，并且**不让原方法启动 Attack 协程**。
    /// </summary>
    internal static class TowerTargetSanitizer
    {
        static readonly AccessTools.FieldRef<Tower, Transform> Lock =
            AccessTools.FieldRefAccess<Tower, Transform>("lockTarget");

        static int _fixed;
        static float _nextLog;

        /// <summary>
        /// 判定"目标引用坏了"的**唯一口径**：既不是敌人、也不是塔。
        /// 只查 Enemy 会把复活水晶 / 复活水晶EX / 治疗水晶 / 治疗水晶EX / 临时治疗水晶全打成"坏目标" ——
        /// 它们的目标本来就是**塔**（阵亡塔要复活、残血塔要治疗），清掉等于把这几个塔类判死刑，永不开工。
        /// 这个口径必须只有一份实现：守卫（每帧出口）和读档自愈（SnapshotRestore.RestoreTowerLocks）都调它，
        /// 否则两处一旦不同步，就会出现"读档后水晶又不干活"这种只在某条路径上复现的怪象。
        /// </summary>
        internal static bool IsBadTarget(Transform lt)
        {
            if (lt == null) return false;
            if (lt.GetComponent<Enemy>() != null) return false;
            if (lt.GetComponent<Tower>() != null) return false;
            return true;
        }

        /// <summary>lockTarget 指向的对象"谁都认不出来"（在 Unity 眼里却"存在且激活"）</summary>
        internal static bool Bad(Tower t) => IsBadTarget(Lock(t));

        /// <summary>清掉坏目标并打回索敌态。返回是否动过。</summary>
        internal static bool Sanitize(Tower t, string who)
        {
            if (t == null || t.TowerData == null) return false;
            if (!Bad(t)) return false;
            try
            {
                Lock(t) = null;
                t.TowerActiveState = TowerActiveState.SearchTarget;
            }
            catch { return false; }
            _fixed++;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextLog)
            {
                _nextLog = now + 2f;
                ModLog.W("[目标] " + who + " 拦下失效锁定目标：" + t.GetType().Name
                    + " @(" + t.transform.position.x.ToString("0.0") + "," + t.transform.position.y.ToString("0.0")
                    + ")，已清空并打回索敌；累计 " + _fixed + " 次");
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Tower), "OnAttackState")]
    internal static class Guard_TowerOnAttackState
    {
        /// <summary>
        /// 注意：**不要**用 `ref IEnumerator __result` 去替换返回值 —— OnAttackState 里内联启动了
        /// 迭代器方法，HarmonyX 在这种方法上给前缀塞 __result 会在 PatchAll 阶段抛异常，
        /// 而 Awake 里任何一次 PatchAll 抛异常都会把后面的注册（包括 Hotkey）全掐掉 ⇒ 表现是
        /// "插件根本没起来，F7 没反应"。所以这里只用 bool 前缀：要么放行，要么整个方法跳过。
        /// 跳过前已经把状态打回 SearchTarget，下一帧会走索敌分支。
        /// </summary>
        static bool Prefix(Tower __instance)
        {
            try
            {
                if (__instance == null || __instance.TowerData == null) return true;
                if (!__instance.TowerData.needTarget) return true;      // 不需要目标的塔照原样走
                if (TowerTargetSanitizer.Sanitize(__instance, "OnAttackState")) return false;
            }
            catch { }
            return true;
        }
    }

    [HarmonyPatch(typeof(Tower), "OnCoolDownState")]
    internal static class Guard_TowerOnCoolDownState
    {
        static void Prefix(Tower __instance)
        {
            try
            {
                if (__instance == null || __instance.TowerData == null) return;
                if (!__instance.TowerData.needTarget) return;
                // 冷却判定里也有 lockTarget.GetComponent<Enemy>()（Tower.cs:444），先清掉坏的，
                // 让原方法的 !TargetExsit(lockTarget) 提前短路。
                TowerTargetSanitizer.Sanitize(__instance, "OnCoolDownState");
            }
            catch { }
        }
    }
}
