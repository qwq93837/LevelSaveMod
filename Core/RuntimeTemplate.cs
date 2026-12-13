using System;
using System.Collections.Generic;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 快照当模板（第 3 关）：不依赖任何资产原型，只按存档里的「层级 + 组件类型 + 字段」把对象造回来。
    ///
    /// 为什么必须有这一级：运行期造出来的塔/敌（mod 里 CreateInstance + new GameObject 那种）
    /// 在资源库里根本不存在，稳定键与形状都无从命中；骨架只造根物体、没有子物体，视觉与挂点全丢。
    /// 这一级把「快照本身」当模板用 —— 存档里已经把结构描述清楚了，就不该再去找资产。
    ///
    /// 代价（明确标注）：引擎组件的字段没有存（只存了类型），所以 Rigidbody2D / TrailRenderer
    /// 这类用的是默认值；程序化贴图/网格仍然还原不了（见报告的"天花板"一节）。
    /// </summary>
    public static class HierarchyBuilder
    {
        public static bool Enable = true;
        public static int Built, Failed;
        static GameObject _holder;
        static readonly List<string> _missLog = new List<string>();

        /// <summary>模板都挂在这个隐藏根下 —— 判断"是不是模板"靠它，而不是往物体上加标记组件
        /// （标记组件会被 Instantiate 一起复制到真对象上，反而把自己的对象判成模板）。</summary>
        static GameObject Holder()
        {
            if (_holder != null) return _holder;
            _holder = new GameObject("LevelSaveRuntimeTemplates");
            _holder.hideFlags = HideFlags.HideInHierarchy;
            UnityEngine.Object.DontDestroyOnLoad(_holder);
            return _holder;
        }

        /// <summary>这个物体（或它的祖辈）是不是我们造出来的模板。</summary>
        public static bool IsTemplate(Component c)
        {
            if (c == null || _holder == null) return false;
            try
            {
                var root = c.transform.root;
                return root != null && root.gameObject == _holder;
            }
            catch { return false; }
        }

        /// <summary>这个 GameObject 是不是我们造出来的模板根（供调用方用完即毁）。</summary>
        public static bool IsTemplateRoot(GameObject go)
        {
            if (go == null || _holder == null) return false;
            try { return go.transform.root != null && go.transform.root.gameObject == _holder; }
            catch { return false; }
        }

        public static void ResetStats() { Built = 0; Failed = 0; }

        static string CleanName(string n)
        {
            if (string.IsNullOrEmpty(n)) return "Restored";
            return n.Replace("(Clone)", "").Trim();
        }

        /// <summary>按快照把整棵树造出来，返回模板根物体（挂在隐藏根下）。失败返回 null。</summary>
        public static GameObject Build(GameObjectSnap snap, out int missing)
        {
            missing = 0;
            if (!Enable || snap == null) return null;
            GameObject root = null;
            try
            {
                root = new GameObject(CleanName(snap.PrefabName));
                root.transform.SetParent(Holder().transform, false);
                // ★ 先建成 inactive：AddComponent 会**立刻**跑 Awake，而 mod 塔的 Awake
                //   （实测 CustomTowerMod 的 Tower.Awake / FrostNovaTower.Awake）会直接读组件与数据，
                //   空壳状态就是每建一座刷一条 NullReferenceException。填完字段再激活（见下面）。
                root.SetActive(false);
                AddComponents(root, snap.Components, snap.EngineTypes, ref missing);
                BuildChildren(root.transform, snap.Children, ref missing, 0);

                // ★ 模板必须先"把快照字段填进自己"，再交给游戏工厂：
                //   实测 MapTowerManager.BuildTower → Tower.OnBuild 会直接读 towerData（没有判空），
                //   给一个字段还是默认值的空壳模板必然 NullReferenceException，整次读档就断了。
                ApplyBody(root, snap);
                try { ComponentSnapshotter.RestoreFieldValuesOnly(root, snap); }
                catch (Exception e) { ModLog.W("[Hierarchy] 模板字段预填失败: " + e.Message); }

                // 字段填完了才激活 ⇒ Awake 跑在"数据已就位"之后（这就是上面 inactive 建壳的原因）
                try { root.SetActive(true); }
                catch (Exception e) { ModLog.W("[Hierarchy] 激活模板失败: " + e.Message); }

                int gameComp = 0;
                foreach (var c in root.GetComponents<Component>())
                {
                    if (c == null || c is Transform) continue;
                    if (!c.GetType().Assembly.GetName().Name.StartsWith("UnityEngine")) gameComp++;
                }
                if (gameComp == 0)
                {
                    if (_missLog.Count < 20) _missLog.Add(CleanName(snap.PrefabName) + " 无游戏组件");
                    UnityEngine.Object.DestroyImmediate(root);
                    Failed++;
                    return null;
                }

                // 模板保持激活（Awake 会正常执行），但把 Behaviour 全关掉：
                //  · 激活状态才能被游戏工厂正常克隆出来（不激活的克隆会一直是死的）
                //  · 关掉 Behaviour 才不会让一个没有数据的塔每帧跑 Update 刷异常
                //  · 每个组件的 enabled 由 Phase2 的 ComponentSnapshotter.RestoreFields 按快照写回
                foreach (var b in root.GetComponentsInChildren<Behaviour>(true))
                {
                    if (b == null) continue;
                    try { b.enabled = false; } catch { }
                }

                Built++;
                return root;
            }
            catch (Exception e)
            {
                ModLog.W("[Hierarchy] 快照重建失败: " + e.Message);
                if (root != null) { try { UnityEngine.Object.DestroyImmediate(root); } catch { } }
                Failed++;
                return null;
            }
        }

        static void BuildChildren(Transform parent, List<ChildSnap> kids, ref int missing, int depth)
        {
            if (kids == null || depth > 6) return;
            foreach (var s in kids)
            {
                if (s == null) continue;
                try
                {
                    var go = new GameObject(string.IsNullOrEmpty(s.Name) ? "node" : s.Name);
                    go.transform.SetParent(parent, false);
                    go.transform.localPosition = new Vector3(s.PX, s.PY, s.PZ);
                    go.transform.localRotation = new Quaternion(s.RX, s.RY, s.RZ, s.RW);
                    go.transform.localScale = new Vector3(s.SX, s.SY, s.SZ);
                    go.SetActive(s.Active);

                    AddComponents(go, s.Components, s.EngineTypes, ref missing);
                    BuildChildren(go.transform, s.Children, ref missing, depth + 1);
                }
                catch (Exception e)
                {
                    ModLog.W("[Hierarchy] 子物体重建失败 " + s.Name + ": " + e.Message);
                }
            }
        }

        /// <summary>把刚体状态按快照写回（默认 Dynamic 刚体会让塔读档后往下掉）。</summary>
        static void ApplyBody(GameObject go, GameObjectSnap snap)
        {
            if (snap == null || !snap.HasRb) return;
            var rb = go.GetComponent<Rigidbody2D>();
            if (rb == null) return;
            try
            {
                rb.bodyType = (RigidbodyType2D)snap.RbBodyType;
                rb.gravityScale = snap.RbGravityScale;
                rb.mass = snap.RbMass;
                rb.drag = snap.RbDrag;
                rb.angularDrag = snap.RbAngularDrag;
                rb.freezeRotation = snap.RbFreezeRotation;
                rb.simulated = snap.RbSimulated;
                // 存档里记了真实动量就用它；旧档（HasRbVel=false）保持清零，行为与以前一致。
                if (snap.HasRbVel)
                {
                    rb.velocity = new Vector2(snap.RbVelX, snap.RbVelY);
                    rb.angularVelocity = snap.RbAngularVel;
                }
                else
                {
                    rb.velocity = Vector2.zero;
                    rb.angularVelocity = 0f;
                }
            }
            catch (Exception e) { ModLog.W("[Hierarchy] 刚体恢复失败: " + e.Message); }
        }

        static void AddComponents(GameObject go, List<ComponentSnap> comps, List<string> engineTypes, ref int missing)
        {
            if (comps != null)
            {
                foreach (var cs in comps)
                {
                    if (cs == null) continue;
                    var t = Resolve(cs.TypeKey, cs.TypeName);
                    if (t == null) { missing++; continue; }
                    if (!typeof(Component).IsAssignableFrom(t)) { missing++; continue; }
                    if (t == typeof(Transform) || t == typeof(RectTransform)) continue;
                    try
                    {
                        var c = go.AddComponent(t);
                        if (c is Behaviour beh && !cs.Enabled) beh.enabled = false;
                    }
                    catch { missing++; }
                }
            }

            if (engineTypes != null)
            {
                foreach (var key in engineTypes)
                {
                    var t = StableId.ParseTypeKey(key);
                    if (t == null) { missing++; continue; }
                    if (t == typeof(Transform) || t == typeof(RectTransform)) continue;
                    if (!typeof(Component).IsAssignableFrom(t)) continue;
                    try { if (go.GetComponent(t) == null) go.AddComponent(t); }
                    catch { missing++; }
                }
            }
        }

        static Type Resolve(string typeKey, string fullName)
        {
            var t = StableId.ParseTypeKey(typeKey);
            if (t != null) return t;
            if (string.IsNullOrEmpty(fullName)) return null;
            t = Type.GetType(fullName);
            if (t != null) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { t = asm.GetType(fullName); if (t != null) return t; } catch { }
            }
            return null;
        }

        public static string Diag()
        {
            var s = "快照模板 建成=" + Built + " 失败=" + Failed;
            if (_missLog.Count > 0) s += " 首个失败=" + _missLog[0];
            return s;
        }
    }
}