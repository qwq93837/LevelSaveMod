using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 通用数值字段快照：把一个管理器（LevelSpawnManager / LevelTimeManager 这类）
    /// 上所有 float / int / bool / 枚举字段一把抓下来、再原样写回去。
    /// 目的是"游戏里有的数值状态，存档里就有"，不用每发现一个漏一个地补。
    /// </summary>
    [Serializable]
    public class FieldValue
    {
        public string Name;
        /// <summary>0=float 1=int 2=bool 3=enum</summary>
        public int Kind;
        public float F;
        public int I;
        public bool B;
    }

    public static class FieldBag
    {
        public static List<FieldValue> Capture(object target)
        {
            var list = new List<FieldValue>();
            if (target == null) return list;

            foreach (var f in Fields(target.GetType()))
            {
                try
                {
                    var t = f.FieldType;
                    if (t == typeof(float)) list.Add(new FieldValue { Name = f.Name, Kind = 0, F = (float)f.GetValue(target) });
                    else if (t == typeof(int)) list.Add(new FieldValue { Name = f.Name, Kind = 1, I = (int)f.GetValue(target) });
                    else if (t == typeof(bool)) list.Add(new FieldValue { Name = f.Name, Kind = 2, B = (bool)f.GetValue(target) });
                    else if (t.IsEnum) list.Add(new FieldValue { Name = f.Name, Kind = 3, I = Convert.ToInt32(f.GetValue(target)) });
                }
                catch { }
            }
            return list;
        }

        /// <summary>按名字把值写回去。返回 (成功数, 总数)。</summary>
        public static (int ok, int total) Apply(object target, List<FieldValue> values, string tag)
        {
            if (target == null || values == null) return (0, 0);
            int ok = 0;
            foreach (var v in values)
            {
                try
                {
                    var f = target.GetType().GetField(v.Name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null) continue;
                    switch (v.Kind)
                    {
                        case 0: if (f.FieldType == typeof(float)) { f.SetValue(target, v.F); ok++; } break;
                        case 1: if (f.FieldType == typeof(int)) { f.SetValue(target, v.I); ok++; } break;
                        case 2: if (f.FieldType == typeof(bool)) { f.SetValue(target, v.B); ok++; } break;
                        case 3:
                            if (f.FieldType.IsEnum)
                            {
                                var max = Enum.GetValues(f.FieldType).Length - 1;
                                f.SetValue(target, Enum.ToObject(f.FieldType, Mathf.Clamp(v.I, 0, max)));
                                ok++;
                            }
                            break;
                    }
                }
                catch (Exception e) { ModLog.W($"[{tag}] 回填字段 {v.Name} 失败: {e.Message}"); }
            }
            return (ok, values.Count);
        }

        static IEnumerable<FieldInfo> Fields(Type t)
        {
            for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
                foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    yield return f;
        }

        public static string Describe(List<FieldValue> list)
        {
            if (list == null || list.Count == 0) return "无";
            var parts = new List<string>();
            foreach (var v in list)
                parts.Add(v.Name + "=" + (v.Kind == 0 ? v.F.ToString("0.##") : v.Kind == 1 || v.Kind == 3 ? v.I.ToString() : v.B.ToString()));
            return string.Join(" ", parts);
        }
    }
}
