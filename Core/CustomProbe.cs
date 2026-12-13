using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 自定义类型（不继承原版 Enemy/Tower/Bullet 的 mod 类型）到底有哪些、挂在哪、有什么入口。
    /// 这是"不依赖原版类型"的 mod 能被存读档接管的前提：先看见它们，再谈还原。
    /// </summary>
    public static class CustomProbe
    {
        static readonly string[] VanillaNamespaces = { "UnityEngine", "Unity", "System", "TMPro", "DG.Tweening", "Spine", "Rewired" };

        public static void Dump(string filter = null)
        {
            var sb = new StringBuilder();

            // ① 场景里那些"不是原版类型"的 MonoBehaviour
            var roots = new List<string>();
            int n = 0;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                Type t;
                try { t = mb.GetType(); } catch { continue; }
                if (t.Namespace != null && VanillaNamespaces.Any(v => t.Namespace.StartsWith(v))) continue;
                if (t.Assembly == typeof(GameManager).Assembly) continue;      // 原版程序集里的都算原版
                string path;
                try { path = PathOf(mb.transform); } catch { path = "?"; }
                if (string.IsNullOrEmpty(filter) || path.Contains(filter) || t.Name.Contains(filter))
                {
                    roots.Add("    " + t.FullName + " @" + path + " enabled=" + mb.enabled);
                    if (++n >= 60) break;
                }
            }
            sb.AppendLine("· 场上的自定义组件 " + n + " 个");
            foreach (var r in roots) sb.AppendLine(r);

            // ② mod 程序集里跟"刷怪/波次/敌人"有关的类型与方法
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name;
                if (an.StartsWith("Unity") || an.StartsWith("System") || an == "Assembly-CSharp" || an.Contains("BepInEx") || an.Contains("Harmony") || an.Contains("0Harmony")) continue;
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                var hits = types.Where(t => t.Name.Contains("Spawn") || t.Name.Contains("Wave") || t.Name.Contains("Enemy")).Take(40).ToArray();
                if (hits.Length == 0) continue;
                sb.AppendLine("· 程序集 " + an + " 命中类型 " + hits.Length);
                foreach (var t in hits)
                {
                    // mod 类型可能引用本版本里不存在的类型（实测灰白里程引用了 EnemyVisual），
                    // 反射任何一步都可能抛 TypeLoadException，必须逐个兜住，否则整份扫描全废。
                    try
                    {
                        var ms = t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                            .Where(m => !m.IsSpecialName).Take(8).Select(m => m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")");
                        sb.AppendLine("    " + t.FullName + " : " + (t.BaseType?.Name ?? "-") + "  方法 " + string.Join(", ", ms));
                    }
                    catch (Exception e) { sb.AppendLine("    " + t.FullName + " : 反射失败 " + e.GetType().Name); }
                }
            }
            ModLog.I("[自定义] " + sb.ToString().Replace("\r\n", " \u21b5 ").Replace("\n", " \u21b5 "));
        }

        /// <summary>把某一类自定义组件的字段值全打出来（存/读档前后各打一次，就能看出它有没有被带上）。</summary>
        public static void DumpComponent(string typeName)
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                Type t;
                try { t = mb.GetType(); } catch { continue; }
                if (!string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase)) continue;
                n++;
                string path; try { path = PathOf(mb.transform); } catch { path = "?"; }
                sb.Append(path + " :" + t.Name + "|");
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    object v; try { v = f.GetValue(mb); } catch { continue; }
                    if (v is UnityEngine.Object) continue;
                    var s = v == null ? "null" : v.ToString();
                    // List<string> 之类要看到内容，不然全是 "System.Collections.Generic.List`1[System…"
                    if (v is System.Collections.IEnumerable en && !(v is string))
                    {
                        var items = new List<string>();
                        foreach (var it in en) { if (items.Count >= 10) { items.Add("…"); break; } items.Add(it == null ? "null" : it.ToString()); }
                        s = "[" + string.Join(",", items) + "]";
                        if (s.Length > 300) s = s.Substring(0, 300) + "…";
                    }
                    if (s != null && s.Length > 40) s = s.Substring(0, 40) + "…";
                    sb.Append(" " + f.Name + "=" + s);
                }
                sb.Append(" ↵ ");
                if (n >= 12) break;
            }
            ModLog.I("[组件] " + typeName + " 共 " + n + " 个：" + sb.ToString().Replace("\r\n", " ").Replace("\n", " "));
        }

        static string PathOf(Transform t)
        {
            var s = t.name;
            while (t.parent != null) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }
    }
}
