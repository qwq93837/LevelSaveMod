using System;
using System.Collections.Generic;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 一个"模板"的自描述：不依赖任何名字，只记 身份键 + 类型清单 + 规模。
    /// 运行期造出来的塔 / 敌 / 关卡在资源库里根本不存在，只能靠这份描述重建。
    /// </summary>
    [Serializable]
    public class TemplateSpec
    {
        /// <summary>StableId.OfLocal(模板根物体) [+ "sem=语义ID"]。</summary>
        public string Key;
        /// <summary>游戏自己的语义键（towerName / enemyType）。形状级必须比它：
        /// 实测踩过 —— 假 mod 克隆 ArrowTower 造的塔，物体名也是 "ArrowTower(Clone)"，
        /// 只比名字就会把 FakeModTower 认成 ArrowTower，塔直接变种。</summary>
        public string Semantic;
        public string RootName;
        public int ChildCount;
        /// <summary>组件类型键（"程序集|全名"），顺序与 GameObjectSnap.Components 一致。</summary>
        public List<string> Components = new List<string>();
    }

    /// <summary>
    /// 模板注册表：把"读档时要拿什么来 Instantiating/GetObject"这一层从"按名字找"换成"按身份重建"。
    ///
    /// 四级策略（逐级降级，每级单独计数，日志可诊断）：
    ///   ① factory  —— 显式工厂。mod 作者（或我们自己）主动注册的创建函数，最准。
    ///   ② stablekey—— 稳定身份键回找（asset + 类型 + 语义ID）。MOKON-GUI 的反面：不靠名字。
    ///   ③ shape    —— 按"组件类型集合"匹配已加载资产，形状相同即认为是同一类模板。
    ///   ④ skeleton —— 骨架重建：只按类型清单 new GameObject + AddComponent，
    ///                 字段由后续 ApplyFields 全量写回。运行期对象走这条，**聊胜于无地丢**。
    ///
    /// 用法：存档时 TemplateRegistry.Capture(实例) 落进 snapshot；读档时 Rebuild 取回预制体。
    /// </summary>
    public static class TemplateRegistry
    {
        public static bool Enable = true;
        /// <summary>是否先试稳定键（false = 先用原来的按名匹配，稳定键当兜底）。</summary>
        public static bool PreferStableKey = false;
        /// <summary>最后一级：骨架重建。关掉就退回"缺预制体 ⇒ 丢掉这个对象"。</summary>
        public static bool SkeletonFallback = true;

        static readonly Dictionary<string, Func<TemplateSpec, GameObject>> _factories
            = new Dictionary<string, Func<TemplateSpec, GameObject>>();

        public static int HitFactory, HitKey, HitScan, HitSkeleton, HitHierarchy, Miss;
        static readonly List<string> _missLog = new List<string>();
        const int MaxMissLog = 30;

        public static void ResetStats()
        {
            HitFactory = HitKey = HitScan = HitSkeleton = HitHierarchy = Miss = 0;
            _missLog.Clear();
        }

        /// <summary>
        /// 注册显式工厂。componentTypeKey 用 StableId.TypeKey(typeof(X))。
        /// 例：某个 mod 运行期造塔，它可以 TemplateRegistry.RegisterFactory(StableId.TypeKey(typeof(MyTower)), spec => ...)。
        /// 没有注册也能跑（走 ②③④）。
        /// </summary>
        public static void RegisterFactory(string componentTypeKey, Func<TemplateSpec, GameObject> factory)
        {
            if (string.IsNullOrEmpty(componentTypeKey) || factory == null) return;
            _factories[componentTypeKey] = factory;
            try { ModLog.I("[Template] 已注册工厂: " + componentTypeKey); } catch { }
        }

        public static int FactoryCount => _factories.Count;

        static string CleanName(string n)
        {
            if (string.IsNullOrEmpty(n)) return n;
            return n.Replace("(Clone)", "").Replace("(clone)", "").Trim();
        }

        // ---------------------------------------------------------------- 捕获

        /// <summary>从场上实例抓一份模板描述。semantic 可传游戏自己的语义键（塔名 / enemyType）。</summary>
        public static TemplateSpec Capture(GameObject go, string semantic)
        {
            var spec = new TemplateSpec();
            if (go == null) return spec;

            try
            {
                spec.RootName = CleanName(go.name);
                spec.Semantic = semantic;
                spec.Key = StableId.OfLocal(go);
                if (!string.IsNullOrEmpty(semantic))
                    spec.Key = spec.Key + StableId.Sep + "sem=" + semantic;
                spec.ChildCount = go.transform.childCount;

                var comps = go.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (c == null) continue;
                    spec.Components.Add(StableId.TypeKey(c.GetType()));
                }
            }
            catch (Exception e) { Log.Warn("模板捕获失败: " + e.Message); }

            return spec;
        }

        /// <summary>从 GameObjectSnap 的组件表造一份"仅类型"的模板描述（旧档 / 兜底用）。</summary>
        public static TemplateSpec FromSnap(GameObjectSnap snap, string semantic)
        {
            var spec = new TemplateSpec();
            if (snap == null) return spec;
            spec.RootName = snap.PrefabName;
            if (snap.Components != null)
                foreach (var c in snap.Components)
                    if (c != null && !string.IsNullOrEmpty(c.TypeName)) spec.Components.Add(c.TypeName);
            if (!string.IsNullOrEmpty(semantic)) spec.Key = "sem=" + semantic;
            return spec;
        }

        // ---------------------------------------------------------------- 重建

        /// <summary>只跑 ①②③（不造任何东西，只找现成资产）。</summary>
        public static GameObject RebuildLevels123(TemplateSpec spec, out string how)
        {
            how = null;
            if (!Enable || spec == null) { Miss++; return null; }

            // ① 显式工厂
            if (spec.Components != null)
                foreach (var tk in spec.Components)
                {
                    if (string.IsNullOrEmpty(tk)) continue;
                    if (!_factories.TryGetValue(tk, out var f)) continue;
                    try
                    {
                        var r = f(spec);
                        if (r != null) { HitFactory++; how = "factory:" + tk; return r; }
                    }
                    catch (Exception e) { Log.Warn("工厂异常 " + tk + ": " + e.Message); }
                }

            // ② 稳定身份键
            if (!string.IsNullOrEmpty(spec.Key))
            {
                try
                {
                    var o = StableId.ResolveLocal(spec.Key);
                    var go = o as GameObject;
                    if (go == null) { var c = o as Component; if (c != null) go = c.gameObject; }
                    if (go != null) { HitKey++; how = "stablekey"; return go; }
                }
                catch (Exception e) { Log.Warn("稳定键回找异常: " + e.Message); }
            }

            // ③ 形状匹配（组件类型集合）
            try
            {
                var go = ScanByShape(spec);
                if (go != null) { HitScan++; how = "shape"; return go; }
            }
            catch (Exception e) { Log.Warn("形状匹配异常: " + e.Message); }

            // ①②③ 都没命中 —— 交给调用方决定走「快照当模板」还是「骨架」
            return null;
        }

        /// <summary>
        /// 完整降级链：① 工厂 → ② 稳定键 → ③ 形状 → **快照当模板** → ④ 骨架。
        /// 「快照当模板」排在骨架之前：它能把子物体 + 引擎组件一起造出来，骨架只有根物体。
        /// </summary>
        public static GameObject ResolveTemplate(TemplateSpec spec, GameObjectSnap snap, out string how)
        {
            how = null;
            if (!Enable) { Miss++; return null; }

            var go = RebuildLevels123(spec, out how);
            if (go != null) return go;

            if (HierarchyBuilder.Enable && snap != null)
            {
                var h = HierarchyBuilder.Build(snap, out int missingComps);
                if (h != null) { HitHierarchy++; how = "hierarchy(缺组件=" + missingComps + ")"; return h; }
            }

            if (SkeletonFallback)
            {
                var k = Skeleton(spec);
                if (k != null) { HitSkeleton++; how = "skeleton"; return k; }
            }

            Miss++;
            if (_missLog.Count < MaxMissLog)
                _missLog.Add((spec != null && spec.RootName != null ? spec.RootName : "?") + " 组件数=" + (spec == null || spec.Components == null ? 0 : spec.Components.Count));
            return null;
        }

        /// <summary>兼容旧调用点 = ResolveTemplate(spec, null, out how)。</summary>
        public static GameObject Rebuild(TemplateSpec spec, out string how) => ResolveTemplate(spec, null, out how);

        static GameObject ScanByShape(TemplateSpec spec)
        {
            if (spec.Components == null || spec.Components.Count == 0) return null;

            var want = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in spec.Components) if (!string.IsNullOrEmpty(c)) want.Add(c);
            if (want.Count == 0) return null;

            string root = CleanName(spec.RootName);
            int scanned = 0;
            var all = Resources.FindObjectsOfTypeAll<GameObject>();
            foreach (var g in all)
            {
                if (g == null) continue;
                if (++scanned > 200000) break;                 // 硬上限：形状匹配是"稀有路径"，但不能因为场景物体多就提前放弃
                if (g.transform.parent != null) continue;      // 只看根
                if (g.scene.IsValid()) continue;               // 只看资产，不看场上实例

                bool nameOk = string.Equals(CleanName(g.name), root, StringComparison.Ordinal);
                Component[] comps;
                try { comps = g.GetComponents<Component>(); } catch { continue; }
                // 数量不一致又不是同名 ⇒ 不可能命中，先跳过（省掉建类型集合的开销）
                if (!nameOk && comps.Length != want.Count) continue;

                var got = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < comps.Length; i++)
                {
                    if (comps[i] == null) continue;
                    got.Add(StableId.TypeKey(comps[i].GetType()));
                }

                // 语义不同 ⇒ 根本不是同一个东西，形状再像也不认（实测：克隆改数据的塔就是这么被认错的）
                if (!string.IsNullOrEmpty(spec.Semantic))
                {
                    var candSem = StableId.SemanticOf(g);
                    if (!string.IsNullOrEmpty(candSem) && candSem != spec.Semantic) continue;
                }

                // 集合完全相同 = 结构孪生，直接认
                if (got.Count == want.Count && got.SetEquals(want)) return g;

                // 否则只在"名字也一致"时接受包含关系：
                //   实例通常比预制体多挂运行时组件（实测 ArrowTower 实例 6 个组件、预制体更少），
                //   所以 got ⊆ want 是最常见的正确情形；want ⊆ got 则对应"预制体比实例多"。
                if (nameOk && (got.IsSubsetOf(want) || want.IsSubsetOf(got))) return g;
            }
            return null;
        }

        /// <summary>
        /// 骨架重建：只按类型清单把物体造出来，字段全部交给后续 ApplyFields。
        /// 这不是"看起来对"，是**明确标注的降级路径**：视觉子物体不会自己出现，
        /// 但它至少让"运行期造出来的塔/敌"不至于整只从存档里蒸发。
        /// </summary>
        static GameObject Skeleton(TemplateSpec spec)
        {
            if (spec.Components == null || spec.Components.Count == 0) return null;

            string name = string.IsNullOrEmpty(spec.RootName) ? "Restored" : spec.RootName;
            GameObject go = null;
            try
            {
                go = new GameObject(name);
                foreach (var tk in spec.Components)
                {
                    var t = StableId.ParseTypeKey(tk);
                    if (t == null) continue;
                    if (t == typeof(Transform) || t == typeof(RectTransform)) continue;
                    if (!typeof(Component).IsAssignableFrom(t)) continue;
                    try { if (go.GetComponent(t) == null) go.AddComponent(t); }
                    catch (Exception e) { Log.Warn("骨架加组件失败 " + tk + ": " + e.Message); }
                }
                if (go.transform.childCount == 0 && spec.ChildCount > 0)
                    Log.Warn("骨架重建缺子物体: " + name + " 记录子物体数=" + spec.ChildCount + "（视觉可能不全）");
            }
            catch (Exception e)
            {
                Log.Warn("骨架重建失败: " + e.Message);
                if (go != null) try { UnityEngine.Object.Destroy(go); } catch { }
                return null;
            }
            return go;
        }

        // ---------------------------------------------------------------- 诊断

        public static string Diag()
        {
            var s = "模板 工厂=" + HitFactory + " 稳定键=" + HitKey + " 形状=" + HitScan
                    + " 快照模板=" + HitHierarchy + " 骨架=" + HitSkeleton + " 缺=" + Miss;
            if (_missLog.Count > 0) s += " 首个缺=" + _missLog[0];
            return s;
        }

        public static string MissDetail()
        {
            if (_missLog.Count == 0) return "-";
            return string.Join("; ", _missLog.ToArray());
        }
    }
}
