using System;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 区域激活（关卡里"把可玩区域往外扩"的关卡特性）到底动了哪些字段：
    /// 把 LevelBuff_Move*Bound 的类型成员和场上实例的取值全打出来，
    /// 还原时才知道该抓什么、该按什么。
    /// </summary>
    public static class RegionProbe
    {
        public static void Dump()
        {
            var sb = new StringBuilder();
            var asm = typeof(GameManager).Assembly;
            var types = asm.GetTypes().Where(t => t.Name.StartsWith("LevelBuff_Move") || t.Name == "LevelBuff_Weather").ToArray();
            foreach (var t in types)
            {
                sb.AppendLine("· 类型 " + t.FullName + " : " + t.BaseType?.Name);
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    sb.AppendLine("    字段 " + f.FieldType.Name + " " + f.Name);
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!m.IsSpecialName) sb.AppendLine("    方法 " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")");
            }

            // 场上实例 + 取值
            var all = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
            int n = 0;
            foreach (var mb in all)
            {
                if (mb == null) continue;
                var tn = mb.GetType().Name;
                if (!tn.StartsWith("LevelBuff_Move")) continue;
                n++;
                sb.AppendLine("· 实例 " + tn + " on " + (mb.transform.parent != null ? mb.transform.parent.name : "-") + "/" + mb.name + " enabled=" + mb.enabled);
                foreach (var f in mb.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    object v;
                    try { v = f.GetValue(mb); } catch { continue; }
                    sb.AppendLine("    " + f.Name + " = " + (v == null ? "null" : v.ToString()));
                }
                if (n >= 8) break;
            }
            if (n == 0) sb.AppendLine("· 场上没有 LevelBuff_Move* 实例");

            // 地图/相机上跟"可玩区域"有关的数
            var md = Singleton<MapDataManager>.Instance;
            if (md != null)
                foreach (var f in md.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!(f.Name.ToLower().Contains("width") || f.Name.ToLower().Contains("height") || f.Name.ToLower().Contains("bound"))) continue;
                    object v; try { v = f.GetValue(md); } catch { continue; }
                    sb.AppendLine("· MapData." + f.Name + " = " + v);
                }
            ModLog.I("[区域] " + sb.ToString().Replace("\r\n", " \u21b5 ").Replace("\n", " \u21b5 "));
        }
    }
}
