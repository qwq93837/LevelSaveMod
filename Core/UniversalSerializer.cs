using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public enum VKind { Null, Prim, String, Enum, UnityStruct, List, Dict, Complex, ObjectRef, UnityRef, Skip }

    [Serializable]
    public class ValueSnap
    {
        public VKind Kind;
        public string TypeName;       // 完整类型名（含程序集）
        public string Prim;
        public float[] Floats;        // UnityStruct 用
        public string UnityRefName;   // Unity 对象引用的名字（旧档只有这个）
        /// <summary>稳定身份键（asset+类型+语义ID+名字）。有它就先用它，没有才退回 UnityRefName。</summary>
        public string UnityRefKey;
        /// <summary>ScriptableObject 这类"运行期造出来、没有资产可回找"的引用：把字段整份拷进来，读档时按字段重建实例。
        /// 塔数据 / 敌人数据常常是 mod 在运行期 CreateInstance 出来的，光有名字与键根本找不回来。</summary>
        public ValueSnap Inline;
        /// <summary>捕获时源对象的 instanceID —— 只在同一次存档内用于"多个字段指向同一个对象"的去重。</summary>
        public int SrcId;
        /// <summary>语义指纹（只取顶层字符串字段）。用来判断"按名字找回来的那个对象到底是不是同一个"：
        /// 名字相同但指纹不同 ⇒ 那是同名的运行期克隆（mod 很爱这么干），名字不足以证明身份。</summary>
        public string IdentityHash;
        public int RefId;             // ObjectRef 用：已跟踪场景对象的 ID
        public string RefTypeHint;    // ObjectRef 用：类型提示，用于校验
        public List<ValueSnap> Items = new();
        public List<string> Names = new();  // Complex / Dict 键名
    }

    public static class UniversalSerializer
    {
        // ============ 捕获 ============

        public static ValueSnap Capture(object obj)
        {
            if (obj == null) return new ValueSnap { Kind = VKind.Null };
            var t = obj.GetType();
            return CaptureInternal(obj, t);
        }

        /// <summary>把 GameObject 身上的组件当"纯字段容器"拍下来（不走 UnityRef 分支）。</summary>
        public static ValueSnap CaptureFields(object component)
        {
            if (component == null) return new ValueSnap { Kind = VKind.Null };
            return CaptureComplex(component, component.GetType());
        }

        static ValueSnap CaptureInternal(object obj, Type t)
        {
            // Unity 对象引用
            if (typeof(UnityEngine.Object).IsAssignableFrom(t))
            {
                var uo = obj as UnityEngine.Object;

                // 优先尝试 ID 绑定（已跟踪的场景对象）
                if (uo != null && ObjectRegistry.TryGetId(uo, out int refId))
                {
                    return new ValueSnap
                    {
                        Kind = VKind.ObjectRef,
                        TypeName = t.FullName,
                        RefId = refId,
                        RefTypeHint = t.Name,
                    };
                }

                // 未跟踪：prefab / ScriptableObject / 未注册的场景对象
                var vsRef = new ValueSnap
                {
                    Kind = VKind.UnityRef,
                    TypeName = t.FullName,
                    UnityRefName = uo != null ? uo.name : null,
                    UnityRefKey = uo != null ? StableId.OfLocal(uo) : null,
                };

                // ScriptableObject（塔数据 / 敌人数据 / 关卡数据）常常是 mod 运行期 CreateInstance 出来的：
                // 没有任何资产可回找 ⇒ 必须把字段内容一起存，否则读档只能拿到 null，塔就废了。
                if (uo is ScriptableObject)
                {
                    try
                    {
                        vsRef.SrcId = OrdinalOf(uo.GetInstanceID());
                        vsRef.Inline = CaptureFields(uo);
                        vsRef.IdentityHash = IdentityHashOf(vsRef.Inline);
                    }
                    catch { }
                }
                return vsRef;
            }

            // 委托 / 协程 / 事件 → 跳过
            if (typeof(Delegate).IsAssignableFrom(t)) return new ValueSnap { Kind = VKind.Skip };
            if (typeof(IEnumerator).IsAssignableFrom(t) && t != typeof(string)) return new ValueSnap { Kind = VKind.Skip };

            // 基础类型
            if (t.IsPrimitive)
                return new ValueSnap { Kind = VKind.Prim, TypeName = t.FullName, Prim = obj.ToString() };

            // string
            if (t == typeof(string))
                return new ValueSnap { Kind = VKind.String, Prim = (string)obj };

            // enum
            if (t.IsEnum)
                return new ValueSnap { Kind = VKind.Enum, TypeName = t.FullName, Prim = ((int)Convert.ToInt64(obj)).ToString() };

            // decimal
            if (t == typeof(decimal))
                return new ValueSnap { Kind = VKind.Prim, TypeName = t.FullName, Prim = ((decimal)obj).ToString(System.Globalization.CultureInfo.InvariantCulture) };

            // Unity struct
            if (TryCaptureStruct(obj, t, out var vs)) return vs;

            // List / Array
            if (obj is IList list)
            {
                var snap = new ValueSnap { Kind = VKind.List, TypeName = t.FullName };
                foreach (var item in list)
                    snap.Items.Add(Capture(item));
                return snap;
            }

            // Dictionary
            if (obj is IDictionary dict)
            {
                var snap = new ValueSnap { Kind = VKind.Dict, TypeName = t.FullName };
                foreach (DictionaryEntry e in dict)
                {
                    snap.Names.Add(e.Key?.ToString() ?? "");
                    snap.Items.Add(Capture(e.Value));
                }
                return snap;
            }

            // 复杂对象
            return CaptureComplex(obj, t);
        }

        static ValueSnap CaptureComplex(object obj, Type t)
        {
            var snap = new ValueSnap { Kind = VKind.Complex, TypeName = t.FullName };
            foreach (var f in GetAllInstanceFields(t))
            {
                if (f.IsStatic) continue;
                if (f.IsNotSerialized) continue;

                object val;
                try { val = f.GetValue(obj); }
                catch { continue; }

                snap.Names.Add(f.Name);
                snap.Items.Add(Capture(val));
            }
            return snap;
        }

        static bool TryCaptureStruct(object obj, Type t, out ValueSnap snap)
        {
            snap = null;
            float[] f = null;

            if (t == typeof(Vector2)) { var v = (Vector2)obj; f = new[] { v.x, v.y }; }
            else if (t == typeof(Vector3)) { var v = (Vector3)obj; f = new[] { v.x, v.y, v.z }; }
            else if (t == typeof(Vector4)) { var v = (Vector4)obj; f = new[] { v.x, v.y, v.z, v.w }; }
            else if (t == typeof(Quaternion)) { var v = (Quaternion)obj; f = new[] { v.x, v.y, v.z, v.w }; }
            else if (t == typeof(Color)) { var v = (Color)obj; f = new[] { v.r, v.g, v.b, v.a }; }
            else if (t == typeof(Vector2Int)) { var v = (Vector2Int)obj; f = new[] { (float)v.x, v.y }; }
            else if (t == typeof(Vector3Int)) { var v = (Vector3Int)obj; f = new[] { (float)v.x, v.y, v.z }; }
            else if (t == typeof(Rect)) { var v = (Rect)obj; f = new[] { v.x, v.y, v.width, v.height }; }
            else if (t == typeof(Bounds)) { var v = (Bounds)obj; f = new[] { v.center.x, v.center.y, v.center.z, v.size.x, v.size.y, v.size.z }; }
            else if (t == typeof(LayerMask)) { var v = (LayerMask)obj; f = new[] { (float)v.value }; }

            if (f == null) return false;

            snap = new ValueSnap { Kind = VKind.UnityStruct, TypeName = t.FullName, Floats = f };
            return true;
        }

        static List<FieldInfo> GetAllInstanceFields(Type t)
        {
            var result = new List<FieldInfo>();
            while (t != null && t != typeof(object))
            {
                // 到 UnityEngine 的基类就停：Object.m_CachedPtr / m_InstanceID 是原生对象的句柄，
                // 把它们写回去会让"重建出来的对象"指向旧对象的原生内存，表现为字段全部读错。
                var asmName = t.Assembly.GetName().Name ?? "";
                if (asmName.StartsWith("UnityEngine") || asmName.StartsWith("Unity.")) break;

                result.AddRange(t.GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
                t = t.BaseType;
            }
            return result;
        }

        // ============ 恢复 ============

        /// <summary>把 snap 的值写回 target 的字段（递归）。</summary>
        public static void Restore(object target, ValueSnap snap)
        {
            if (target == null || snap == null) return;
            RestoreInternal(target, snap, target.GetType());
        }

        /// <summary>用 snap 创建一个新对象（用于 List / Complex 元素）。</summary>
        public static object CreateFromSnap(ValueSnap snap, Type expectedType)
        {
            if (snap == null) return null;
            var t = ResolveType(snap.TypeName) ?? expectedType;
            if (t == null) return null;

            switch (snap.Kind)
            {
                case VKind.Null:
                case VKind.Skip:
                    return null;

                case VKind.UnityRef:
                    return ResolveUnityRefFull(ResolveType(snap.TypeName), snap.UnityRefName, snap.UnityRefKey, snap.Inline, snap.SrcId);

                case VKind.Prim:
                    return ConvertPrim(snap.Prim, t);

                case VKind.String:
                    return snap.Prim;

                case VKind.Enum:
                    return Enum.ToObject(t, int.Parse(snap.Prim));

                case VKind.UnityStruct:
                    return RestoreStruct(snap, t);

                case VKind.List:
                {
                    var elemType = t.IsArray ? t.GetElementType()
                                 : t.IsGenericType ? t.GetGenericArguments()[0]
                                 : typeof(object);
                    var list = (IList)Activator.CreateInstance(
                        t.IsArray ? typeof(List<>).MakeGenericType(elemType) : t);
                    foreach (var item in snap.Items)
                        list.Add(CreateFromSnap(item, elemType));
                    if (t.IsArray)
                    {
                        var arr = Array.CreateInstance(elemType, list.Count);
                        list.CopyTo(arr, 0);
                        return arr;
                    }
                    return list;
                }

                case VKind.Dict:
                {
                    if (!t.IsGenericType) return null;
                    var args = t.GetGenericArguments();
                    var keyType = args[0];
                    var valType = args[1];
                    var dict = (IDictionary)Activator.CreateInstance(t);
                    for (int i = 0; i < snap.Items.Count; i++)
                    {
                        var k = ConvertPrim(snap.Names[i], keyType);
                        var v = CreateFromSnap(snap.Items[i], valType);
                        if (k != null) dict[k] = v;
                    }
                    return dict;
                }

                case VKind.ObjectRef:
                {
                    var expected = ResolveType(snap.TypeName) ?? expectedType;
                    var resolved = ObjectRegistry.Resolve(snap.RefId, expected);
                    if (resolved == null) return null;

                    if (expected != null && !expected.IsInstanceOfType(resolved))
                    {
                        ModLog.W($"[ObjectRef] 引用类型不匹配: 期望 {expected.Name}, 得到 {resolved.GetType().Name}");
                        return null;
                    }
                    return resolved;
                }

                case VKind.Complex:
                {
                    object instance;
                    try { instance = Activator.CreateInstance(t); }
                    catch
                    {
                        try { instance = Activator.CreateInstance(t, nonPublic: true); }
                        catch
                        {
                            // 游戏里很多运行时小类只有带参构造（例如 CurrentTowerState(stateData, time)）。
                            // 拿不到实例就会在 List 里留 null，游戏下一帧 ldfld 立刻空引用
                            // —— Tower.UpdateTowerState 的每帧 NRE 就是这么来的。
                            try { instance = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t); }
                            catch { return null; }
                        }
                    }

                    var fieldMap = new Dictionary<string, FieldInfo>();
                    foreach (var f in GetAllInstanceFields(t))
                        if (!f.IsInitOnly) fieldMap[f.Name] = f;

                    for (int i = 0; i < snap.Names.Count; i++)
                    {
                        if (!fieldMap.TryGetValue(snap.Names[i], out var f)) continue;
                        try
                        {
                            var v = CreateFromSnap(snap.Items[i], f.FieldType);
                            f.SetValue(instance, v);
                        }
                        catch { }
                    }
                    return instance;
                }
            }
            return null;
        }

        static void RestoreInternal(object target, ValueSnap snap, Type t)
        {
            if (snap.Kind != VKind.Complex) return;

            var fieldMap = new Dictionary<string, FieldInfo>();
            foreach (var f in GetAllInstanceFields(t))
                if (!f.IsInitOnly) fieldMap[f.Name] = f;

            for (int i = 0; i < snap.Names.Count; i++)
            {
                if (!fieldMap.TryGetValue(snap.Names[i], out var f)) continue;

                var vs = snap.Items[i];

                if (vs.Kind == VKind.Skip) continue;

                object v;
                try
                {
                    // UnityRef 里绝大多数是"本物体身上的组件"（rigidbody2D / spriteRenderer /
                    // trailRenderer / circleCollider2D …），它们没有进 ObjectRegistry，只能靠名字回找。
                    // 但同一预制体的克隆**同名**（都是 Square(Clone)），按名字全局查会把 25 个敌人的
                    // rigidbody2D 全指向同一个刚体 ⇒ 只有 1~2 个在动、其余速度恒为 0；子弹的
                    // trailRenderer 同理 ⇒ 没有拖尾；塔的缓存组件错位 ⇒ 每帧空引用。
                    // ⇒ 组件/游戏对象引用一律先在本物体层级里就地绑定，只有绑不到才退到资产回找。
                    v = vs.Kind == VKind.UnityRef
                        ? (RebindLocalRef(target, ResolveType(vs.TypeName) ?? f.FieldType, vs.UnityRefName)
                           ?? ResolveUnityRefFull(ResolveType(vs.TypeName), vs.UnityRefName, vs.UnityRefKey, vs.Inline, vs.SrcId))
                        : CreateFromSnap(vs, f.FieldType);
                }
                catch { continue; }

                // 引用类型字段绝不写 null：新建实例上由引擎/游戏初始化好的东西
                // （列表、状态、prefab 引用）一旦被抹成 null 就是每帧空引用。
                if (v == null && !f.FieldType.IsValueType) continue;

                try { f.SetValue(target, v); }
                catch { }
            }
        }

        // ============ 本地层级重绑 ============

        /// <summary>
        /// 目标自身是组件时，把"本物体 / 子物体 / 父物体上"的那个组件就地取回来。
        /// 这是 UnityRef 的正确身份来源：同一预制体的克隆名字完全相同，全局按名字查必然串号。
        /// GameObject / Transform 不做兜底绑定（那样会把"预制体引用"变成"自己"），只认同名。
        /// </summary>
        static UnityEngine.Object RebindLocalRef(object target, Type t, string objName)
        {
            if (t == null) return null;
            var comp = target as Component;
            if (comp == null) return null;
            var go = comp.gameObject;
            if (go == null) return null;

            try
            {
                // 层级内同名优先（子物体 / 父物体上的同名物体）
                if (!string.IsNullOrEmpty(objName) && objName != go.name)
                {
                    foreach (var c in go.GetComponentsInChildren(t, true))
                        if (c != null && c.gameObject.name == objName) return c;
                    foreach (var c in go.GetComponentsInParent(t, true))
                        if (c != null && c.gameObject.name == objName) return c;
                }

                // GameObject / Transform 引用只认同名，绝不回落到"自己"
                if (t == typeof(GameObject) || t == typeof(Transform))
                    return objName == go.name ? go : null;

                if (!typeof(Component).IsAssignableFrom(t)) return null;

                // 本物体上：rigidbody2D / spriteRenderer / collider / trailRenderer 的正确身份
                var own = go.GetComponent(t);
                if (own != null) return own;

                var child = go.GetComponentInChildren(t, true);
                if (child != null) return child;

                return go.GetComponentInParent(t);
            }
            catch { }
            return null;
        }

        // ============ Unity 引用回找 ============

        static readonly Dictionary<string, UnityEngine.Object> _unityRefCache = new();
        static readonly Dictionary<string, bool> _unityRefMissed = new();

        /// <summary>
        /// 按"类型 + 资源名"把预制体 / ScriptableObject 找回来。找不到返回 null。
        /// 有稳定身份键（stableKey）时先用它：键 = asset+类型+语义ID+名字，
        /// 不再依赖"全场景同名"这种会串号的口径（见 _工作台 MOKON-GUI适配手法.md 第 4 节）。
        /// </summary>
        public static UnityEngine.Object ResolveUnityRef(Type t, string objName, string stableKey = null)
        {
            // 稳定键优先：命中的对象必须是期望类型，否则当作没命中（继续走老路）
            if (!string.IsNullOrEmpty(stableKey))
            {
                try
                {
                    var hitByKey = StableId.ResolveLocal(stableKey);
                    if (hitByKey != null && (t == null || t.IsInstanceOfType(hitByKey))) return hitByKey;
                }
                catch { }
            }

            if (t == null || string.IsNullOrEmpty(objName)) return null;

            var key = t.FullName + "|" + objName;
            if (_unityRefCache.TryGetValue(key, out var hit)) return hit;
            if (_unityRefMissed.ContainsKey(key)) return null;

            try
            {
                UnityEngine.Object sceneHit = null;
                foreach (var o in Resources.FindObjectsOfTypeAll(t))
                {
                    if (o == null) continue;
                    if (o.name != objName) continue;

                    // 场景里的克隆同名 ⇒ 不代表任何一个具体实例，只作最后兜底且不入缓存
                    var g = o as GameObject ?? (o as Component)?.gameObject;
                    if (g != null && g.scene.IsValid())
                    {
                        if (sceneHit == null) sceneHit = o;
                        continue;
                    }

                    _unityRefCache[key] = o;
                    return o;
                }
                if (sceneHit != null) return sceneHit;
            }
            catch { }

            _unityRefMissed[key] = true;
            return null;
        }

        // 没有资产可回找的 ScriptableObject：按字段重建，并按 (类型|源 instanceID|名字) 去重 ——
        // 同一份塔数据被 20 座塔引用时，还原后必须还是**同一个实例**，否则改一处不生效。
        static readonly Dictionary<string, UnityEngine.Object> _inlineCache = new Dictionary<string, UnityEngine.Object>();

        // 一次存档内，给每个"要内联存字段的 ScriptableObject"发一个唯一序号。
        // 不用 GetInstanceID：Unity 会回收实例 ID，两个先后创建的运行期 SO 可能拿到同一个 ID，
        // 结果就是两座塔的塔数据在还原时互相顶替（实测症状：FakeLaserTower×2、FakeModTower 顶成别座塔）。
        static readonly Dictionary<int, int> _inlineOrdinalOf = new Dictionary<int, int>();
        static int _inlineSeq;
        public static void ResetInlineOrdinals() { _inlineOrdinalOf.Clear(); _inlineSeq = 0; }
        static int OrdinalOf(int instanceId)
        {
            if (_inlineOrdinalOf.TryGetValue(instanceId, out int n)) return n;
            n = ++_inlineSeq;
            _inlineOrdinalOf[instanceId] = n;
            return n;
        }

        /// <summary>
        /// 语义指纹：只取"顶层字符串字段"（塔的 towerName、敌的 enemyType、关卡的 levelNameKey…）。
        /// 为什么不取全部字段：数值字段会随运行状态漂移，拿来判身份会误报；
        /// 为什么必须判：名字相同不代表是同一个对象 —— 实测 mod 运行期 CreateInstance 出来的克隆
        /// 会保持源资产名（两座塔的塔数据都叫 ArrowTowerData），只按名字回找就会张冠李戴。
        /// </summary>
        static string IdentityHashOf(ValueSnap s)
        {
            if (s == null) return null;
            if (s.Kind == VKind.String) return s.Prim ?? "";
            if (s.Names == null || s.Items == null) return "";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < s.Names.Count && i < s.Items.Count; i++)
            {
                var it = s.Items[i];
                if (it == null || it.Kind != VKind.String) continue;
                sb.Append(s.Names[i]).Append('').Append(it.Prim ?? "").Append('');
            }
            return sb.ToString();
        }

        static UnityEngine.Object ResolveUnityRefFull(Type t, string name, string key, ValueSnap inline, int srcId)
        {
            bool weak = StableId.IsWeakKey(key);
            // 指纹直接从内联字段算（不听存档里有没有存过 —— 少一个跨版本的隐式依赖）。
            string wantHash = IdentityHashOf(inline);
            // 指纹也进缓存键：同一个 srcId 底下若出现两份内容不同的内联，它们本来就是两个对象，
            // 绝不能共享同一个还原结果（这正是"假塔被顶成别的塔"的成因之一）。
            var ck = (t != null ? t.FullName : "?") + "|" + srcId + "|" + (name ?? "")
                     + "|" + (wantHash ?? "");
            bool dbg = t != null && t.Name == "TowerData_SO";
            if (dbg) ModLog.I("[DBG-res] 入 name=" + name + " srcId=" + srcId
                + " weak=" + weak + " 有内联=" + (inline != null)
                + " 指纹长=" + (wantHash == null ? -1 : wantHash.Length)
                + " 首段=" + ShortHash(wantHash));

            if (_inlineCache.TryGetValue(ck, out var cached))
            {
                if (dbg) ModLog.I("[DBG-res] 缓存命中 => " + (cached == null ? "null" : cached.name + " 塔名=" + ((cached as TowerData_SO) != null ? ((TowerData_SO)cached).towerName : "?")));
                return cached;
            }

            // 弱键（空名/退化成资源名）不足以证明是同一个对象 ⇒ 先按字段重建，避免认错
            if (weak && inline != null)
            {
                var made = RecreateInline(t, inline);
                if (made != null)
                {
                    if (dbg) ModLog.I("[DBG-res] 弱键内联重建 => " + made.name
                        + " 塔名=" + ((made as TowerData_SO) != null ? ((TowerData_SO)made).towerName : "?")
                        + " 实例=" + made.GetInstanceID());
                    _inlineCache[ck] = made; return made;
                }
            }

            var hit = ResolveUnityRef(t, name, key);
            if (hit != null && wantHash != null)
            {
                // 按名字找回来的对象，指纹必须对得上，否则它就是"同名的另一个东西"
                string nowHash = IdentityHashOf(CaptureFields(hit));
                if (nowHash != null && nowHash != wantHash)
                {
                    ModLog.W("[Resolve] 同名不同物 ⇒ 改按存档字段重建 " + name
                        + " 类型=" + (t != null ? t.Name : "?") + " 存档指纹≠现物指纹"
                        + " (存档=" + ShortHash(wantHash) + " 现物=" + ShortHash(nowHash) + ")");
                    var made2 = RecreateInline(t, inline);
                    if (made2 != null) { _inlineCache[ck] = made2; return made2; }
                }
            }
            if (hit != null)
            {
                if (dbg) ModLog.I("[DBG-res] 资产命中 => " + hit.name
                    + " 塔名=" + ((hit as TowerData_SO) != null ? ((TowerData_SO)hit).towerName : "?")
                    + " 实例=" + hit.GetInstanceID());
                return hit;
            }
            if (inline == null) { if (dbg) ModLog.I("[DBG-res] 资产未命中且无内联 => null"); return null; }

            var created = RecreateInline(t, inline);
            if (dbg) ModLog.I("[DBG-res] 内联重建 => " + (created == null ? "失败" : created.name
                + " 塔名=" + ((created as TowerData_SO) != null ? ((TowerData_SO)created).towerName : "?")
                + " 实例=" + created.GetInstanceID()));
            if (created != null) _inlineCache[ck] = created;
            return created;
        }

        /// <summary>按存档里的字段重建一个 ScriptableObject 实例（没有资产原型的那种）。</summary>
        static UnityEngine.Object RecreateInline(Type t, ValueSnap inline)
        {
            try
            {
                if (t == null) t = ResolveType(inline != null ? inline.TypeName : null);
                if (t == null) return null;
                if (!typeof(ScriptableObject).IsAssignableFrom(t)) return null;

                var inst = ScriptableObject.CreateInstance(t);
                if (inst == null) return null;
                Restore(inst, inline);
                return inst;
            }
            catch (Exception e)
            {
                try { ModLog.W("[Inline] 重建 " + (t != null ? t.Name : "?") + " 失败: " + e.Message); } catch { }
                return null;
            }
        }

        static string ShortHash(string s)
        {
            if (string.IsNullOrEmpty(s)) return "空";
            return s.Length <= 40 ? s : s.Substring(0, 40) + "…";
        }

        public static int UnityRefMissCount => _unityRefMissed.Count;
        public static void ResetUnityRefCache() { _unityRefCache.Clear(); _unityRefMissed.Clear(); _inlineCache.Clear(); }

        // ============ 工具 ============

        static Type ResolveType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            var t = Type.GetType(fullName);
            if (t != null) return t;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = asm.GetType(fullName);
                if (t != null) return t;
            }
            return null;
        }

        static object ConvertPrim(string s, Type t)
        {
            if (t == null || s == null) return null;
            try
            {
                if (t == typeof(int)) return int.Parse(s);
                if (t == typeof(float)) return float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
                if (t == typeof(bool)) return bool.Parse(s);
                if (t == typeof(byte)) return byte.Parse(s);
                if (t == typeof(sbyte)) return sbyte.Parse(s);
                if (t == typeof(short)) return short.Parse(s);
                if (t == typeof(ushort)) return ushort.Parse(s);
                if (t == typeof(uint)) return uint.Parse(s);
                if (t == typeof(long)) return long.Parse(s);
                if (t == typeof(ulong)) return ulong.Parse(s);
                if (t == typeof(double)) return double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
                if (t == typeof(decimal)) return decimal.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
                if (t == typeof(char)) return s.Length > 0 ? s[0] : '\0';
                if (t == typeof(string)) return s;
                if (t.IsEnum) return Enum.ToObject(t, int.Parse(s));
            }
            catch { }
            return null;
        }

        static object RestoreStruct(ValueSnap s, Type t)
        {
            var f = s.Floats;
            if (f == null) return null;
            try
            {
                if (t == typeof(Vector2)) return new Vector2(f[0], f[1]);
                if (t == typeof(Vector3)) return new Vector3(f[0], f[1], f[2]);
                if (t == typeof(Vector4)) return new Vector4(f[0], f[1], f[2], f[3]);
                if (t == typeof(Quaternion)) return new Quaternion(f[0], f[1], f[2], f[3]);
                if (t == typeof(Color)) return new Color(f[0], f[1], f[2], f[3]);
                if (t == typeof(Vector2Int)) return new Vector2Int((int)f[0], (int)f[1]);
                if (t == typeof(Vector3Int)) return new Vector3Int((int)f[0], (int)f[1], (int)f[2]);
                if (t == typeof(Rect)) return new Rect(f[0], f[1], f[2], f[3]);
                if (t == typeof(Bounds)) return new Bounds(new Vector3(f[0], f[1], f[2]), new Vector3(f[3], f[4], f[5]));
                if (t == typeof(LayerMask)) return (LayerMask)(int)f[0];
            }
            catch { }
            return null;
        }
    }
}
