using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 补丁式 mod 常把"阶段进度"放在自己的静态字典里，键是场景对象、值是自定义类。
    /// 实测 Re: End of Hakuran 的 Stage7_8Controller 补丁就是这样：
    /// <c>static Dictionary&lt;Stage7_8Controller, ControllerData&gt; controllerDataDict</c>，
    /// ControllerData 里五个 bool（timeFlag000/00/0/1/2）决定第 5 天的五次事件
    /// （196.2s 敌人强度 +40%、294.3s 音乐淡出、343.35s Phase1、441.45s Phase2）。
    ///
    /// 这个字典既不在游戏对象上（我们的组件快照抓不到），键又不是值类型
    /// （StaticModStateIO 只收"键值都是纯值类型"的集合），于是读档后控制器换新实例、
    /// 字典里查不到 ⇒ 五个 flag 全部复位 ⇒ 已经触发过的事件会再来一遍（强度再加 40%、Phase 重演）。
    ///
    /// 这里补上这一类：静态字典的键是 UnityEngine.Object ⇒ 按"层级路径"存键，值按字段存；
    /// 读档时用路径把新实例找回来，把值塞进同一个字典。
    /// </summary>
    public static class ModObjectDictIO
    {
        [Serializable]
        public class Entry
        {
            public string KeyPath;          // 场景对象层级路径（同名对象会撞，只作参考）
            public string KeyType;          // 键类型（组件名）
            public float KeyX, KeyY;        // 位置：同名同型的塔/敌很多，靠位置才认得出是哪一个
            public Dictionary<string, string> Values;   // 值对象的字段 → 字符串
        }

        [Serializable]
        public class DictSnap
        {
            public string DeclaringType;    // 静态字段所在类型
            public string Field;            // 字段名
            public string ValueType;        // 值类型全名
            public List<Entry> Entries = new List<Entry>();
        }

        static readonly string[] SkipAsmPrefix = { "System", "mscorlib", "netstandard", "Unity", "UnityEngine", "Unity.",
            "BepInEx", "0Harmony", "HarmonyLib", "MonoMod", "Mono.Cecil", "Newtonsoft", "DG.Tweening", "I2", "TMPro", "LevelSaveMod" };

        static bool Skip(Type t)
        {
            var an = t.Assembly.GetName().Name ?? "";
            foreach (var p in SkipAsmPrefix) if (an.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        static string PathOf(object o)
        {
            var tr = o as Transform;
            if (tr == null)
            {
                var c = o as Component;
                if (c != null) tr = c.transform;
                else
                {
                    var go = o as GameObject;
                    if (go != null) tr = go.transform;
                }
            }
            if (tr == null) return null;
            var s = tr.name;
            while (tr.parent != null) { tr = tr.parent; s = tr.name + "/" + s; }
            return s;
        }

        static Dictionary<Type, Type> _dictValueType = new Dictionary<Type, Type>();

        static Type ValueTypeOf(Type fieldType)
        {
            Type v;
            if (_dictValueType.TryGetValue(fieldType, out v)) return v;
            v = null;
            if (fieldType.IsGenericType && fieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                var args = fieldType.GetGenericArguments();
                if (typeof(UnityEngine.Object).IsAssignableFrom(args[0])) v = args[1];
            }
            _dictValueType[fieldType] = v;
            return v;
        }

        static Dictionary<string, string> DumpValue(object val)
        {
            var d = new Dictionary<string, string>();
            if (val == null) return d;
            foreach (var f in val.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.IsInitOnly) continue;
                var ft = f.FieldType;
                bool plain = ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || ft == typeof(decimal);
                if (!plain) continue;
                object x;
                try { x = f.GetValue(val); } catch { continue; }
                d[f.Name] = x == null ? "" : Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture);
            }
            return d;
        }

        static object BuildValue(Type vt, Dictionary<string, string> values)
        {
            object val;
            try { val = Activator.CreateInstance(vt); } catch { return null; }
            if (val == null || values == null) return val;
            foreach (var kv in values)
            {
                var f = vt.GetField(kv.Key, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) continue;
                try
                {
                    object parsed = f.FieldType.IsEnum ? Enum.Parse(f.FieldType, kv.Value)
                        : (f.FieldType == typeof(string) ? kv.Value
                        : Convert.ChangeType(kv.Value, f.FieldType, System.Globalization.CultureInfo.InvariantCulture));
                    f.SetValue(val, parsed);
                }
                catch { }
            }
            return val;
        }

        public static List<DictSnap> Capture()
        {
            var list = new List<DictSnap>();
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var an = asm.GetName().Name ?? "";
                    bool skipAsm = false;
                    foreach (var p in SkipAsmPrefix) if (an.StartsWith(p, StringComparison.Ordinal)) { skipAsm = true; break; }
                    if (skipAsm) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (var t in types)
                    {
                        if (Skip(t)) continue;
                        if (LevelSaveMod.Core.StaticModStateIO.SkipType(t)) continue;   // 配置排除（Advanced/SkipStaticTypes）
                        FieldInfo[] fs;
                        try { fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); } catch { continue; }
                        foreach (var f in fs)
                        {
                            var vt = ValueTypeOf(f.FieldType);
                            if (vt == null) continue;
                            object dict;
                            try { dict = f.GetValue(null); } catch { continue; }
                            var d = dict as IDictionary;
                            if (d == null || d.Count == 0) continue;
                            var snap = new DictSnap { DeclaringType = t.FullName, Field = f.Name, ValueType = vt.FullName };
                            foreach (DictionaryEntry e in d)
                            {
                                var kp = PathOf(e.Key);
                                if (kp == null) continue;
                                var kc = e.Key as Component;
                                var kpPos = kc != null ? kc.transform.position : (e.Key as GameObject)?.transform.position ?? Vector3.zero;
                                snap.Entries.Add(new Entry
                                {
                                    KeyPath = kp,
                                    KeyType = e.Key.GetType().Name,
                                    KeyX = kpPos.x,
                                    KeyY = kpPos.y,
                                    Values = DumpValue(e.Value)
                                });
                            }
                            if (snap.Entries.Count > 0) list.Add(snap);
                        }
                    }
                }
            }
            catch (Exception e) { ModLog.W("[mod字典] 抓取失败: " + e.Message); }
            if (list.Count > 0)
                ModLog.I("[mod字典] 抓到 " + list.Count + " 个静态字典：" +
                    string.Join(", ", list.ConvertAll(x => x.DeclaringType.Substring(x.DeclaringType.LastIndexOf('.') + 1) + "." + x.Field + "(" + x.Entries.Count + ")").ToArray()));
            return list;
        }

        public static void Apply(List<DictSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            Dictionary<string, UnityEngine.Object> index = null;
            int ok = 0, miss = 0;
            foreach (var s in snaps)
            {
                try
                {
                    var dt = AccessTools_Type(s.DeclaringType);
                    if (dt != null && LevelSaveMod.Core.StaticModStateIO.SkipType(dt)) { miss += s.Entries.Count; continue; }
                    if (dt == null) { miss += s.Entries.Count; continue; }
                    var f = dt.GetField(s.Field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null) { miss += s.Entries.Count; continue; }
                    var vt = f.FieldType.GetGenericArguments()[1];
                    object dict = f.GetValue(null);
                    if (dict == null) { dict = Activator.CreateInstance(f.FieldType); f.SetValue(null, dict); }
                    var d = dict as IDictionary;
                    if (d == null) { miss += s.Entries.Count; continue; }
                    if (index == null)
                    {
                        index = new Dictionary<string, UnityEngine.Object>();
                        foreach (var tr in UnityEngine.Object.FindObjectsOfType<Transform>())
                        {
                            if (tr == null) continue;
                            var p = PathOf(tr);
                            if (p != null && !index.ContainsKey(p)) index[p] = tr;
                        }
                    }
                    var byTypePos = new Dictionary<string, Component>();
                    foreach (var e in s.Entries)
                    {
                        UnityEngine.Object target;
                        if (!index.TryGetValue(e.KeyPath, out target) || target == null)
                        {
                            // 同名对象的路径会撞（ArrowTower(Clone) 有十几座），按 类型+位置 认回来
                            target = FindByTypePos(e.KeyType, e.KeyX, e.KeyY);
                            if (target == null) { miss++; continue; }
                        }
                        var val = BuildValue(vt, e.Values);
                        if (val == null) { miss++; continue; }
                        try { d[target] = val; ok++; } catch { miss++; }
                    }
                }
                catch (Exception ex) { ModLog.W("[mod字典] 回填失败 " + s.DeclaringType + "." + s.Field + ": " + ex.Message); }
            }
            ModLog.I("[mod字典] 回填 成功=" + ok + " 缺=" + miss + "（键是场景对象的静态字典）");
        }

        /// <summary>按 组件短名 + 坐标（容差 0.6 格）在场上找一个对象。塔/敌读档后是新实例，位置不变。</summary>
        static UnityEngine.Object FindByTypePos(string typeName, float x, float y)
        {
            float best = 0.6f;
            UnityEngine.Object found = null;
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Component>())
            {
                if (c == null) continue;
                if (c.GetType().Name != typeName) continue;
                var p = c.transform.position;
                float d = Mathf.Max(Mathf.Abs(p.x - x), Mathf.Abs(p.y - y));
                if (d < best) { best = d; found = c; }
            }
            return found;
        }

        static Type AccessTools_Type(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] ts;
                try { ts = asm.GetTypes(); } catch { continue; }
                foreach (var t in ts) if (t.FullName == fullName) return t;
            }
            return null;
        }
    }
}
