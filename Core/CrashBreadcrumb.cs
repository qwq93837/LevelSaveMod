using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 崩溃面包屑：原生崩溃拿不到 C# 栈，就自己记"最后一个进去/出来的方法"。
    /// 原理：给塔/管理器这些每帧都会跑的方法挂前后缀，把名字塞进内存环形缓冲；
    /// 每帧把缓冲整体覆写到 _崩溃面包屑.txt（AutoFlush）。游戏崩掉时文件里留下的
    /// 就是崩溃前那一小段调用序列，最后一行就是"进去没出来"的那个方法。
    /// </summary>
    internal static class CrashBreadcrumb
    {
        internal static bool Enabled;

        internal static int Capacity = 240;
        static readonly Queue<string> _buf = new Queue<string>(264);
        static int _frame = -1;
        static string PathFile
        {
            get { return System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "_崩溃面包屑.txt"); }
        }

        internal static void Mark(string what)
        {
            if (!Enabled) return;
            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                _buf.Enqueue("---- 帧 " + _frame + " ----");
            }
            _buf.Enqueue(Time.frameCount + " " + what);
            while (_buf.Count > Capacity) _buf.Dequeue();
        }

        internal static void Flush()
        {
            if (!Enabled) return;
            try
            {
                var sb = new StringBuilder();
                foreach (var s in _buf) sb.AppendLine(s);
                File.WriteAllText(PathFile, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    /// <summary>
    /// 把面包屑伸进别的 mod 里：按类型名子串找已加载程序集里的类型，给它们的 OnDestroy/Start/Update 挂前后缀。
    /// 目标是某个第三方 mod（77MB，自己一套策略对象 + 跨场景协程宿主），崩溃前最后进去的是谁就能看到了。
    /// </summary>
    internal static class ExternalCrumbs
    {
        static readonly string[] TypeHints = { "Base_OnEnterDeath", "GlobalCoroutineManager", "策略类.Custom_Update", "补丁塔基类" };
        static readonly string[] MethodHints = { "OnDestroy", "Start", "Update" };

        internal static void Install(HarmonyLib.Harmony harmony)
        {
            int n = 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                foreach (var t in types)
                {
                    var full = t.FullName;
                    if (string.IsNullOrEmpty(full)) continue;
                    bool hit = false;
                    foreach (var h in TypeHints) if (full.Contains(h)) { hit = true; break; }
                    if (!hit) continue;
                    foreach (var name in MethodHints)
                    {
                        var m = AccessTools.Method(t, name);
                        if (m == null) continue;
                        try
                        {
                            harmony.Patch(m,
                                new HarmonyMethod(AccessTools.Method(typeof(ExternalCrumbs), "Pre")),
                                new HarmonyMethod(AccessTools.Method(typeof(ExternalCrumbs), "Post")));
                            n++;
                        }
                        catch { }
                    }
                }
            }
            ModLog.I("[面包屑] 外部探针挂了 " + n + " 个方法");
        }

        static void Pre(System.Reflection.MethodBase __originalMethod) { CrashBreadcrumb.Mark("→ " + __originalMethod.DeclaringType.Name + "." + __originalMethod.Name); }
        static void Post(System.Reflection.MethodBase __originalMethod) { CrashBreadcrumb.Mark("← " + __originalMethod.DeclaringType.Name + "." + __originalMethod.Name); }
    }

    [HarmonyPatch(typeof(Tower), "Update")]
    internal static class Crumb_TowerUpdate
    {
        [HarmonyPrefix] static void Pre(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("→ Tower.Update " + Name(__instance)); }
        [HarmonyPostfix] static void Post(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("← Tower.Update " + Name(__instance)); }
        static string Name(Tower t) { try { return t == null ? "null" : t.gameObject.name; } catch { return "?"; } }
    }

    [HarmonyPatch(typeof(Tower), "SearchTarget")]
    internal static class Crumb_TowerSearch
    {
        [HarmonyPrefix] static void Pre(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("→ SearchTarget " + Name(__instance)); }
        [HarmonyPostfix] static void Post(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("← SearchTarget " + Name(__instance)); }
        static string Name(Tower t) { try { return t == null ? "null" : t.gameObject.name; } catch { return "?"; } }
    }

    [HarmonyPatch(typeof(Tower), "OnDestroy")]
    internal static class Crumb_TowerOnDestroy
    {
        [HarmonyPrefix] static void Pre(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("→ Tower.OnDestroy " + Name(__instance)); }
        [HarmonyPostfix] static void Post(Tower __instance) { if (CrashBreadcrumb.Enabled) CrashBreadcrumb.Mark("← Tower.OnDestroy " + Name(__instance)); }
        static string Name(Tower t) { try { return t == null ? "null" : t.gameObject.name; } catch { return "?"; } }
    }

    [HarmonyPatch(typeof(MapTowerManager), "BuildTower")]
    internal static class Crumb_BuildTower
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ BuildTower"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← BuildTower"); }
    }

    [HarmonyPatch(typeof(MapTowerManager), "DelTower")]
    internal static class Crumb_DelTower
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ DelTower"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← DelTower"); }
    }
[HarmonyPatch(typeof(GameManager), "Update")]
    internal static class Crumb_GameUpdate
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ GameManager.Update"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← GameManager.Update"); }
    }

    [HarmonyPatch(typeof(MapTowerManager), "Update")]
    internal static class Crumb_MapTowerUpdate
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ MapTowerManager.Update"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← MapTowerManager.Update"); }
    }

    [HarmonyPatch(typeof(LevelTimeManager), "Update")]
    internal static class Crumb_TimeUpdate
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ LevelTimeManager.Update"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← LevelTimeManager.Update"); }
    }

    [HarmonyPatch(typeof(Plugin), "Update")]
    internal static class Crumb_PluginUpdate
    {
        [HarmonyPrepare] static bool Prepare() { return CrashBreadcrumb.Enabled; }
        [HarmonyPrefix] static void Pre() { CrashBreadcrumb.Mark("→ Plugin.Update"); }
        [HarmonyPostfix] static void Post() { CrashBreadcrumb.Mark("← Plugin.Update"); }
    }
}