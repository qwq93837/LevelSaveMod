using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 通用反射入口：按"类型名 + 方法名"调用 mod 自己的入口（例如某个 mod 自建刷怪）。
    /// 这是"不为一款 mod 改一次代码"的那一半 —— 需要驱动谁，写在脚本里就行。
    /// </summary>
    public static class ReflectCall
    {
        public static bool Run(JObject st, Action<string> log)
        {
            string typePat = st["类型"]?.ToString();
            string method = st["方法"]?.ToString();
            var argArr = st["参数"] as JArray;
            int want = argArr?.Count ?? 0;

            if (string.IsNullOrEmpty(typePat) || string.IsNullOrEmpty(method)) { log("  !! 调用：缺 类型 或 方法"); return true; }

            bool allowVanilla = st["原版"] != null && (bool)st["原版"];
            Type type = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("Unity") || an.StartsWith("System") || an.Contains("BepInEx") || an.Contains("Harmony")) continue;
                if (an == "Assembly-CSharp" && !allowVanilla) continue;
                Type[] ts; try { ts = asm.GetTypes(); } catch { continue; }
                type = ts.FirstOrDefault(t => t.FullName == typePat)
                    ?? ts.FirstOrDefault(t => t.Name == typePat)
                    ?? ts.FirstOrDefault(t => t.FullName != null && t.FullName.EndsWith("." + typePat));
                if (type != null) break;
            }
            if (type == null) { log("  !! 调用：找不到类型 " + typePat); return true; }

            MethodInfo mi = null;
            try
            {
                mi = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(m => m.Name == method)
                    .FirstOrDefault(m => m.GetParameters().Length == want)
                    ?? type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        .FirstOrDefault(m => m.Name == method);
            }
            catch (Exception e) { log("  !! 调用：反射 " + type.Name + "." + method + " 失败 " + e.GetType().Name); return true; }
            if (mi == null) { log("  !! 调用：" + type.Name + " 上没有方法 " + method); return true; }

            object target = null;
            if (!mi.IsStatic)
            {
                target = Resources.FindObjectsOfTypeAll(type).FirstOrDefault();
                if (target == null) { log("  !! 调用：" + type.Name + " 没有场上实例（需要先让它被创建）"); return true; }
            }

            var ps = mi.GetParameters();
            var argv = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                var tok = (argArr != null && i < argArr.Count) ? argArr[i] : null;
                try { argv[i] = Convert(tok, ps[i].ParameterType); }
                catch { argv[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null; }
            }
            try
            {
                var ret = mi.Invoke(target, argv);
                log("  → 调用 " + type.Name + "." + method + "(" + want + " 参) 成功，返回=" + (ret == null ? "null" : ret.ToString()));
            }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException tie ? tie.InnerException : e;
                log("  !! 调用 " + type.Name + "." + method + " 抛异常：" + inner?.GetType().Name + " " + inner?.Message);
            }
            return true;
        }

        static object Convert(JToken tok, Type t)
        {
            if (tok == null || tok.Type == JTokenType.Null) return t.IsValueType ? Activator.CreateInstance(t) : null;
            // 特殊占位：JSON 里没法写 LevelData_SO，用标记取当前关卡数据
            if (tok.Type == JTokenType.String && tok.ToString() == "$关卡数据")
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return null;
                // mod 关卡常常没有 currentLevelData（运行时造出来的关卡组），退回组里的那一关
                if (gm.currentLevelData != null) return gm.currentLevelData;
                var g = gm.currentLevelDataGroup;
                if (g?.levelDatas != null && g.levelDatas.Length > 0)
                {
                    int idx = SnapshotCapture.CurrentLevelIndex(gm);
                    if (idx < 0 || idx >= g.levelDatas.Length) idx = 0;
                    return g.levelDatas[idx];
                }
                return null;
            }
            if (t == typeof(string)) return tok.ToString();
            if (t == typeof(int)) return (int)tok;
            if (t == typeof(float)) return (float)tok;
            if (t == typeof(double)) return (double)tok;
            if (t == typeof(bool)) return (bool)tok;
            if (t == typeof(long)) return (long)tok;
            if (t.IsEnum) return Enum.Parse(t, tok.ToString(), true);
            return tok.ToObject(t);
        }
    }
}
