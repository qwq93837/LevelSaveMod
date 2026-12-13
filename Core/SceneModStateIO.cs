using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 场景里"既不是塔/敌人/子弹，也不在 Managers/ 下"的 mod 组件。
    /// 典型：MapPack 的 AzureMineRuntime —— 天蓝矿计数就写在它的 _amount 上，UI 那个数字就是它，
    /// 灰白里程的 AzureOre.Grant/TrySpend 也是反射读写同一个字段。
    /// 这类对象由地图脚本生成、不在塔的还原链里，之前读了档就只剩地图默认值。
    /// 这里按"层级路径 + 类型"归档它们的标量字段，读档后按路径写回去。
    /// </summary>
    public static class SceneModStateIO
    {
        [Serializable]
        public class SceneModSnap
        {
            public string Path;
            /// <summary>程序集限定类型键，避免不同 mod 的同名类型撞车。</summary>
            public string TypeKey;
            public string TypeName;
            public ValueSnap Fields;
            /// <summary>记这一帧所在的屏幕世界坐标：路径对不上时用它按「同类型 + 位置最近」回接。
            /// （实测月光族那几座塔抓的时候路径是 Cannon(Clone) 这种树根，读档后塔被重建、层级改名，路径必然落空）</summary>
            public float X;
            public float Y;
        }

        /// <summary>路径落空时按位置回接的容差（世界单位）。塔格是 1 单位一格，2 个格子内认为同一座。</summary>
        const float PosFallbackTolerance = 2f;
        static int _posFallbackHits;

        internal static int MaxSnaps = 300;
        static bool _loggedSnaps;

        static bool IsModComponent(Component c)
        {
            var t = c.GetType();
            var asm = t.Assembly.GetName().Name ?? "";
            if (asm == "Assembly-CSharp" || asm.StartsWith("UnityEngine") || asm.StartsWith("Unity.")) return false;
            if (asm == "LevelSaveMod") return false;
            if (t.Namespace != null && (t.Namespace.StartsWith("UnityEngine") || t.Namespace.StartsWith("DG.Tweening") || t.Namespace.StartsWith("DamageNumbersPro"))) return false;
            return true;
        }

        internal static string PathOf(Transform t)
        {
            var s = t.name;
            while (t.parent != null) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        /// <summary>塔/敌/子弹/刷怪点/管理器 都有各自的还原路径，这里不重复拍。</summary>
        static bool CoveredByOthers(Transform t)
        {
            if (t == null) return true;
            var path = PathOf(t);
            if (path.StartsWith("Managers")) return true;
            if (path.Contains("/spawns/") || path.StartsWith("spawns/")) return true;
            for (var cur = t; cur != null; cur = cur.parent)
            {
                var cs = cur.GetComponents<Component>();
                foreach (var c in cs)
                {
                    if (c == null) continue;
                    var n = c.GetType().Name;
                    if (n.Contains("Tower") || n.Contains("Enemy") || n.Contains("Bullet") || n.Contains("Spawnpoint")) return true;
                }
            }
            return false;
        }

        public static List<SceneModSnap> Capture()
        {
            var list = new List<SceneModSnap>();
            try
            {
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
            if (list.Count >= MaxSnaps)
            {
                if (!_loggedSnaps) { _loggedSnaps = true; ModLog.I("[场景mod] 快照条数到达上限 " + MaxSnaps + "（配置 Advanced/SceneModMaxSnaps 可调大）"); }
                continue;
            }
                    if (!IsModComponent(mb)) continue;
                    if (CoveredByOthers(mb.transform)) continue;
                    var fields = UniversalSerializer.Capture(mb);
                    if (fields == null || fields.Kind == VKind.Null) continue;
                    list.Add(new SceneModSnap
                    {
                        Path = PathOf(mb.transform),
                        TypeKey = StableId.TypeKey(mb.GetType()),
                        TypeName = mb.GetType().Name,
                        Fields = fields,
                        X = mb.transform.position.x,
                        Y = mb.transform.position.y,
                    });
                }
            }
            catch (Exception e) { ModLog.W("[场景mod] 抓取失败: " + e.Message); }
            if (list.Count > 0)
                ModLog.I("[场景mod] 抓到 " + list.Count + " 个组件：" + string.Join(", ", list.ConvertAll(x => x.Path + "(" + x.TypeName + ")").GetRange(0, Math.Min(6, list.Count)).ToArray()));
            return list;
        }

        public static void Apply(List<SceneModSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            int ok = 0, miss = 0, hud = 0;
            var missNames = new List<string>();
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
                    var t = StableId.ParseTypeKey(s.TypeKey);
                    Component c = null;
                    if (index.TryGetValue(s.Path, out var go) && go != null)
                        c = t != null ? go.GetComponent(t) : go.GetComponent(s.TypeName);

                    // 路径落空：按「同组件类型 + 位置最近」回接（读档后塔会被重建、层级改名）
                    if (c == null)
                    {
                        Component best = null; float bestD = float.MaxValue;
                        foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                        {
                            if (mb == null) continue;
                            if (t != null ? !t.IsInstanceOfType(mb) : mb.GetType().Name != s.TypeName) continue;
                            float d = ((Vector2)mb.transform.position - new Vector2(s.X, s.Y)).sqrMagnitude;
                            if (d < bestD && d <= PosFallbackTolerance * PosFallbackTolerance) { bestD = d; best = mb; }
                        }
                        if (best != null) { c = best; _posFallbackHits++; missNames.Add(s.Path + "(" + s.TypeName + ") 路径落空→按位置回接"); }
                    }
                    if (c == null) { miss++; missNames.Add(s.Path + "(" + s.TypeName + ") 路径落空且附近找不到"); continue; }
                    try { if (s.Fields != null) { UniversalSerializer.Restore(c, s.Fields); ok++; } } catch (Exception ex) { miss++; missNames.Add(s.Path + "(" + s.TypeName + ") 还原抛 " + ex.GetType().Name); }
                    // 数值写回去了，UI 上的数字要重新算一遍：很多 mod 的 HUD 是缓存文本。
                    foreach (var m in c.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.GetParameters().Length != 0) continue;
                        if (m.Name != "UpdateHud" && m.Name != "RefreshHud" && m.Name != "Refresh") continue;
                        try { m.Invoke(c, null); hud++; } catch { }
                        break;
                    }
                }
            }
            catch (Exception e) { ModLog.W("[场景mod] 还原失败: " + e.Message); }
            ModLog.I("[场景mod] 还原 成功=" + ok + " 缺=" + miss + " HUD刷新=" + hud
                + (_posFallbackHits > 0 ? " 位置回接=" + _posFallbackHits : "")
                + (missNames.Count > 0 ? "｜" + string.Join("；", missNames.ToArray()) : ""));
            _posFallbackHits = 0;
        }
    }
}
