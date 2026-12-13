using System;
using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>抓 Tower / Enemy / Wall 每帧更新里抛出的异常——用户的崩溃栈都出自这里。</summary>
    [HarmonyPatch(typeof(Tower), "UpdateTowerState")]
    internal static class ExcPatch_TowerUpdateState
    {
        static Exception Finalizer(Exception __exception)
        {
            if (__exception != null) ExceptionCounter.Hit("Tower.UpdateTowerState", __exception);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(Tower), "Update")]
    internal static class ExcPatch_TowerUpdate
    {
        static Exception Finalizer(Exception __exception)
        {
            if (__exception != null) ExceptionCounter.Hit("Tower.Update", __exception);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(Enemy), "Update")]
    internal static class ExcPatch_EnemyUpdate
    {
        static Exception Finalizer(Exception __exception, Enemy __instance)
        {
            if (__exception != null)
            {
                ExceptionCounter.Hit("Enemy.Update", __exception);
                try
                {
                    var st = __exception.StackTrace ?? "";
                    var lines = st.Split('\n');
                    ModLog.E("[EXC-ST] " + __exception.GetType().Name + " @ " + (lines.Length > 0 ? lines[0].Trim() : "?")
                        + (lines.Length > 1 ? " ← " + lines[1].Trim() : ""));
                }
                catch { }
                // 读档后敌人抛 NRE 时，得知道到底是哪个引用是空的 —— 光看 "NullReferenceException"
                // 没法定位。这里把实例上的引用字段和集合长度一起打出来。
                Diag(__instance);
            }
            return __exception;
        }

        static void Diag(Enemy e)
        {
            try
            {
                if (e == null) { ModLog.E("[EXC-DIAG] 敌人实例为空"); return; }
                var sb = new System.Text.StringBuilder("[EXC-DIAG] ").Append(e.name)
                    .Append(" 位=").Append(e.transform.position.ToString("0.00"));
                var t = typeof(Enemy);
                var st = t.GetField("enemyState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (st != null) sb.Append(" 状态=").Append(st.GetValue(e));
                foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (f.FieldType.IsValueType) continue;
                    object v = null;
                    try { v = f.GetValue(e); } catch { continue; }
                    if (v == null) sb.Append(" 空=").Append(f.Name);
                    else if (v is System.Collections.IList lst) sb.Append(' ').Append(f.Name).Append(".Count=").Append(lst.Count);
                }
                // 路径点列表里混进已销毁/空项，mod 敌人重写 GetNextPos 时会直接空引用
                var tl = t.GetField("targetList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(e) as System.Collections.IList;
                if (tl != null)
                {
                    int bad = 0;
                    for (int i = 0; i < tl.Count; i++)
                        if ((tl[i] as UnityEngine.Object) == null) bad++;
                    sb.Append(" 路径点=").Append(tl.Count).Append(" 其中空/已销毁=").Append(bad);
                }
                // 状态效果里如果 stateData 是空，UpdateEnemyState 会每帧空引用 —— 单独查一遍
                var cs = t.GetField("currentStateList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                var list = cs?.GetValue(e) as System.Collections.IList;
                if (list != null)
                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = list[i];
                        if (item == null) { sb.Append(" [状态").Append(i).Append("=空]"); continue; }
                        var sd = item.GetType().GetField("stateData");
                        var v = sd?.GetValue(item);
                        sb.Append(" 状态").Append(i).Append(".stateData=").Append(v == null ? "空" : v.ToString());
                    }
                ModLog.E(sb.ToString());
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Wall), "Update")]
    internal static class ExcPatch_WallUpdate
    {
        static Exception Finalizer(Exception __exception)
        {
            if (__exception != null) ExceptionCounter.Hit("Wall.Update", __exception);
            return __exception;
        }
    }

    /// <summary>
    /// ★ 真缺陷绕行：本游戏（此实例的 mod 组合下）从预部署进入战斗时，
    ///   PreparePanelController.ClickStartButton → GameManager.ContinueGame → CallEndSelectTowerEvent
    ///   → TowerInfoPanelController.OnEndSelectTowerEvent → SellButton.UpdateValue() 抛空引用。
    ///   多播委托里一个订阅者抛异常 ⇒ 整条事件链中断 ⇒ UIManager 没能收尾 ⇒ 预部署面板不消失、
    ///   状态被压回"准备"、Time.timeScale 停在 0（= 用户报的"预部署状态未去"）。
    ///   UpdateValue 只是刷新卖出价文本，吞掉它让链路走完是安全的；堆栈仍然计数并存日志。
    /// </summary>
    [HarmonyPatch(typeof(TowerInfoPanelController), "OnEndSelectTowerEvent")]
    internal static class ExcPatch_TowerInfoPanelEndSelect
    {
        static Exception Finalizer(Exception __exception)
        {
            if (__exception is NullReferenceException)
            {
                ExceptionCounter.Hit("TowerInfoPanelController.OnEndSelectTowerEvent(已吞)", __exception);
                return null;
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(SellButton), "UpdateValue")]
    internal static class ExcPatch_SellButtonUpdateValue
    {
        static Exception Finalizer(Exception __exception)
        {
            if (__exception is NullReferenceException)
            {
                ExceptionCounter.Hit("SellButton.UpdateValue(已吞)", __exception);
                return null;      // 吞掉，别中断开战事件链
            }
            return __exception;
        }
    }

    /// <summary>兜底：Unity 把 MonoBehaviour 里没接住的异常都送到 Debug.LogException。</summary>
    [HarmonyPatch(typeof(UnityEngine.Debug), "LogException", new Type[] { typeof(Exception) })]
    internal static class ExcPatch_LogException
    {
        static void Prefix(Exception __0)
        {
            if (__0 != null) ExceptionCounter.Hit("Unity.Debug.LogException", __0);
        }
    }
}
