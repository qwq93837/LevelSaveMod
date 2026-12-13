using System;
using System.Collections.Generic;
using System.Reflection;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// mod 的**静态**标量状态。以前完全没管，于是一类值悄悄丢掉了：
    /// MapPack 的 AzureMineRuntime 是静态类，天蓝矿数量就在 static _amount 上，
    /// UI 那个「天蓝矿 N」的数字就是它，读档后地图脚本 Reset() 会把它打回目标值。
    /// 这里把 mod 程序集里所有静态 int/float/bool/枚举字段按「类型|字段」归档，读档后写回。
    /// 只碰 mod 程序集：Assembly-CSharp、Unity、BepInEx、Harmony、Newtonsoft、I2、DG、Mono 一律跳过。
    /// </summary>
    public static class StaticModStateIO
    {
        [Serializable]
        public class StaticFieldSnap
        {
            public string TypeKey;
            public string Field;
            /// <summary>0=float 1=int 2=bool 3=enum 4=集合/字典（走 UniversalSerializer）</summary>
            public int Kind;
            public float F;
            public int I;
            public bool B;
            public ValueSnap Complex;
        }

        internal static bool Enabled = true;

        internal static int MaxFields = 2000;
        static int _skippedTypes;
        static bool _loggedFields;
        internal static int MaxCollectionItems = 4000;

        static readonly string[] SkipAsmPrefix = { "System", "mscorlib", "netstandard", "Unity", "UnityEngine", "Unity.", "BepInEx", "0Harmony", "Harmony", "Mono", "Newtonsoft", "I2", "DG.", "DamageNumbersPro", "com.unity", "Assembly-CSharp", "LevelSaveMod", "Anonymously Hosted" };

        /// <summary>配置里给出的类型全名前缀（小写比较）。命中就整份跳过：不抓、也不写回。</summary>
        static string[] _skipTypePrefixes;

        internal static bool SkipType(Type t)
        {
            if (t == null) return true;
            try
            {
                if (_skipTypePrefixes == null)
                {
                    var raw = Plugin.SkipStaticTypes != null ? Plugin.SkipStaticTypes.Value : null;
                    _skipTypePrefixes = string.IsNullOrEmpty(raw)
                        ? new string[0]
                        : raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < _skipTypePrefixes.Length; i++) _skipTypePrefixes[i] = _skipTypePrefixes[i].Trim().ToLowerInvariant();
                }
            }
            catch { _skipTypePrefixes = new string[0]; }
            if (_skipTypePrefixes.Length == 0) return false;
            var n = (t.FullName ?? t.Name ?? "");
            if (n.Length == 0) return false;
            n = n.ToLowerInvariant();
            foreach (var p in _skipTypePrefixes) if (p.Length > 0 && n.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        static bool SkipAssembly(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            foreach (var p in SkipAsmPrefix) if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static IEnumerable<Type> ModTypes()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (SkipAssembly(asm.GetName().Name ?? "")) continue;
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types; } catch { continue; }
                foreach (var t in types) if (t != null) yield return t;
            }
        }

        static readonly HashSet<Type> PlainLeaf = new HashSet<Type>
        {
            typeof(int), typeof(long), typeof(float), typeof(double), typeof(bool), typeof(byte), typeof(short),
            typeof(string), typeof(UnityEngine.Vector2), typeof(UnityEngine.Vector3), typeof(UnityEngine.Vector2Int),
            typeof(UnityEngine.Vector3Int), typeof(UnityEngine.Color), typeof(UnityEngine.Rect), typeof(UnityEngine.Quaternion),
        };

        internal static bool IsPlainType(Type t)
        {
            if (t == null) return false;
            if (PlainLeaf.Contains(t)) return true;
            if (t.IsEnum) return true;
            return false;
        }

        /// <summary>数组 / List / HashSet / Dictionary，且元素（键值）都是纯值类型 —— 能安全整份拍下来的那些。</summary>
        internal static bool IsPlainCollection(Type t)
        {
            if (t == null) return false;
            if (t.IsArray) return IsPlainType(t.GetElementType());
            if (!t.IsGenericType) return false;
            var def = t.GetGenericTypeDefinition();
            if (def == typeof(System.Collections.Generic.List<>) || def == typeof(System.Collections.Generic.HashSet<>)
                || def == typeof(System.Collections.Generic.Queue<>) || def == typeof(System.Collections.Generic.Stack<>))
                return IsPlainType(t.GetGenericArguments()[0]);
            if (def == typeof(System.Collections.Generic.Dictionary<,>) || def == typeof(System.Collections.Generic.SortedDictionary<,>))
                return IsPlainType(t.GetGenericArguments()[0]) && IsPlainType(t.GetGenericArguments()[1]);
            return false;
        }

        internal static int CountOf(object o)
        {
            if (o == null) return -1;
            var pi = o.GetType().GetProperty("Count");
            if (pi == null) return -1;
            try { return (int)pi.GetValue(o); } catch { return -1; }
        }

        public static List<StaticFieldSnap> Capture()
        {
            var list = new List<StaticFieldSnap>();
            int types = 0;
            try
            {
                foreach (var t in ModTypes())
                {
                    if (SkipType(t)) { _skippedTypes++; continue; }   // 配置排除（例如持 Harmony/Delegate/场景对象的 mod 静态）
                    if (list.Count >= MaxFields)
            {
                if (!_loggedFields) { _loggedFields = true; ModLog.I("[静态] 字段数到达上限 " + MaxFields + "，已截断（配置 Advanced/StaticMaxFields 可调大）"); }
                break;
            }
                    var tk = StableId.TypeKey(t);
                    FieldInfo[] fs;
                    try { fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); } catch { continue; }
                    bool any = false;
                    foreach (var f in fs)
                    {
                        if (list.Count >= MaxFields)
            {
                if (!_loggedFields) { _loggedFields = true; ModLog.I("[静态] 字段数到达上限 " + MaxFields + "，已截断（配置 Advanced/StaticMaxFields 可调大）"); }
                break;
            }
                        if (f.IsLiteral) continue;                    // 常量不动
                        var ft = f.FieldType;
                        // 集合/字典：只要是"纯值类型元素"，就按通用规则一起归档。
                        // readonly 的也能救 —— 不写字段，改成原地改集合内容。
                        if (IsPlainCollection(ft))
                        {
                            object cv;
                            try { cv = f.GetValue(null); } catch { continue; }
                            if (cv == null) continue;
                            int cnt = CountOf(cv);
                            if (cnt < 0 || cnt > MaxCollectionItems) { ModLog.I("[静态] 跳过超大集合 " + t.Name + "." + f.Name + "（" + cnt + " 项）"); continue; }
                            try
                            {
                                var snapC = UniversalSerializer.Capture(cv);
                                if (cnt > 0) ModLog.I("[静态] 采集集合 " + t.Name + "." + f.Name + " = " + cnt + " 项 (快照 Kind=" + snapC.Kind + " Items=" + (snapC.Items == null ? 0 : snapC.Items.Count) + ")");
                                list.Add(new StaticFieldSnap { TypeKey = tk, Field = f.Name, Kind = 4, Complex = snapC });
                                any = true;
                            }
                            catch { }
                            continue;
                        }
                        if (f.IsInitOnly) continue;                   // 标量 readonly 写不进去
                        try
                        {
                            if (ft == typeof(float)) { list.Add(new StaticFieldSnap { TypeKey = tk, Field = f.Name, Kind = 0, F = (float)f.GetValue(null) }); any = true; }
                            else if (ft == typeof(int)) { list.Add(new StaticFieldSnap { TypeKey = tk, Field = f.Name, Kind = 1, I = (int)f.GetValue(null) }); any = true; }
                            else if (ft == typeof(bool)) { list.Add(new StaticFieldSnap { TypeKey = tk, Field = f.Name, Kind = 2, B = (bool)f.GetValue(null) }); any = true; }
                            else if (ft.IsEnum) { list.Add(new StaticFieldSnap { TypeKey = tk, Field = f.Name, Kind = 3, I = Convert.ToInt32(f.GetValue(null)) }); any = true; }
                        }
                        catch { }
                    }
                    if (any) types++;
                }
            }
            catch (Exception e) { ModLog.W("[静态] 抓取失败: " + e.Message); }
            int coll = 0;
            foreach (var x in list) if (x.Kind == 4) coll++;
            ModLog.I("[静态] 归档 " + list.Count + " 个静态字段（" + types + " 个类型，其中集合/字典 " + coll + " 个）");
            if (_skippedTypes > 0)
                ModLog.I("[静态] 按配置排除 " + _skippedTypes + " 个类型（Advanced/SkipStaticTypes，命中即整份跳过）");
            _skippedTypes = 0;
            return list;
        }

        public static void Apply(List<StaticFieldSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            if (!Enabled) { ModLog.I("[静态] 开关关闭，跳过还原（存档里有 " + snaps.Count + " 项）"); return; }
            int ok = 0, miss = 0;
            var cache = new Dictionary<string, Type>();
            foreach (var s in snaps)
            {
                if (!cache.TryGetValue(s.TypeKey, out var t))
                {
                    t = StableId.ParseTypeKey(s.TypeKey);
                    cache[s.TypeKey] = t;
                }
                if (t == null) { miss++; continue; }
                if (SkipType(t)) { miss++; continue; }    // 配置排除的类型，老存档里的记录也不写回
                FieldInfo f;
                try { f = t.GetField(s.Field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); } catch { miss++; continue; }
                if (f == null) { miss++; continue; }
                try
                {
                    switch (s.Kind)
                    {
                        case 0: if (f.FieldType == typeof(float)) { f.SetValue(null, s.F); ok++; } break;
                        case 1: if (f.FieldType == typeof(int)) { f.SetValue(null, s.I); ok++; } break;
                        case 2: if (f.FieldType == typeof(bool)) { f.SetValue(null, s.B); ok++; } break;
                        case 3: if (f.FieldType.IsEnum) { f.SetValue(null, Enum.ToObject(f.FieldType, s.I)); ok++; } break;
                        case 4:
                            {
                                // 原地改集合内容：readonly 的静态集合也能救回来
                                object cur = f.GetValue(null);
                                int before = CountOf(cur);
                                // 单靠 in-place Restore 对字典不可靠（实测 Dictionary 前=0 后=0）：
                                // 改成"先从快照造一个新的，再逐项灌进原容器"，readonly 的容器也能被灌满。
                                object made = null;
                                try { made = UniversalSerializer.CreateFromSnap(s.Complex, f.FieldType); } catch { }
                                bool filled = false;
                                if (cur is System.Collections.IDictionary cd && made is System.Collections.IDictionary md)
                                {
                                    try
                                    {
                                        cd.Clear();
                                        foreach (System.Collections.DictionaryEntry e in md) cd[e.Key] = e.Value;
                                        filled = cd.Count > 0;
                                    }
                                    catch { }
                                }
                                else if (cur is System.Collections.IList cl && made is System.Collections.IList ml)
                                {
                                    try
                                    {
                                        cl.Clear();
                                        foreach (var it in ml) cl.Add(it);
                                        filled = cl.Count > 0;
                                    }
                                    catch { }
                                }
                                if (!filled && cur != null) { UniversalSerializer.Restore(cur, s.Complex); }
                                if (cur == null && !f.IsInitOnly && made != null) { f.SetValue(null, made); filled = true; }
                                if (filled || cur != null) ok++;
                                ModLog.I("[静态] 集合回填 " + t.Name + "." + s.Field + " 前=" + before + " 后=" + CountOf(cur) + " 灌入=" + filled);
                                break;
                            }
                    }
                }
                catch { miss++; }
            }
            // 静态资源类（天蓝矿这种）自己带 UpdateHud，写完值要让它把 UI 重新算一遍
            int hud = 0;
            foreach (var t in cache.Values)
            {
                if (t == null) continue;
                foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.GetParameters().Length != 0) continue;
                    if (m.Name != "UpdateHud" && m.Name != "RefreshHud" && m.Name != "Refresh") continue;
                    try { m.Invoke(null, null); hud++; } catch { }
                    break;
                }
            }
            ModLog.I("[静态] 还原 " + ok + " / " + snaps.Count + " 个静态字段（缺 " + miss + "），HUD刷新 " + hud);
        }
    }
}
