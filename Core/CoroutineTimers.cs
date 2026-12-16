using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 协程续跑。一档：停在 WaitForSeconds 上的单层协程；二档：把整条嵌套链
    /// （yield return 另一个 IEnumerator）也记下来，读档后从原来的位置接着跑。
    ///
    /// 依据：C# 迭代器编译出来就是普通对象，&lt;&gt;1__state 表示停在第几个 yield，
    /// 其余字段是宿主、参数和捕获到的局部量。所以整条链可以被描述、被重建、被接着驱动。
    ///
    /// 仍然不接管的：async/await 状态机（不是迭代器，靠 SynchronizationContext 恢复，
    /// 没有可重建的"停在哪个 await"）、以及捕获了集合/委托/自定义对象的层
    /// （字段复制不了就整条链放弃，宁可明确不接管，也不还原出一条行为错的协程）。
    /// </summary>
    internal static class CoroutineTimers
    {
        internal class Entry
        {
            public MonoBehaviour Host;
            public IEnumerator Inner;
            /// <summary>当前嵌套链（[0] 最外层 … [n-1] 正在跑的那层）。</summary>
            public List<IEnumerator> Stack = new List<IEnumerator>();
            public float WaitSeconds;
            public float WaitStart;
        }

        static readonly List<Entry> _live = new List<Entry>();
        internal static List<Entry> Live => _live;
        internal static bool Enabled;
        /// <summary>允许包装本插件自己起的协程（只有驱动里的测试协程会临时打开）。</summary>
        internal static bool AllowOwn;
        internal static int Resumed, ResumeFailed, Captured, Chains, Unsupported;
        static int _wrapLogs;
        static float _resumeAt;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>
        /// 把宿主起的协程接过来自己驱动。
        /// 嵌套 yield 不再交给 Unity（交给它，内层就藏在自己的 Coroutine 里，状态读不到），
        /// 而是压进栈里自己 MoveNext：语义等价（内层跑完才回到外层），但整条链都可见。
        /// </summary>
        internal static IEnumerator Track(MonoBehaviour host, IEnumerator inner)
        {
            var e = new Entry { Host = host, Inner = inner };
            if (_wrapLogs < 8)
            {
                _wrapLogs++;
                ModLog.I("[Cor] 包住 " + (host == null ? "null" : host.GetType().Name) + " -> " + inner.GetType().Name);
            }
            _live.Add(e);
            var stack = new List<IEnumerator> { inner };
            try
            {
                while (stack.Count > 0)
                {
                    var top = stack[stack.Count - 1];
                    bool moved;
                    try { moved = top.MoveNext(); }
                    catch (Exception ex)
                    {
                        ModLog.W("[Cor] 协程抛异常（已放行继续） " + top.GetType().Name + ": " + ex.GetType().Name + " " + ex.Message);
                        break;
                    }
                    if (!moved) { stack.RemoveAt(stack.Count - 1); continue; }

                    var cur = top.Current;
                    if (cur is IEnumerator nested)
                    {
                        stack.Add(nested);
                        continue;
                    }

                    e.Stack.Clear();
                    e.Stack.AddRange(stack);
                    e.WaitSeconds = cur is WaitForSeconds w ? ReflectionCache.GetWaitSeconds(w) : 0f;
                    e.WaitStart = Time.time;
                    yield return cur;
                }
            }
            finally { _live.Remove(e); }
        }

        const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        // 静态方法必须带上 Static，否则 GetMethods(All) 里根本没有它们 ——
        // 之前"静态方法委托绑不上"就是因为这个（同名同参=0）。
        const BindingFlags AllStatic = All | BindingFlags.Static;

        // ---------- 存 ----------

        internal static List<CoroutineState> Capture()
        {
            var list = new List<CoroutineState>();
            Captured = 0; Chains = 0; Unsupported = 0;
            foreach (var e in _live)
            {
                if (e.Host == null) continue;
                // 只接管塔/敌这类"我们自己重建的实体"；管理器上的协程由关卡重载自己重启。
                if (!(e.Host is Tower) && !(e.Host is Enemy)) continue;

                var frames = e.Stack.Count > 0
                    ? e.Stack
                    : (e.Inner != null ? new List<IEnumerator> { e.Inner } : null);
                if (frames == null || frames.Count == 0) continue;

                bool waiting = e.WaitSeconds > 0.001f;
                if (!waiting && frames.Count < 2) continue;      // 既不在等计时、也没有嵌套：没什么可接的
                if (!ObjectRegistry.TryGetId(e.Host, out int hostId)) continue;

                var cs = new CoroutineState
                {
                    HostId = hostId,
                    WaitRemaining = Mathf.Max(0f, e.WaitSeconds - (Time.time - e.WaitStart)),
                };

                bool ok = true;
                foreach (var it in frames)
                {
                    var fr = CaptureFrame(it);
                    if (fr == null) { ok = false; break; }
                    cs.Stack.Add(fr);
                }
                if (!ok) { Unsupported++; continue; }

                // 旧字段填最内层，日志/旧档读起来不变
                var deepest = cs.Stack[cs.Stack.Count - 1];
                cs.TypeName = deepest.TypeName;
                cs.State = deepest.State;
                cs.Fields = deepest.Fields;

                list.Add(cs);
                Captured++;
                if (cs.Stack.Count > 1) Chains++;
            }
            return list;
        }

        static CoroutineFrame CaptureFrame(IEnumerator it)
        {
            if (it == null) return null;
            var t = it.GetType();
            var stateF = t.GetField("<>1__state", All);
            if (stateF == null) return null;                       // 不是编译器生成的迭代器（例如 mod 手写的）
            var fr = new CoroutineFrame { TypeName = t.AssemblyQualifiedName, State = (int)stateF.GetValue(it) };

            int budget = MaxNodes;
            var seen = new Seen();
            foreach (var f in t.GetFields(All))
            {
                if (f.Name == "<>1__state" || f.Name == "<>2__current") continue;   // 这两个单独处理
                object v;
                try { v = f.GetValue(it); } catch { return null; }
                var cf = CaptureValue(f.Name, v, f.FieldType, 0, ref budget, seen);
                if (cf == null) return null;                       // 有一格存不下来，整条链就不接管
                fr.Fields.Add(cf);
            }
            return fr;
        }

        // ---------- 读 ----------

        internal static void Resume(List<CoroutineState> states)
        {
            Resumed = 0; ResumeFailed = 0;
            _resumeAt = Time.realtimeSinceStartup;
            if (!Enabled) return;
            if (states == null || states.Count == 0) return;

            foreach (var cs in states)
            {
                try
                {
                    var host = ObjectRegistry.Resolve(cs.HostId) as MonoBehaviour;
                    if (host == null) { ResumeFailed++; continue; }

                    var frames = (cs.Stack != null && cs.Stack.Count > 0)
                        ? cs.Stack
                        : new List<CoroutineFrame> { new CoroutineFrame { TypeName = cs.TypeName, State = cs.State, Fields = cs.Fields } };

                    var chain = new List<IEnumerator>();
                    bool ok = true;
                    foreach (var fr in frames)
                    {
                        var inst = Build(fr);
                        if (inst == null) { ok = false; break; }
                        chain.Add(inst);
                    }
                    if (!ok) { ResumeFailed++; if (ResumeFailed <= 4) ModLog.W("[Cor] 构建失败 " + frames[frames.Count - 1].TypeName + " : " + BadReason); continue; }

                    // 宿主用插件自己：塔/敌在揭幕对账里可能被销毁重建，挂在它们身上会连协程一起被杀。
                    // 链里每层的宿主字段（<>4__this）已按对象注册表还原成那座塔，逻辑照样打在正确对象上。
                    Plugin.Instance.StartCoroutine(DriveChain(chain, cs.WaitRemaining));
                    if (Resumed < 5)
                        ModLog.I("[Cor] 续跑 深=" + chain.Count + " " + chain[chain.Count - 1].GetType().Name
                            + " 剩余等待=" + cs.WaitRemaining.ToString("0.00") + " 秒");
                    Resumed++;
                }
                catch (Exception e)
                {
                    ResumeFailed++;
                    if (ResumeFailed <= 3) ModLog.W("[Cor] 续跑失败 " + cs.TypeName + ": " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        internal static string BadReason;

        static IEnumerator Build(CoroutineFrame fr)
        {
            if (fr == null || string.IsNullOrEmpty(fr.TypeName)) return null;
            var t = Type.GetType(fr.TypeName, false);
            if (t == null) return null;

            var built = new Dictionary<int, object>();
            object inst = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
            foreach (var cf in fr.Fields)
            {
                var f = t.GetField(cf.Name, All);
                if (f == null) { BadReason = fr.TypeName + " 缺字段 " + cf.Name; return null; }
                object v = BuildValue(cf, f.FieldType, built);
                if (v == null && cf.Kind != "null") { if (string.IsNullOrEmpty(BadReason)) BadReason = fr.TypeName + " 字段 " + cf.Name + "(" + cf.Kind + ") 建不出来"; return null; }
                f.SetValue(inst, v);
            }
            t.GetField("<>1__state", All)?.SetValue(inst, fr.State);
            return inst as IEnumerator;
        }

        // ---------- 字段树：把"值"递归存成节点，读档时递归重建 ----------
        //
        // 迭代器里跨 yield 活着的局部量，编译器都提升成状态机字段。字段值的类型五花八门
        // （List / Dictionary / mod 自定义的 struct、class），所以这里按"值树"存：
        //   prim / null / obj(注册表) / vec2 / vec3 / list / dict / node(自定义类或结构)
        // 两条硬规矩：深度与节点数都有上限；遇到委托、Type、未登记的 UnityEngine.Object
        // 立刻放弃整条链 —— 宁可这次不还原，也不还原出一条行为错掉的协程。

        const int MaxDepth = 4;
        const int MaxNodes = 400;

        /// <summary>按引用比较，用来在"已经存过这个对象"时改写成一个 ref 节点。</summary>
        sealed class RefEq : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }

        sealed class Seen
        {
            public readonly Dictionary<object, int> Map = new Dictionary<object, int>(new RefEq());
            public int Next = 1;
        }

        static CorField CaptureValue(string name, object v, Type declared, int depth, ref int budget, Seen seen)
        {
            if (budget-- <= 0) return null;
            if (v == null) return new CorField { Name = name, Kind = "null" };

            if (v is UnityEngine.Object uo)
            {
                if (!ObjectRegistry.TryGetId(uo, out int id)) return null;   // 指向未登记的物体：认不回来
                return new CorField { Name = name, Kind = "obj", ObjId = id };
            }

            var t = v.GetType();
            if (t.IsPrimitive || t.IsEnum || v is string || v is decimal)
                return new CorField { Name = name, Kind = "prim", TypeName = t.AssemblyQualifiedName, Text = PrimText(v) };
            if (v is Vector2 v2)
                return new CorField { Name = name, Kind = "vec2", Text = v2.x.ToString("R", Inv) + "," + v2.y.ToString("R", Inv) };
            if (v is Vector3 v3)
                return new CorField { Name = name, Kind = "vec3", Text = v3.x.ToString("R", Inv) + "," + v3.y.ToString("R", Inv) + "," + v3.z.ToString("R", Inv) };

            if (depth >= MaxDepth) return null;
            if (v is Delegate del) return CaptureDelegate(name, del, depth, ref budget, seen);
            if (t == typeof(Type)) return null;

            // 同一个对象被两处引用（甚至自己指自己）时，只存一份，后面用 ref 节点指回来 ——
            // 否则读档后会变成两份互不相干的副本，环还会把递归撑爆。
            if (!t.IsValueType && seen.Map.TryGetValue(v, out int existing))
                return new CorField { Name = name, Kind = "ref", Text = existing.ToString() };

            var node = new CorField { Name = name, TypeName = t.AssemblyQualifiedName };
            if (!t.IsValueType)
            {
                int myId = seen.Next++;
                seen.Map[v] = myId;
                node.Text = myId.ToString();
            }

            if (v is IDictionary dict)
            {
                node.Kind = "dict";
                foreach (DictionaryEntry kv in dict)
                {
                    var kn = CaptureValue("k", kv.Key, null, depth + 1, ref budget, seen);
                    var vn = CaptureValue("v", kv.Value, null, depth + 1, ref budget, seen);
                    if (kn == null || vn == null) return null;
                    node.Children.Add(kn);
                    node.Children.Add(vn);
                }
                return node;
            }

            if (v is IList list)
            {
                node.Kind = "list";
                for (int i = 0; i < list.Count; i++)
                {
                    var item = CaptureValue(i.ToString(), list[i], null, depth + 1, ref budget, seen);
                    if (item == null) return null;
                    node.Children.Add(item);
                }
                return node;
            }

            // 自定义 class / struct：逐字段递归。Unity 侧的单例、MonoBehaviour 走不到这里
            // （它们是 UnityEngine.Object，上面已经按注册表引用处理）。
            node.Kind = "node";
            foreach (var f in t.GetFields(All))
            {
                if (f.IsStatic) continue;
                object fv;
                try { fv = f.GetValue(v); } catch { return null; }
                var child = CaptureValue(f.Name, fv, f.FieldType, depth + 1, ref budget, seen);
                if (child == null) return null;
                node.Children.Add(child);
            }
            return node;
        }

        /// <summary>
        /// 委托：存"绑到哪一个方法"和"绑到哪个对象"。
        /// 闭包（lambda）编译出来就是 一个 DisplayClass 实例 + 一个指向它某个方法的方法指针，
        /// 所以这条路能走通：闭包对象走字段树，重建时按方法名重新绑到还原出来的那个实例上。
        /// 存不了的：方法在动态程序集里找不到、泛型方法、开放委托（target 为空的实例方法）。
        /// </summary>
        static CorField CaptureDelegate(string name, Delegate del, int depth, ref int budget, Seen seen)
        {
            var list = del.GetInvocationList();
            if (list.Length > 1)
            {
                var multi = new CorField { Name = name, Kind = "delegateList", TypeName = del.GetType().AssemblyQualifiedName };
                foreach (var one in list)
                {
                    var part = CaptureDelegate("p", one, depth + 1, ref budget, seen);
                    if (part == null) return null;
                    multi.Children.Add(part);
                }
                return multi;
            }

            var m = del.Method;
            if (m == null || m.DeclaringType == null) return null;
            if (m.IsGenericMethodDefinition) return null;

            var cf = new CorField
            {
                Name = name,
                Kind = "delegate",
                TypeName = del.GetType().AssemblyQualifiedName,
                Text = Descriptor(m),
            };
            if (del.Target != null)
            {
                var tgt = CaptureValue("t", del.Target, null, depth + 1, ref budget, seen);
                if (tgt == null) return null;
                cf.Children.Add(tgt);
            }
            return cf;
        }

        static string Descriptor(MethodInfo m)
        {
            var ps = m.GetParameters();
            var sb = new System.Text.StringBuilder();
            sb.Append(m.DeclaringType.AssemblyQualifiedName).Append('|').Append(m.Name).Append('|').Append(ps.Length);
            foreach (var p in ps) sb.Append('|').Append(p.ParameterType.AssemblyQualifiedName);
            return sb.ToString();
        }

        internal static string ResolveWhy;

        internal static MethodInfo ResolveMethodDebug(string d) { return ResolveMethod(d); }

        static MethodInfo ResolveMethod(string descriptor)
        {
            ResolveWhy = "";
            var parts = (descriptor ?? "").Split('|');
            if (parts.Length < 3) return null;
            var t = Type.GetType(parts[0], false);
            if (t == null)
            {
                ResolveWhy = "Type.GetType 失败: " + parts[0];
                var plain = descriptor.Split('|')[0].Split(',')[0];
                ResolveWhy += " | 只给名字: " + (Type.GetType(plain, false) != null);
                return null;
            }
            int argc = int.Parse(parts[2], Inv);
            var paramTypes = new Type[argc];
            for (int i = 0; i < argc; i++)
            {
                var pt = Type.GetType(parts[3 + i], false);
                if (pt == null) { ResolveWhy = "参数类型解析失败: " + parts[3 + i]; return null; }
                paramTypes[i] = pt;
            }
            var exact = t.GetMethod(parts[1], AllStatic, null, paramTypes, null);
            if (exact != null) return exact;
            int seen = 0;
            foreach (var m in t.GetMethods(AllStatic))
                if (m.Name == parts[1] && m.GetParameters().Length == argc) { seen++; return m; }
            ResolveWhy = "方法没找到 name=" + parts[1] + " argc=" + argc + " 同名同参=" + seen;
            return null;
        }

        static string PrimText(object v)
        {
            if (v is float f) return f.ToString("R", Inv);
            if (v is double d) return d.ToString("R", Inv);
            if (v is string s) return s;
            if (v is bool b) return b ? "True" : "False";
            var t = v.GetType();
            if (t.IsEnum) return v.ToString();
            return System.Convert.ToString(v, Inv);
        }

        static object BuildValue(CorField cf, Type declared, Dictionary<int, object> built)
        {
            if (cf == null) return null;
            switch (cf.Kind)
            {
                case "null": return null;
                case "delegate":
                    {
                        var dt = Type.GetType(cf.TypeName ?? "", false);
                        var m = ResolveMethod(cf.Text);
                        if (dt == null) { BadReason = "委托类型找不到: " + cf.TypeName; return null; }
                        if (m == null) { BadReason = "委托方法找不到: " + cf.Text; return null; }
                        object target = null;
                        if (cf.Children.Count > 0)
                        {
                            target = BuildValue(cf.Children[0], null, built);
                            if (target == null) return null;
                        }
                        // 绑定按"从宽到窄"试：MethodInfo.CreateDelegate 对 private/静态方法最宽容，
                        // 其次是不抛异常的 Delegate.CreateDelegate，最后才用会抛异常的版本拿原因。
                        string lastErr = null;
                        Delegate made = null;
                        try { made = m.CreateDelegate(dt, target); }
                        catch (Exception e) { lastErr = "CreateDelegate(m) " + e.GetType().Name + ":" + e.Message; }
                        if (made == null)
                        {
                            try { made = Delegate.CreateDelegate(dt, target, m, false); }
                            catch (Exception e) { lastErr = (lastErr ?? "") + " | CD(obj) " + e.GetType().Name + ":" + e.Message; }
                        }
                        if (made == null)
                        {
                            try { made = Delegate.CreateDelegate(dt, m, false); }
                            catch (Exception e) { lastErr = (lastErr ?? "") + " | CD(mt) " + e.GetType().Name + ":" + e.Message; }
                        }
                        if (made == null)
                            BadReason = "绑委托失败 " + m.DeclaringType.Name + "." + m.Name
                                + " 委托类型=" + (dt == null ? "null" : dt.Name)
                                + " target=" + (target == null ? "null" : target.GetType().Name)
                                + " 原因=" + (lastErr ?? "返回 null");
                        return made;
                    }
                case "delegateList":
                    {
                        Delegate combined = null;
                        foreach (var child in cf.Children)
                        {
                            var part = BuildValue(child, null, built) as Delegate;
                            if (part == null) return null;
                            combined = combined == null ? part : Delegate.Combine(combined, part);
                        }
                        return combined;
                    }
                case "ref":
                    {
                        int id;
                        if (int.TryParse(cf.Text, out id) && built.TryGetValue(id, out var shared)) return shared;
                        return null;
                    }
                case "prim":
                    return Convert(cf.Text, declared ?? Type.GetType(cf.TypeName ?? "", false));
                case "obj":
                    return ObjectRegistry.Resolve(cf.ObjId);
                case "vec2": return ParseVec2(cf.Text);
                case "vec3": return ParseVec3(cf.Text);
                case "node":
                    {
                        var t = Type.GetType(cf.TypeName, false);
                        if (t == null) return null;
                        var inst = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
                        Register(built, cf, inst);                  // 先登记：环与共享引用才接得上
                        foreach (var child in cf.Children)
                        {
                            var f = t.GetField(child.Name, All);
                            if (f == null || f.IsStatic) return null;
                            var cv = BuildValue(child, f.FieldType, built);
                            if (cv == null && child.Kind != "null" && child.Kind != "ref") return null;
                            f.SetValue(inst, cv);
                        }
                        return inst;
                    }
                case "list":
                    {
                        var t = Type.GetType(cf.TypeName, false) ?? declared;
                        if (t == null) return null;
                        // 数组：Activator.CreateInstance(Type) 造不出来，要按长度建
                        object inst;
                        if (t.IsArray)
                        {
                            inst = Array.CreateInstance(t.GetElementType(), cf.Children.Count);
                            Register(built, cf, inst);
                            var arr = (Array)inst;
                            for (int i = 0; i < cf.Children.Count; i++)
                            {
                                var cv = BuildValue(cf.Children[i], t.GetElementType(), built);
                                if (cv == null && cf.Children[i].Kind != "null" && cf.Children[i].Kind != "ref") return null;
                                arr.SetValue(cv, i);
                            }
                            return inst;
                        }
                        inst = Activator.CreateInstance(t);
                        Register(built, cf, inst);
                        var il = inst as IList;
                        if (il == null) return null;
                        foreach (var child in cf.Children)
                        {
                            var cv = BuildValue(child, null, built);
                            if (cv == null && child.Kind != "null" && child.Kind != "ref") return null;
                            il.Add(cv);
                        }
                        return inst;
                    }
                case "dict":
                    {
                        var t = Type.GetType(cf.TypeName, false) ?? declared;
                        if (t == null) return null;
                        var inst = Activator.CreateInstance(t);
                        Register(built, cf, inst);
                        var d = inst as IDictionary;
                        if (d == null) return null;
                        for (int i = 0; i + 1 < cf.Children.Count; i += 2)
                        {
                            var k = BuildValue(cf.Children[i], null, built);
                            var val = BuildValue(cf.Children[i + 1], null, built);
                            if (k == null && cf.Children[i].Kind != "null") return null;
                            d[k] = val;
                        }
                        return inst;
                    }
                default: return null;
            }
        }

        /// <summary>
        /// 驱动重建出来的嵌套链：先把最内层没等完的时间等掉，再从内往外一层层 MoveNext。
        /// 不能先动外层 —— 外层停在"等内层"那一格，只有内层跑完它才该继续。
        /// </summary>
        static IEnumerator DriveChain(List<IEnumerator> chain, float wait)
        {
            ModLog.I("[Cor] 续跑开始 深=" + chain.Count + " 剩余=" + wait.ToString("0.00")
                + " 时间=" + Time.realtimeSinceStartup.ToString("0.00"));
            if (wait > 0.001f) yield return new WaitForSeconds(wait);

            int steps = 0;
            while (chain.Count > 0)
            {
                var top = chain[chain.Count - 1];
                bool moved;
                try { moved = top.MoveNext(); }
                catch (Exception e)
                {
                    ModLog.W("[Cor] 续跑中抛异常: " + e.GetType().Name + " " + e.Message);
                    break;
                }
                if (!moved) { chain.RemoveAt(chain.Count - 1); continue; }

                var cur = top.Current;
                if (cur is IEnumerator nested) { chain.Add(nested); continue; }

                steps++;
                if (steps <= 4)
                    ModLog.I("[Cor] 续跑 yield#" + steps + " 深=" + chain.Count + " -> "
                        + (cur == null ? "null" : cur.GetType().Name));
                yield return cur;
            }
            ModLog.I("[Cor] 续跑结束 步=" + steps + " 时间=" + Time.realtimeSinceStartup.ToString("0.00"));
        }

        static void Register(Dictionary<int, object> built, CorField cf, object inst)
        {
            int id;
            if (inst != null && !string.IsNullOrEmpty(cf.Text) && int.TryParse(cf.Text, out id)) built[id] = inst;
        }

        static Vector2 ParseVec2(string text)
        {
            var p = (text ?? "").Split(',');
            if (p.Length != 2) return Vector2.zero;
            return new Vector2(float.Parse(p[0], Inv), float.Parse(p[1], Inv));
        }

        static Vector3 ParseVec3(string text)
        {
            var p = (text ?? "").Split(',');
            if (p.Length != 3) return Vector3.zero;
            return new Vector3(float.Parse(p[0], Inv), float.Parse(p[1], Inv), float.Parse(p[2], Inv));
        }

        static object Convert(string text, Type t)
        {
            try
            {
                if (t == typeof(float)) return float.Parse(text, Inv);
                if (t == typeof(int)) return int.Parse(text, Inv);
                if (t == typeof(bool)) return text == "True";
                if (t.IsEnum) return Enum.Parse(t, text);
                return System.Convert.ChangeType(text, t, Inv);
            }
            catch { return null; }
        }

        internal static string Diag => "协程 捕获=" + Captured + "（嵌套链=" + Chains + " 不支持=" + Unsupported + "）"
            + " 续跑=" + Resumed + " 失败=" + ResumeFailed
            + " 续跑时刻=" + _resumeAt.ToString("0.00");
    }

    /// <summary>把所有 StartCoroutine 包一层计时跟踪；塔的攻击协程由 CoroutineTrackerPatch 负责，这里让开。</summary>
    [HarmonyPatch]
    internal static class CoroutineTimerPatch
    {
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), new[] { typeof(IEnumerator) })]
        [HarmonyPrefix]
        static bool Prefix(MonoBehaviour __instance, IEnumerator routine, ref Coroutine __result)
        {
            if (!CoroutineTimers.Enabled || __instance == null || routine == null) return true;
            // 只包塔/敌身上的协程。包管理器（GameManager/CoroutineManager）的加载/卸载协程会改动
            // 引擎侧的执行时机，实测在装了某个第三方 mod 的实例里直接把游戏带崩。我们本来也只接管塔/敌。
            if (!(__instance is Tower) && !(__instance is Enemy)) return true;
            var rt = routine.GetType();
            // 自己的协程一律不包：揭幕/读档这些流程协程被包一层之后，任何异常都会被包装层吞掉，
            // 表现是"还原到一半静默停住"（实测：塔对账不再执行，场上多出塔来）。
            if (rt.Assembly == typeof(CoroutineTimers).Assembly && !CoroutineTimers.AllowOwn) return true;
            var tn = rt.Name;
            if (tn.Contains("Attack")) return true;          // 交给已有的 CoroutineTrackerPatch
            if (tn.Contains("Track") || tn.Contains("Shim") || tn.Contains("DriveChain")) return true;   // 不要包自己
            __result = __instance.StartCoroutine(CoroutineTimers.Track(__instance, routine));
            return false;
        }
    }
}
