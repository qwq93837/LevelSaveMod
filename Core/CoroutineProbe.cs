using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 协程探针：只做观测，不改行为。
    /// 目的：搞清楚"读档时正在跑的协程"到底能不能被描述下来 ——
    /// C# 迭代器编译出来是一个普通对象，里面 <c>&lt;&gt;1__state</c> 就是"停在第几个 yield"，
    /// 其余参数是普通字段。只要能读到这些字段，理论上就能存下来再接着跑。
    /// 这个探针把每次 StartCoroutine 的宿主、迭代器类型、字段清单打出来，用来判断可行性。
    /// </summary>
    [HarmonyPatch]
    internal static class CoroutineProbe
    {
        internal static bool Enabled;
        static readonly HashSet<string> _seen = new HashSet<string>();
        internal static int Logged;

        [HarmonyPatch(typeof(MonoBehaviour), "StartCoroutine", new Type[] { typeof(IEnumerator) })]
        [HarmonyPostfix]
        internal static void AfterStart(MonoBehaviour __instance, IEnumerator __0)
        {
            if (!Enabled || __0 == null || Logged >= 400) return;
            try
            {
                var t = __0.GetType();
                string host = __instance == null ? "null" : __instance.GetType().Name;
                string key = host + "|" + t.Name;
                if (!_seen.Add(key)) return;

                var sb = new System.Text.StringBuilder();
                sb.Append("[Cor] ").Append(host).Append(" -> ").Append(t.FullName);
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    object v;
                    try { v = f.GetValue(__0); } catch { v = "?"; }
                    string s = v == null ? "null" : v.ToString();
                    if (s != null && s.Length > 40) s = s.Substring(0, 40) + "…";
                    sb.Append(" | ").Append(f.Name).Append('=').Append(s);
                }
                Logged++;
                ModLog.I(sb.ToString());
            }
            catch (Exception e) { ModLog.W("[Cor] 探针失败: " + e.Message); }
        }
    }
}
