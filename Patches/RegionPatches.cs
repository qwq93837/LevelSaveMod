using System;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 区域激活（LevelBuff_Move*Bound.OnWeatherEnter）会把可玩区域往外挪，读档时关卡重进天气
    /// 就会把这个"挪"的动作重放一遍 —— 玩家看到地图缩放/位移。这里：
    /// ① 还原期间直接跳过（不许重放）；② 平时把"挪之前/挪之后"的真实数值记进日志，
    ///    拿到这些数才能在还原时一步到位地摆好，而不是靠动画。
    /// </summary>
    internal static class RegionPatches
    {
        static int _logged;

        internal static void Install(Harmony h)
        {
            var asm = typeof(GameManager).Assembly;
            int n = 0;
            foreach (var t in asm.GetTypes())
            {
                if (!t.Name.StartsWith("LevelBuff_Move") || !t.Name.EndsWith("Bound")) continue;
                var m = t.GetMethod("OnWeatherEnter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) continue;
                try
                {
                    h.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(RegionPatches), nameof(Prefix))),
                                postfix: new HarmonyMethod(AccessTools.Method(typeof(RegionPatches), nameof(Postfix))));
                    n++;
                }
                catch (Exception e) { ModLog.W("[区域] 挂 " + t.Name + " 失败: " + e.Message); }
            }
            ModLog.I("[区域] 已监听 区域边界事件 " + n + " 个");
        }

        static bool Prefix(object __instance)
        {
            var t = __instance?.GetType()?.Name ?? "?";
            ModLog.I("[区域] " + t + ".OnWeatherEnter 进 · " + Snapshot());
            if (Core.SlotLoader.SuppressRegion)
            {
                ModLog.I("[区域] 还原中 ⇒ 跳过 " + t + ".OnWeatherEnter（不重放区域激活）");
                return false;
            }
            return true;
        }

        static void Postfix(object __instance)
        {
            var t = __instance?.GetType()?.Name ?? "?";
            if (_logged < 12) { _logged++; ModLog.I("[区域] " + t + ".OnWeatherEnter 出 · " + Snapshot()); }
        }

        /// <summary>跟"可玩区域/镜头"有关的那几个数，紧凑打一行。</summary>
        public static string Snapshot()
        {
            var sb = new StringBuilder();
            try
            {
                var md = Singleton<MapDataManager>.Instance;
                if (md != null)
                    foreach (var f in md.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        var n = f.Name.ToLowerInvariant();
                        if (!(n.Contains("width") || n.Contains("height") || n.Contains("bound") || n.Contains("min") || n.Contains("max") || n.Contains("offset"))) continue;
                        object v; try { v = f.GetValue(md); } catch { continue; }
                        if (v is float || v is int || v is Vector2 || v is Vector3) sb.Append("md." + f.Name + "=" + v + " ");
                    }
                var cam = Camera.main;
                if (cam != null) sb.Append("cam=" + cam.transform.position + "/" + (cam.orthographic ? cam.orthographicSize.ToString("0.##") : "-"));
                var cams = UnityEngine.Object.FindObjectsOfType<MonoBehaviour>().Where(b => b != null && b.GetType().Name.ToLowerInvariant().Contains("camera")).Take(4).ToArray();
                foreach (var c in cams)
                    foreach (var f in c.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        object v; try { v = f.GetValue(c); } catch { continue; }
                        if (!(v is float || v is int || v is Vector2 || v is Vector3)) continue;
                        var n = f.Name.ToLowerInvariant();
                        if (!(n.Contains("bound") || n.Contains("min") || n.Contains("max") || n.Contains("size") || n.Contains("zoom"))) continue;
                        sb.Append(c.GetType().Name + "." + f.Name + "=" + v + " ");
                    }
            }
            catch (Exception e) { sb.Append("? " + e.Message); }
            return sb.ToString();
        }
    }
}
