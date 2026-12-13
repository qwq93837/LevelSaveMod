using System;
using System.Collections.Generic;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 稳定身份键（Stable ID）—— 取代"按资源名 / 预制体名回找"。
    ///
    /// 口径（用户指定）：章节名 + 关卡名 + asset + 类型全名；实际实现再加一段"语义ID"。
    ///   键 = 章节 ⟂ 关卡 ⟂ asset ⟂ 类型(程序集|全名) ⟂ 语义ID
    ///
    /// 为什么这么定（依据：MOKON-GUI适配手法.md）：
    ///  · 章节/关卡：MapMod 的 LevelDataGroup_SO 就用 levelChapterNameText + levelNameKey 定身份，
    ///    游戏与 mod 共用这一套 ⇒ 是我们能拿到的最稳的一层。
    ///  · asset：同名的"塔.prefab"可能来自不同 bundle（两个 mod 各带一个），只按名字必然串号。
    ///  · 类型(程序集|全名)：不同程序集可以定义同名类型，只记 FullName 不够
    ///    （现状 ComponentSnap.TypeName 就只存了 FullName）。
    ///  · 语义ID：塔用 towerData.towerName、敌用 enemyData.enemyType、关卡用 levelNameKey ——
    ///    这些是**游戏自己的键**，不是资源名；MOKON-GUI 靠的正是"认游戏自己的结构"。
    ///
    /// 两种形态：
    ///  · Of(o)      —— 含章节/关卡，用于"关卡内的对象身份"（场景对象、稳定键落盘）
    ///  · OfLocal(o) —— 不含章节/关卡，用于 prefab / ScriptableObject 引用（跨关卡要能找回）
    /// 全部方法都吞异常：身份键永远不能把一次存档搞挂。
    /// </summary>
    public static class StableId
    {
        public const char Sep = '\u241F';      // ␟ 单元分隔符，正常名字里不会出现
        public const string None = "-";

        // ---------------------------------------------------------------- 关卡上下文

        static LevelDataGroup_SO CurGroup()
        {
            try { return Singleton<GameManager>.Instance?.currentLevelDataGroup; }
            catch { return null; }
        }

        public static string Chapter()
        {
            try
            {
                var g = CurGroup();
                return g == null ? None : Clean(g.levelChapterNameText);
            }
            catch { return None; }
        }

        public static string Level()
        {
            try
            {
                var g = CurGroup();
                if (g == null) return None;
                // 优先级：MapMod 的 levelNameKey > 关卡资源名（LevelData_SO.name，实测分支关卡就靠它）
                //        > 组资源名 > 组显示名
                try { if (!string.IsNullOrEmpty(g.levelNameKey)) return Clean(g.levelNameKey); } catch { }
                try
                {
                    var cur = Singleton<GameManager>.Instance?.currentLevelData;
                    if (cur != null && !string.IsNullOrEmpty(cur.name)) return Clean(cur.name);
                }
                catch { }
                if (!string.IsNullOrEmpty(g.name)) return Clean(g.name);
                return Clean(g.levelNameText);
            }
            catch { return None; }
        }

        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return None;
            return s.IndexOf(Sep) >= 0 ? s.Replace(Sep, '?') : s;
        }

        // ---------------------------------------------------------------- asset 来源

        static Dictionary<int, string> _assetOf;

        /// <summary>关卡切换 / 新 bundle 载入后调用，下一次取值重建索引。</summary>
        public static void InvalidateAssetIndex() { _assetOf = null; }

        /// <summary>单个 bundle 允许扫描的资产上限：塔配置编辑器 78 MB 那种包直接跳过，
        /// 不能为了身份键把内存打爆（§0.6 的教训）。</summary>
        const int MaxAssetsPerBundle = 4000;

        static void EnsureAssetIndex()
        {
            if (_assetOf != null) return;
            _assetOf = new Dictionary<int, string>();
            try
            {
                foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (b == null) continue;
                    string bn = null;
                    try { bn = b.name; } catch { }
                    if (string.IsNullOrEmpty(bn)) bn = "bundle";
                    int n = 0;
                    try { var names = b.GetAllAssetNames(); n = names == null ? 0 : names.Length; } catch { }
                    if (n > MaxAssetsPerBundle) continue;
                    UnityEngine.Object[] objs = null;
                    try { objs = b.LoadAllAssets(); } catch { }
                    if (objs == null) continue;
                    for (int i = 0; i < objs.Length; i++)
                    {
                        var o = objs[i];
                        if (o == null) continue;
                        int id = 0;
                        try { id = o.GetInstanceID(); } catch { continue; }
                        if (!_assetOf.ContainsKey(id)) _assetOf[id] = bn + "/" + o.name;
                    }
                }
            }
            catch (Exception e) { Log.Warn("asset 索引失败: " + e.Message); }
        }

        /// <summary>对象来自哪个 asset：bundle 路径优先；主包/Resources 里的返回 "core"（如实标注"取不到路径"，不假装知道）。</summary>
        public static string AssetOf(UnityEngine.Object o)
        {
            if (o == null) return None;
            try
            {
                EnsureAssetIndex();
                if (_assetOf != null && _assetOf.TryGetValue(o.GetInstanceID(), out var p)) return Clean(p);
            }
            catch { }
            return "core";
        }

        /// <summary>对象是否来自某个（第三方）asset bundle —— 用来判断"这是不是 mod 带进来的东西"。</summary>
        public static bool FromBundle(UnityEngine.Object o) => AssetOf(o) != "core" && AssetOf(o) != None;

        // ---------------------------------------------------------------- 类型

        /// <summary>类型键 = "程序集短名|全名"。只存 FullName 会在两个 mod 定义同名类型时撞车。</summary>
        public static string TypeKey(Type t)
        {
            if (t == null) return None;
            string asm = None;
            try { asm = t.Assembly.GetName().Name; } catch { }
            try { return Clean(asm + "|" + (t.FullName ?? t.Name)); }
            catch { return Clean(asm + "|" + t.Name); }
        }

        /// <summary>"程序集短名|全名" → Type。找不到返回 null（绝不抛）。</summary>
        public static Type ParseTypeKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key == None || key == "core") return null;
            try
            {
                int bar = key.IndexOf('|');
                if (bar <= 0 || bar >= key.Length - 1) return null;
                string asm = key.Substring(0, bar);
                string full = key.Substring(bar + 1);

                try
                {
                    var t0 = Type.GetType(full + ", " + asm, false);
                    if (t0 != null) return t0;
                }
                catch { }

                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (a.GetName().Name != asm) continue;
                        var t = a.GetType(full, false);
                        if (t != null) return t;
                    }
                    catch { }
                }
                try { return Type.GetType(full, false); } catch { }
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------------- 语义ID

        /// <summary>游戏自己的身份字段优先；都没有才退到资源名（退到资源名时前面留 "~" 标记，便于诊断）。</summary>
        public static string SemanticOf(UnityEngine.Object o)
        {
            if (o == null) return None;
            try
            {
                var go = o as GameObject;
                if (go == null)
                {
                    var c = o as Component;
                    if (c != null) go = c.gameObject;
                }

                if (go != null)
                {
                    var tw = go.GetComponent<Tower>();
                    if (tw == null) tw = go.GetComponentInChildren<Tower>(true);
                    if (tw != null && tw.TowerData != null && !string.IsNullOrEmpty(tw.TowerData.towerName))
                        return Clean(tw.TowerData.towerName);            // 游戏自己的塔键

                    var en = go.GetComponent<Enemy>();
                    if (en == null) en = go.GetComponentInChildren<Enemy>(true);
                    if (en != null && en.enemyData != null)
                    {
                        var et = en.enemyData.enemyType;
                        var dn = en.enemyData.name;
                        if (!string.IsNullOrEmpty(et) && !string.IsNullOrEmpty(dn) && et != dn)
                            return Clean(et + "|" + dn);                  // 游戏自己的敌人键
                        if (!string.IsNullOrEmpty(et)) return Clean(et);
                        if (!string.IsNullOrEmpty(dn)) return Clean(dn);
                    }
                }

                if (o is LevelDataGroup_SO g)
                {
                    try { if (!string.IsNullOrEmpty(g.levelNameKey)) return Clean(g.levelNameKey); } catch { }
                    return Clean(g.levelChapterNameText + "/" + g.levelNameText);
                }
            }
            catch { }

            string nm = null;
            try { nm = o.name; } catch { }
            return "~" + Clean(nm);       // ~ = 退到资源名了（诊断可见）
        }

        // ---------------------------------------------------------------- 组键

        public static string Of(UnityEngine.Object o)
        {
            if (o == null) return None;
            string type;
            try { type = TypeKey(o.GetType()); } catch { type = None; }
            return Chapter() + Sep + Level() + Sep + AssetOf(o) + Sep + type + Sep + SemanticOf(o);
        }

        public static string OfLocal(UnityEngine.Object o)
        {
            if (o == null) return None;
            string type;
            try { type = TypeKey(o.GetType()); } catch { type = None; }
            return AssetOf(o) + Sep + type + Sep + SemanticOf(o) + Sep + Clean(SafeName(o));
        }

        static string SafeName(UnityEngine.Object o)
        {
            try { return o == null ? None : o.name; } catch { return None; }
        }

        public static bool IsLocalKey(string key) => !string.IsNullOrEmpty(key) && key != None && key.IndexOf(Sep) >= 0;

        /// <summary>
        /// 弱键 = 语义段退化成"~名字"或空。实测教训：运行期 CreateInstance 出来的 TowerData_SO
        /// 连 name 都是空的，一堆空名 SO 的语义段全撞成 "~-"，按弱键回找会**认错对象**
        /// （把假塔的数据认成别座塔的数据）。弱键必须让位给"按字段重建"。
        /// </summary>
        public static bool IsWeakKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            var parts = key.Split(Sep);
            if (parts.Length < 3) return true;
            var sem = parts[2];
            if (string.IsNullOrEmpty(sem) || sem == None) return true;

            // 判定标准只看「名字段拿不拿得到」：
            //  · 有名字 ⇒ 哪怕语义段是退化的 "~名字"，也是可回找的（实测误判过一次：
            //    "~ArrowTowerData" 被当成弱键 ⇒ 连真资产的数据都被内联复制，白白多出一份，还丢了资产同一性）
            //  · 没名字 ⇒ 真的无法区分（实测：运行期 CreateInstance 的 TowerData_SO 连 name 都是空的）
            if (parts.Length <= 3) return true;
            var nm = parts[3];
            if (string.IsNullOrEmpty(nm) || nm == None) return true;
            return false;
        }

        // ---------------------------------------------------------------- 回找

        static readonly Dictionary<string, UnityEngine.Object> _cache = new Dictionary<string, UnityEngine.Object>();
        static readonly HashSet<string> _missed = new HashSet<string>();

        public static int CacheCount => _cache.Count;
        public static int MissCount => _missed.Count;

        public static void ResetCache() { _cache.Clear(); _missed.Clear(); }

        /// <summary>
        /// 按 OfLocal 键回找对象（prefab / ScriptableObject / 场景实例）。
        /// 优先取"不在场景里"的资产；只有资产找不到才退到场景里的根物体（与旧行为一致）。
        /// </summary>
        public static UnityEngine.Object ResolveLocal(string key)
        {
            if (!IsLocalKey(key)) return null;
            if (_cache.TryGetValue(key, out var hit)) return hit;
            if (_missed.Contains(key)) return null;

            var parts = key.Split(Sep);
            if (parts.Length < 3) { _missed.Add(key); return null; }

            string asset = parts[0], typeKey = parts[1], sem = parts[2];
            string nm = parts.Length > 3 ? parts[3] : null;

            var t = ParseTypeKey(typeKey);
            if (t == null) { _missed.Add(key); return null; }

            UnityEngine.Object sceneHit = null;
            try
            {
                foreach (var o in Resources.FindObjectsOfTypeAll(t))
                {
                    if (o == null) continue;
                    if (!string.Equals(SemanticOf(o), sem)) continue;

                    // 资产（prefab / SO）优先
                    var go = o as GameObject;
                    if (go != null)
                    {
                        if (go.scene.IsValid()) { if (sceneHit == null) sceneHit = o; continue; }
                        _cache[key] = o; return o;
                    }
                    var c = o as Component;
                    if (c != null && c.gameObject.scene.IsValid()) { if (sceneHit == null) sceneHit = o; continue; }

                    _cache[key] = o; return o;
                }

                // 语义对不上时退到名字（旧的按名匹配就是退到这里）
                if (!string.IsNullOrEmpty(nm) && nm != None)
                {
                    foreach (var o in Resources.FindObjectsOfTypeAll(t))
                    {
                        if (o == null) continue;
                        if (SafeName(o) != nm) continue;
                        var go = o as GameObject;
                        if (go != null && go.scene.IsValid()) { if (sceneHit == null) sceneHit = o; continue; }
                        var c = o as Component;
                        if (c != null && c.gameObject.scene.IsValid()) { if (sceneHit == null) sceneHit = o; continue; }
                        _cache[key] = o; return o;
                    }
                }
            }
            catch { }

            if (sceneHit != null) return sceneHit;    // 不入缓存：场景克隆不代表任何确定实例
            _missed.Add(key);
            return null;
        }

        /// <summary>诊断串：命中/未命中 + 一个样例，用来判断"接进来的 mod 有没有被认出来"。</summary>
        public static string Diag()
        {
            return "键命中=" + _cache.Count + " 键未命中=" + _missed.Count;
        }
    }

    /// <summary>日志薄封装：Core 里各文件都可能用到，集中一处避免到处 null 检查。</summary>
    internal static class Log
    {
        public static void Warn(string m) { try { ModLog.W("[StableId] " + m); } catch { } }
        public static void Info(string m) { try { ModLog.I("[StableId] " + m); } catch { } }
    }
}
