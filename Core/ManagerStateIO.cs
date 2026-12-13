using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 挂在管理器上的 mod 组件（实测灰白里程把 HighPlatformDeferredRefresh 挂在
    /// Managers/MapManager/MapTowerManager 上）。它们不随任何塔/敌人/子弹走，
    /// 归档里没有它们 ⇒ 读档后"塔行为对、管理器旁表丢"，于是出现只在该 mod 里才有的怪现象。
    /// 这里只抓 mod 程序集里的组件，字段照 UniversalSerializer 走，路径按层级名对回去。
    /// </summary>
    public static class ManagerStateIO
    {
        [Serializable]
        public class ManagerCompSnap
        {
            public string Path;
            public List<ComponentSnap> Components;
        }

        static bool IsModComponent(Component c)
        {
            var t = c.GetType();
            var asm = t.Assembly.GetName().Name ?? "";
            if (asm == "Assembly-CSharp" || asm.StartsWith("UnityEngine") || asm.StartsWith("Unity.")) return false;
            if (t.Namespace != null && (t.Namespace.StartsWith("UnityEngine") || t.Namespace.StartsWith("DG.Tweening") || t.Namespace.StartsWith("DamageNumbersPro"))) return false;
            if (asm == "LevelSaveMod") return false;
            return true;
        }

        static string PathOf(Transform t)
        {
            var s = t.name;
            while (t.parent != null) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        public static List<ManagerCompSnap> Capture()
        {
            var list = new List<ManagerCompSnap>();
            try
            {
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    var path = PathOf(mb.transform);
                    if (!path.StartsWith("Managers")) continue;
                    if (!IsModComponent(mb)) continue;
                    var go = mb.gameObject;
                    var comps = new List<ComponentSnap>();
                    foreach (var c in go.GetComponents<Component>())
                    {
                        if (c == null || !IsModComponent(c)) continue;
                        var cs = new ComponentSnap { TypeName = c.GetType().Name, TypeKey = StableId.TypeKey(c.GetType()) };
                        try { cs.Fields = UniversalSerializer.Capture(c); } catch { }
                        comps.Add(cs);
                    }
                    if (comps.Count == 0) continue;
                    list.Add(new ManagerCompSnap { Path = path, Components = comps });
                }
            }
            catch (Exception e) { ModLog.W("[管理器] 抓取失败: " + e.Message); }
            if (list.Count > 0) ModLog.I("[管理器] 抓到 mod 组件 " + list.Count + " 组：" + string.Join(", ", list.Select(x => x.Path + "(" + x.Components.Count + ")")));
            return list;
        }

        public static void Apply(List<ManagerCompSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            int ok = 0, miss = 0;
            try
            {
                var index = new Dictionary<string, GameObject>();
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    var p = PathOf(mb.transform);
                    if (!index.ContainsKey(p)) index[p] = mb.gameObject;
                }
                foreach (var s in snaps)
                {
                    if (!index.TryGetValue(s.Path, out var go) || go == null) { miss++; continue; }
                    foreach (var cs in s.Components)
                    {
                        var t = StableId.ParseTypeKey(cs.TypeKey);
                        if (t == null) { miss++; continue; }
                        var c = go.GetComponent(t);
                        if (c == null) { try { c = go.AddComponent(t); } catch { } }
                        if (c == null) { miss++; continue; }
                        try { if (cs.Fields != null) UniversalSerializer.Restore(c, cs.Fields); ok++; } catch { miss++; }
                    }
                }
            }
            catch (Exception e) { ModLog.W("[管理器] 还原失败: " + e.Message); }
            ModLog.I("[管理器] 还原 mod 组件 成功=" + ok + " 缺=" + miss);
        }
    }
}
