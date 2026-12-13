using System;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 预部署面板那条「开始游戏 / 防御塔」的建造栏。
    /// 它不靠 SetActive 开关，而是 PreparePanelController 把按钮 RectTransform
    /// 滑进来（MoveInButtons）/ 滑出去（MoveOutButtons）。读档时关卡自己会滑出去一次，
    /// 所以光还原 UI 节点的坐标会被它盖掉 —— 存档里记着"当时是推进来的"时，揭幕后再滑进来一次。
    /// </summary>
    public static class PrepareBarProbe
    {
        static Type FindType()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetTypes().FirstOrDefault(x => x.Name == "PreparePanelController");
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        static Component FindPanel()
        {
            var t = FindType();
            if (t == null) return null;
            try { return UnityEngine.Object.FindObjectOfType(t) as Component; } catch { return null; }
        }

        public static bool IsIn()
        {
            var p = FindPanel();
            if (p == null) return false;
            var f = p.GetType().GetField("buttonExsit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { try { return (bool)f.GetValue(p); } catch { } }
            return false;
        }

        public static bool MoveIn(float time = 0.2f)
        {
            var p = FindPanel();
            if (p == null) return false;
            var m = p.GetType().GetMethod("MoveInButtons", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (m == null) return false;
            try
            {
                m.Invoke(p, m.GetParameters().Length == 1 ? new object[] { time } : new object[0]);
                ModLog.I("[UI] 预部署栏已滑回（存档时它是推进来的）");
                return true;
            }
            catch (Exception e) { ModLog.W("[UI] 预部署栏还原失败: " + e.Message); return false; }
        }
    }
}
