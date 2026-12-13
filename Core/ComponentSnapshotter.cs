using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    [Serializable]
    public class ComponentSnap
    {
        public string TypeName;
        /// <summary>程序集限定类型键（"程序集|全名"）。旧档没有 ⇒ 回退 TypeName。</summary>
        public string TypeKey;
        public bool Enabled;
        public ValueSnap Fields;  // Complex
    }

    [Serializable]
    public class GameObjectSnap
    {
        public string PrefabName;
        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float ScaleX, ScaleY, ScaleZ;
        public List<ComponentSnap> Components = new();
        /// <summary>
        /// 引擎组件的**类型**（不存字段，只存类型）——快照当模板重建时，没有它就连 Rigidbody2D /
        /// SpriteRenderer / Collider 都造不出来，对象等于空壳。
        /// </summary>
        public List<string> EngineTypes;
        /// <summary>
        /// 刚体状态（有 Rigidbody2D 时才有效）。
        /// 引擎组件字段本来不存，但实测后果很硬：快照模板造出来的塔拿到的是**默认 Dynamic 刚体**，
        /// 读档后直接往下掉（实测 2 秒从 y=-14.5 掉到 y=-46.4）。刚体这几项必须存。
        /// </summary>
        public bool HasRb;
        public int RbBodyType;          // 0 Dynamic / 1 Kinematic / 2 Static
        public float RbGravityScale, RbMass, RbDrag, RbAngularDrag;
        public bool RbSimulated, RbFreezeRotation;
        /// <summary>存盘那一刻的真实物理动量。旧档没有（=0），恢复时视为"不覆盖"。</summary>
        public float RbVelX, RbVelY, RbAngularVel;
        public bool HasRbVel;
        /// <summary>
        /// 子物体状态（激活标志 + 局部变换）。只记"与新建 prefab 实例不一致"的节点，见 CaptureChild 的裁剪规则。
        /// 旧档没有这个字段（null）⇒ 不还原，行为与以前一致。
        /// </summary>
        public List<ChildSnap> Children;
        /// <summary>
        /// 根物体上的 SpriteRenderer（塔底座 / 选中框）。引擎组件字段本来不存，
        /// 但塔的可见外观全在 sprite 上：不存 ⇒ 读档后图标变空。
        /// </summary>
        public bool HasSR;
        public string SpriteName;
        public string SpriteTex;
        public float CR = 1f, CG = 1f, CB = 1f, CA = 1f;
    }

    /// <summary>
    /// 一个子物体的状态。子物体上没有游戏组件（98 个塔原型实测 = 0 个），
    /// 真正会变的只有"显不显示"和"局部变换"：例如 BabyArrowTower 的 12 个研习图标
    /// 靠 SetActive 点亮，CheeseTower 的 RaisePower3 有 1.8 倍缩放。
    /// </summary>
    [Serializable]
    public class ChildSnap
    {
        public string Name;
        public bool Active;
        public float PX, PY, PZ;
        public float RX, RY, RZ, RW;
        public float SX, SY, SZ;
        /// <summary>子物体上的**游戏/mod 组件**（引擎组件不拍字段，见 EngineTypes）。
        /// 只记非引擎组件 ⇒ 98 个原生塔原型实测体积增加 = 0（它们的子物体上一个游戏组件都没有）。</summary>
        public List<ComponentSnap> Components;
        /// <summary>子物体上的引擎组件类型（只类型，不字段）。</summary>
        public List<string> EngineTypes;
        /// <summary>true = 只记了名字/激活的"纯视觉节点"（单位变换、没有组件）。
        /// 原生预制体靠资产恢复这些节点；运行期造出来的物体只能靠这份名单把子节点补齐。</summary>
        public bool Minimal;
        public List<ChildSnap> Children;
        /// <summary>子物体上的 SpriteRenderer（塔的 Icon / IconOutline 都挂在这里）。
        /// 原版 Tower.Awake 按 TowerData.iconSprite 设图标，但读档是"先建对象再恢复字段"，
        /// Awake 用 prefab 默认数据设过一遍就再不会重设 —— 所以必须自己把 sprite 记下来。</summary>
        public bool HasSR;
        public string SpriteName;
        public string SpriteTex;
        public float CR = 1f, CG = 1f, CB = 1f, CA = 1f;
    }

    public static class ComponentSnapshotter
    {
        /// <summary>Unity 内置组件：不保存其字段（除了少数特殊处理的）。</summary>
        static readonly HashSet<Type> SkipTypes = new()
        {
            typeof(Transform),
            typeof(RectTransform),
        };

        /// <summary>
        /// 引擎/第三方组件一律不拍字段：它们的字段是对原生对象的薄封装，
        /// 乱写会破坏渲染状态；而且它们的状态由 Transform / 位置恢复负责。
        /// Assembly-CSharp（游戏本体）和各个 mod 程序集里的组件才拍。
        /// </summary>
        static bool ShouldSkip(Component comp)
        {
            var t = comp.GetType();
            if (SkipTypes.Contains(t)) return true;

            var ns = t.Namespace ?? "";
            if (ns.StartsWith("UnityEngine") || ns.StartsWith("UnityEngineInternal")) return true;
            if (ns.StartsWith("TMPro") || ns.StartsWith("DG.Tweening") || ns.StartsWith("DamageNumbersPro")) return true;

            var asm = t.Assembly.GetName().Name ?? "";
            if (asm.StartsWith("UnityEngine")) return true;
            if (asm.StartsWith("Unity.")) return true;
            if (asm == "DOTween" || asm == "DOTween.Modules" || asm == "DamageNumbersPro") return true;

            return false;
        }

        public static GameObjectSnap Capture(GameObject go, string prefabName)
        {
            var snap = new GameObjectSnap
            {
                PrefabName = prefabName,
                PosX = go.transform.position.x,
                PosY = go.transform.position.y,
                PosZ = go.transform.position.z,
                RotX = go.transform.rotation.x,
                RotY = go.transform.rotation.y,
                RotZ = go.transform.rotation.z,
                RotW = go.transform.rotation.w,
                ScaleX = go.transform.localScale.x,
                ScaleY = go.transform.localScale.y,
                ScaleZ = go.transform.localScale.z,
            };

            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                if (ShouldSkip(comp)) continue;

                var ct = comp.GetType();
                var cs = new ComponentSnap
                {
                    TypeName = ct.FullName,
                    TypeKey = StableId.TypeKey(ct),
                    Enabled = comp is Behaviour b ? b.enabled : true,
                    Fields = UniversalSerializer.CaptureFields(comp),
                };
                snap.Components.Add(cs);
            }

            var eng = CaptureEngineTypes(go);
            if (eng != null) snap.EngineTypes = eng;

            var sr = go.GetComponent<SpriteRenderer>();
            if (sr != null)
            {
                snap.HasSR = true;
                var col = sr.color;
                snap.CR = col.r; snap.CG = col.g; snap.CB = col.b; snap.CA = col.a;
                // 精灵名以前根本没存（只有颜色），于是"空壳重建"的对象读档后没有图。
                // 实测：TruthCircalWall_0 存档 SpriteName=null ⇒ 读档变成看不见的墙。
                if (sr.sprite != null)
                {
                    snap.SpriteName = sr.sprite.name;
                    snap.SpriteTex = sr.sprite.texture != null ? sr.sprite.texture.name : null;
                }
            }

            var rb = go.GetComponent<Rigidbody2D>();
            if (rb != null)
            {
                snap.HasRb = true;
                snap.RbBodyType = (int)rb.bodyType;
                snap.RbGravityScale = rb.gravityScale;
                snap.RbMass = rb.mass;
                snap.RbDrag = rb.drag;
                snap.RbAngularDrag = rb.angularDrag;
                snap.RbSimulated = rb.simulated;
                snap.RbFreezeRotation = rb.freezeRotation;
                var v = rb.velocity;
                snap.RbVelX = v.x; snap.RbVelY = v.y;
                snap.RbAngularVel = rb.angularVelocity;
                snap.HasRbVel = true;
            }

            var kids = CaptureChildren(go.transform, 0);
            if (kids != null && kids.Count > 0) snap.Children = kids;

            return snap;
        }

        /// <summary>子物体节点上限：防止异常 prefab（程序生成的层级）把存档撑爆。</summary>
        const int MaxChildNodes = 256;

        static List<ChildSnap> CaptureChildren(Transform tr, int depth)
        {
            if (depth > 4) return null;
            List<ChildSnap> list = null;
            for (int i = 0; i < tr.childCount; i++)
            {
                var c = CaptureChild(tr.GetChild(i), depth + 1);
                if (c == null) continue;
                if (list == null) list = new List<ChildSnap>();
                if (list.Count >= MaxChildNodes) break;
                list.Add(c);
            }
            return list;
        }

        /// <summary>
        /// 单节点：与"新建 prefab 实例的默认状态"（局部变换为单位值 + 激活）一致、且子树里也没有可记内容时**不记**。
        /// 实测依据：98 个塔原型里只有 2 个存在非常规子变换，其余全部是 identity+激活 ⇒ 常规塔不会增加任何体积。
        /// </summary>
        static ChildSnap CaptureChild(Transform c, int depth)
        {
            var kids = CaptureChildren(c, depth);
            var comps = CaptureGameComponents(c.gameObject);

            var sr = c.GetComponent<SpriteRenderer>();
            bool hasSR = sr != null;
            string spName = null, spTex = null;
            float cr = 1f, cg = 1f, cb = 1f, ca = 1f;
            if (hasSR)
            {
                var col = sr.color;
                cr = col.r; cg = col.g; cb = col.b; ca = col.a;
                if (sr.sprite != null)
                {
                    spName = sr.sprite.name;
                    spTex = sr.sprite.texture != null ? sr.sprite.texture.name : null;
                }
            }

            bool trivial = c.localPosition == Vector3.zero
                && Quaternion.Angle(c.localRotation, Quaternion.identity) < 0.5f
                && (c.localScale - Vector3.one).sqrMagnitude < 1e-6f
                && c.gameObject.activeSelf;
            // 纯视觉节点（单位变换 / 激活 / 没组件 / 没子内容 / 没 SpriteRenderer）也要记名字：
            // 原生塔靠资产恢复这些节点，但运行期造出来的塔没有资产，不记名字就少一大截子物体
            // （实测：假 mod 的塔读档后 子物体=1，应该是 3）。
            // ★ 带 SpriteRenderer 的节点不能走 Minimal：sprite 会被整条丢掉，
            //   读档后表现就是「塔图标 / 边框图标消失」。
            if (trivial && (kids == null || kids.Count == 0) && comps == null && !hasSR)
                return new ChildSnap { Name = c.name, Active = true, Minimal = true };

            return new ChildSnap
            {
                Name = c.name,
                Active = c.gameObject.activeSelf,
                PX = c.localPosition.x, PY = c.localPosition.y, PZ = c.localPosition.z,
                RX = c.localRotation.x, RY = c.localRotation.y, RZ = c.localRotation.z, RW = c.localRotation.w,
                SX = c.localScale.x, SY = c.localScale.y, SZ = c.localScale.z,
                Components = comps,
                EngineTypes = CaptureEngineTypes(c.gameObject),
                Children = kids,
                HasSR = hasSR,
                SpriteName = spName,
                SpriteTex = spTex,
                CR = cr, CG = cg, CB = cb, CA = ca,
            };
        }

        /// <summary>
        /// 只把组件字段写进去，不动变换、不动子物体。
        /// 快照模板预填用：模板只是"拿来复制的原型"，不该被搬到某个塔的位置上
        /// （实测：预填时顺手搬了变换 ⇒ 克隆出来的塔位置偏到 (-1.5,-46.9)）。
        /// </summary>
        public static void RestoreFieldValuesOnly(GameObject go, GameObjectSnap snap)
        {
            if (go == null || snap == null || snap.Components == null) return;
            foreach (var cs in snap.Components)
            {
                var t = ResolveType(cs.TypeName, cs.TypeKey);
                if (t == null) continue;
                var comp = go.GetComponent(t);
                if (comp == null) continue;
                try { UniversalSerializer.Restore(comp, cs.Fields); } catch { }
            }
        }

        public static void RestoreFields(GameObject go, GameObjectSnap snap)
        {
            // 位置 / 旋转 / 缩放
            go.transform.position = new Vector3(snap.PosX, snap.PosY, snap.PosZ);
            go.transform.rotation = new Quaternion(snap.RotX, snap.RotY, snap.RotZ, snap.RotW);
            go.transform.localScale = new Vector3(snap.ScaleX, snap.ScaleY, snap.ScaleZ);

            // 每个组件字段
            foreach (var cs in snap.Components)
            {
                var t = ResolveType(cs.TypeName, cs.TypeKey);
                if (t == null) continue;

                var comp = go.GetComponent(t);
                if (comp == null) continue;

                if (comp is Behaviour beh) beh.enabled = cs.Enabled;

                UniversalSerializer.Restore(comp, cs.Fields);

                // 通用序列化器不写 UnityRef（prefab/资产引用），新建实例上这类缓存引用
                // 可能还是 null（例如子弹的 trailRenderer）。这里按"同物体上的同类组件"补回来。
                RefillComponentRefs(comp, go);
            }

            if (snap.HasSR)
            {
                var sr = go.GetComponent<SpriteRenderer>();
                if (sr != null) sr.color = new Color(snap.CR, snap.CG, snap.CB, snap.CA);
            }

            RestoreChildren(go.transform, snap.Children);
        }

        /// <summary>
        /// 按名字把子物体状态写回去。名字匹配而不是下标：还原走的是"重新 BuildTower"，层级顺序未必一致；
        /// 名字重复时取第一个（prefab 里塔的子物体名唯一）。
        /// </summary>
        static void RestoreChildren(Transform tr, List<ChildSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            var byName = new Dictionary<string, Transform>();
            for (int i = 0; i < tr.childCount; i++)
            {
                var c = tr.GetChild(i);
                if (!byName.ContainsKey(c.name)) byName[c.name] = c;
            }
            foreach (var s in snaps)
            {
                Transform target;
                if (!byName.TryGetValue(s.Name, out target) || target == null) continue;

                target.localPosition = new Vector3(s.PX, s.PY, s.PZ);
                target.localRotation = new Quaternion(s.RX, s.RY, s.RZ, s.RW);
                target.localScale = new Vector3(s.SX, s.SY, s.SZ);
                target.gameObject.SetActive(s.Active);

                if (s.HasSR)
                {
                    var sr = target.GetComponent<SpriteRenderer>();
                    if (sr != null) sr.color = new Color(s.CR, s.CG, s.CB, s.CA);
                }

                // 子物体上的游戏/mod 组件字段也要写回。
                // 实测：假 mod 的塔子物体上挂着陌生组件，只建出组件不写字段 ⇒ 读档后 Rings=0（应为 3）。
                if (s.Components != null)
                {
                    foreach (var cs in s.Components)
                    {
                        if (cs == null) continue;
                        var ct = ResolveType(cs.TypeName, cs.TypeKey);
                        if (ct == null) continue;
                        var cc = target.gameObject.GetComponent(ct);
                        if (cc == null) continue;
                        try
                        {
                            if (cc is Behaviour cb) cb.enabled = cs.Enabled;
                            UniversalSerializer.Restore(cc, cs.Fields);
                            RefillComponentRefs(cc, target.gameObject);
                        }
                        catch { }
                    }
                }

                RestoreChildren(target, s.Children);
            }
        }

        static void RefillComponentRefs(Component comp, GameObject go)
        {
            var t = comp.GetType();
            while (t != null && t != typeof(object))
            {
                var asmName = t.Assembly.GetName().Name ?? "";
                if (asmName.StartsWith("UnityEngine") || asmName.StartsWith("Unity.")) break;

                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                              BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsInitOnly) continue;
                    if (!typeof(Component).IsAssignableFrom(f.FieldType)) continue;
                    // Transform / GameObject 这类"身份引用"绝不能回落到自己身上：
                    // Tower.lockTarget 曾是空的，被这里绑成塔自己的 transform ⇒ 每帧空引用、塔不开火。
                    if (f.FieldType == typeof(Transform) || f.FieldType == typeof(GameObject)) continue;

                    try
                    {
                        if (f.GetValue(comp) != null) continue;
                        var c = go.GetComponent(f.FieldType);
                        if (c != null) f.SetValue(comp, c);
                    }
                    catch { }
                }
                t = t.BaseType;
            }
        }

        /// <summary>只收"非引擎"组件（引擎组件由 EngineTypes 记类型）。</summary>
        static List<ComponentSnap> CaptureGameComponents(GameObject go)
        {
            List<ComponentSnap> list = null;
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                if (comp is Transform) continue;
                if (ShouldSkip(comp)) continue;
                var ct = comp.GetType();
                if (list == null) list = new List<ComponentSnap>();
                list.Add(new ComponentSnap
                {
                    TypeName = ct.FullName,
                    TypeKey = StableId.TypeKey(ct),
                    Enabled = comp is Behaviour b ? b.enabled : true,
                    Fields = UniversalSerializer.CaptureFields(comp),
                });
            }
            return list;
        }

        /// <summary>引擎组件的类型清单（不含 Transform：它由对象创建本身提供）。</summary>
        static List<string> CaptureEngineTypes(GameObject go)
        {
            List<string> list = null;
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                if (comp is Transform) continue;
                if (!ShouldSkip(comp)) continue;     // 非引擎组件走 Components
                var ct = comp.GetType();
                if (ct == typeof(Transform) || ct == typeof(RectTransform)) continue;
                if (!typeof(Component).IsAssignableFrom(ct)) continue;
                if (list == null) list = new List<string>();
                list.Add(StableId.TypeKey(ct));
            }
            return list;
        }

        /// <summary>解析组件类型：优先程序集限定键（两个 mod 同名类型不会解错），旧档回退 FullName。</summary>
        static Type ResolveType(string name, string typeKey = null)
        {
            if (!string.IsNullOrEmpty(typeKey))
            {
                var tk = StableId.ParseTypeKey(typeKey);
                if (tk != null) return tk;
            }
            if (string.IsNullOrEmpty(name)) return null;
            var t = Type.GetType(name);
            if (t != null) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = asm.GetType(name);
                if (t != null) return t;
            }
            return null;
        }
    }
}
