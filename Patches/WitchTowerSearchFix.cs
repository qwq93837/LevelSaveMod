using HarmonyLib;
using UnityEngine;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 原版 <c>WitchTower.SearchTarget</c> 的空目标崩溃：
    ///
    /// <code>
    /// int num = -1;
    /// var array = Physics2D.OverlapCircleAll(pos, AttackRange, TowerData.attackLayer);
    /// for (...) if (!CheckHide(...)) num = i;
    /// lockTarget = array[num].transform;      // ← num 一直是 -1 时 array[-1]
    /// </code>
    ///
    /// 只要圈内没有候选（或者候选全被山挡住），每帧都抛 IndexOutOfRangeException，
    /// 塔就永远停在 SearchTarget、目标永远是 null —— 实测日志里成片
    /// <c>[EXC] Tower.Update : IndexOutOfRangeException</c>。
    ///
    /// 这里把整个方法按原逻辑重写一遍，只加一个 num &lt; 0 的出口，其它行为保持一致。
    /// 开关：<c>Advanced/FixWitchTowerSearch</c>（默认开）。
    /// </summary>
    [HarmonyPatch(typeof(WitchTower), "SearchTarget")]
    public static class WitchTowerSearchFix
    {
        static readonly AccessTools.FieldRef<Tower, Transform> Lock =
            AccessTools.FieldRefAccess<Tower, Transform>("lockTarget");

        public static bool Enabled = true;

        static bool Prefix(WitchTower __instance)
        {
            if (!Enabled) return true;
            try
            {
                var t = __instance;
                if (t == null || t.TowerData == null) return true;

                Collider2D[] arr = Physics2D.OverlapCircleAll(t.transform.position, t.AttackRange, t.TowerData.attackLayer);
                Lock(t) = null;
                if (arr == null || arr.Length == 0) return false;   // ← 原版就是死在这里

                int num = -1;
                for (int i = 0; i < arr.Length; i++)
                {
                    var col = arr[i];
                    if (col == null) continue;
                    var enemy = col.GetComponent<Enemy>();
                    if (enemy == null) continue;
                    float dist = Vector2.Distance(t.transform.position, col.transform.position);
                    Vector2 predicted;
                    try { predicted = enemy.GetPredictedPosition(dist / Mathf.Max(0.01f, t.BulletSpeed)); }
                    catch { predicted = col.transform.position; }
                    if (t.CheckHide(t.transform.position, predicted)) continue;
                    num = i;
                    if (enemy is Cloud cloud && cloud.HasLayerState) break;
                }
                if (num < 0) return false;                          // 全被挡：原版在这里抛异常

                Lock(t) = arr[num].transform;
                if (AccessTools.Method(typeof(Tower), "TargetExsit") != null)
                {
                    // TargetExsit 是 protected virtual：用反射调，等价于原版调用
                    var mi = AccessTools.Method(typeof(Tower), "TargetExsit");
                    bool ok = (bool)mi.Invoke(t, new object[] { Lock(t) });
                    if (ok) t.TowerActiveState = TowerActiveState.Attack;
                }
                return false;
            }
            catch (System.Exception e)
            {
                ModLog.W("[法术塔] 索敌补丁异常，回退原版：" + e.GetType().Name + " " + e.Message);
                return true;
            }
        }
    }
}
