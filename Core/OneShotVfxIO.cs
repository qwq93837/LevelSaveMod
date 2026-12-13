using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 一次性特效对象（不是粒子系统、也不是 LineVFX 连线）。
    /// 典型：法术塔(WitchTower) 那个"会旋转的十字架"—— 它由
    /// <c>VFXManager.InitVFX(VFXData.damageVFX, pos, dir)</c> 从池子里取出来摆一次，
    /// 不在 Bullet 体系里，所以以前存档完全不收：读档后它就不见了。
    ///
    /// 这里按"VFXConfig 里登记过的 prefab 名"做白名单，把场上活着的这类实例捞下来：
    /// prefab 名 + 位置 + 旋转 + 缩放 + 各组件字段。还原时再从池子取同一 prefab 摆回去。
    ///
    /// ★ 还带一根保险丝：这类对象靠自己的脚本/补间决定什么时候消失，
    ///   补间在读档时是断的，所以还原出来的实例最多活 <see cref="KeepSeconds"/> 秒，
    ///   到点由我们收走 —— 否则又会变成"特效永远挂在屏幕上"。
    /// </summary>
    public static class OneShotVfxIO
    {
        public const float KeepSeconds = 2.5f;

        /// <summary>总开关（配置 Advanced/SaveOneShotVfx）。这一块还在验证，默认关。</summary>
        public static bool Enabled;
    

        [Serializable]
        public class Item
        {
            public string PrefabName;
            public float X, Y, Z;
            public float QX, QY, QZ, QW;
            public float ScaleX = 1f, ScaleY = 1f, ScaleZ = 1f;
            public List<ComponentSnap> Components = new List<ComponentSnap>();
        }

        static readonly Dictionary<GameObject, float> _spawned = new Dictionary<GameObject, float>();

        static HashSet<string> _white;

        static string BaseName(string n)
        {
            if (string.IsNullOrEmpty(n)) return "";
            n = n.Replace("(Clone)", "").Trim();
            int i = n.LastIndexOf('/');
            if (i >= 0) n = n.Substring(i + 1);
            return n;
        }

        /// <summary>VFXConfig 里登记过的 prefab 名（GameObject 字段 + 数组/List）。</summary>
        static HashSet<string> White()
        {
            if (_white != null) return _white;
            _white = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var mgr = Singleton<VFXManager>.Instance;
                var cfg = mgr != null ? mgr.VFXData : null;
                if (cfg == null) return _white;
                foreach (var f in cfg.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    object v = null;
                    try { v = f.GetValue(cfg); } catch { continue; }
                    var go = v as GameObject;
                    if (go != null) { _white.Add(BaseName(go.name)); continue; }
                    var arr = v as System.Collections.IEnumerable;
                    if (arr == null || v is string) continue;
                    foreach (var e in arr)
                    {
                        var g2 = e as GameObject;
                        if (g2 != null) _white.Add(BaseName(g2.name));
                    }
                }
            }
            catch (Exception e) { ModLog.W("[一次性特效] 白名单构建失败: " + e.Message); }

            // 还得算上"塔自己身上挂的特效 prefab"：法术塔那个旋转十字架是
            // WitchTower.damageVFX（塔组件上的 GameObject 字段），不在 VFXConfig 里。
            // 泛化做法：场上任何 Tower / Enemy / Bullet 组件上，名字里带 vfx 的 GameObject 字段都收进白名单。
            try
            {
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    if (!(mb is Tower) && !(mb is Enemy) && !(mb is Bullet)) continue;
                    foreach (var f in mb.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (!f.Name.ToLowerInvariant().Contains("vfx")) continue;
                        object v = null;
                        try { v = f.GetValue(mb); } catch { continue; }
                        var go = v as GameObject;
                        if (go != null) { _white.Add(BaseName(go.name)); continue; }
                        var arr = v as System.Collections.IEnumerable;
                        if (arr == null || v is string) continue;
                        foreach (var e in arr)
                        {
                            var g2 = e as GameObject;
                            if (g2 != null) _white.Add(BaseName(g2.name));
                        }
                    }
                }
            }
            catch { }
            return _white;
        }

        static bool IsVfxInstance(GameObject go)
        {
            if (go == null) return false;
            if (go.GetComponent<ParticleSystem>() != null) return false;     // 粒子走 VFSCapture
            if (go.GetComponentInChildren<LineVFX>(true) != null) return false;
            if (go.GetComponent<Bullet>() != null) return false;
            if (go.GetComponent<Tower>() != null) return false;
            if (go.GetComponent<Enemy>() != null) return false;
            if (go.GetComponent<Canvas>() != null) return false;             // 别把界面存进去
            if (go.transform.parent != null && go.transform.parent.GetComponentInParent<Canvas>() != null) return false;
            return White().Contains(BaseName(go.name));
        }

        public static List<Item> Capture()
        {
            var list = new List<Item>();
            if (!Enabled) return list;
            try
            {
                // 优先用"打了标记的实例"（由 VFXManager.InitVFX 生成的那些，见 VfxSpawnRegistry），
                // 名字白名单只当兜底 —— 名字会撞（法术塔的十字架 prefab 就叫 WitchTower）。
                var roots = VfxSpawnRegistry.MarkedRoots();
                var white = White();
                if (roots.Count == 0) roots = null;
                if (roots == null && white.Count == 0) return list;
                var candidates = new List<GameObject>();
                if (roots != null) candidates.AddRange(roots);
                else
                    foreach (var mr in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
                        if (mr != null && mr.gameObject.activeInHierarchy && IsVfxInstance(mr.gameObject)) candidates.Add(mr.gameObject);

                foreach (var go in candidates)
                {
                    if (go == null || !go.activeInHierarchy) continue;
                    var it = new Item
                    {
                        PrefabName = BaseName(go.name),
                        X = go.transform.position.x,
                        Y = go.transform.position.y,
                        Z = go.transform.position.z,
                        QX = go.transform.rotation.x,
                        QY = go.transform.rotation.y,
                        QZ = go.transform.rotation.z,
                        QW = go.transform.rotation.w,
                        ScaleX = go.transform.localScale.x,
                        ScaleY = go.transform.localScale.y,
                        ScaleZ = go.transform.localScale.z,
                    };
                    foreach (var c in go.GetComponents<Component>())
                    {
                        if (c == null) continue;
                        var tn = c.GetType().Name;
                        if (tn == "Transform" || tn.EndsWith("Renderer") || tn.EndsWith("Filter")) continue;
                        try
                        {
                            var vs = UniversalSerializer.Capture(c);
                            if (vs != null) it.Components.Add(new ComponentSnap { TypeName = tn, TypeKey = c.GetType().FullName, Fields = vs });
                        }
                        catch { }
                    }
                    list.Add(it);
                }
                // 同一 prefab 太多时只留最近的若干，避免爆量（爆炸特效一炸一大片）
                if (list.Count > 40) list = list.Take(40).ToList();
            }
            catch (Exception e) { ModLog.W("[一次性特效] 抓取失败: " + e.Message); }
            if (list.Count > 0)
                ModLog.I("[一次性特效] 抓到 " + list.Count + " 个：" +
                    string.Join(", ", list.GroupBy(x => x.PrefabName).Select(g => g.Key + "×" + g.Count()).ToArray()));
            return list;
        }

        public static void Restore(List<Item> list)
        {
            if (!Enabled || list == null || list.Count == 0) return;
            int ok = 0;
            var miss = new Dictionary<string, int>();
            foreach (var it in list)
            {
                var prefab = VFSRestore.FindVfxPrefab(it.PrefabName);
                if (prefab == null) { miss[it.PrefabName] = (miss.TryGetValue(it.PrefabName, out var c0) ? c0 : 0) + 1; continue; }
                GameObject go = null;
                try
                {
                    var pool = Singleton<PoolManager>.Instance;
                    go = pool != null ? pool.GetObject(prefab) : UnityEngine.Object.Instantiate(prefab);
                    if (go == null) { miss[it.PrefabName] = 1; continue; }
                    go.transform.position = new Vector3(it.X, it.Y, it.Z);
                    go.transform.rotation = new Quaternion(it.QX, it.QY, it.QZ, it.QW);
                    go.transform.localScale = new Vector3(it.ScaleX, it.ScaleY, it.ScaleZ);
                    foreach (var cs in it.Components)
                    {
                        var comp = go.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().Name == cs.TypeName);
                        if (comp == null) continue;
                        try { UniversalSerializer.Restore(comp, cs.Fields); } catch { }
                    }
                    _spawned[go] = Time.time;
                    ok++;
                }
                catch (Exception e) { miss["异常:" + e.GetType().Name] = 1; }
            }
            ModLog.I("[一次性特效] 还原 " + ok + "/" + list.Count
                + (miss.Count > 0 ? "｜缺 " + string.Join("，", miss.Select(kv => kv.Key + "×" + kv.Value).ToArray()) : "")
                + "（还原出来的最多活 " + KeepSeconds + " 秒）");
        }

        /// <summary>保险丝：还原出来的一次性特效到点就收走，别让它一直挂在画面上。</summary>
        public static void Tick()
        {
            if (_spawned.Count == 0) return;
            float now = Time.time;
            List<GameObject> gone = null;
            foreach (var kv in _spawned)
            {
                if (kv.Key == null) (gone ??= new List<GameObject>()).Add(kv.Key);
                else if (now - kv.Value > KeepSeconds) (gone ??= new List<GameObject>()).Add(kv.Key);
            }
            if (gone == null) return;
            foreach (var go in gone)
            {
                _spawned.Remove(go);
                if (go == null) continue;
                try
                {
                    var pool = Singleton<PoolManager>.Instance;
                    if (pool != null) pool.PushObject(go); else UnityEngine.Object.Destroy(go);
                }
                catch { }
            }
        }
    }
}
