using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 这张档的关卡是哪张 .mapmod 提供的、那张 mod 现在还在不在。
    ///
    /// 只认「存档那一刻亲眼看见的事实」：存档时问一次 MapMod 这张地图是不是它造的，把 .mapmod 文件名写进 meta；
    /// 之后列表/读档只比对这个文件还在不在。**不再用"关卡组解析不出来"去猜缺 mod** ——
    /// 选关界面里没进过的章节根本没加载，解析不到是常态，猜就会把 SC-7 这种纯原版档标成坏档（cris 2026-11-22 报的就是这个）。
    /// </summary>
    internal static class MapModProbe
    {
        static bool _looked;
        static Type _loader;
        static FieldInfo _levelsField;
        static string _logged;

        static void Look()
        {
            if (_looked) return;
            _looked = true;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (var t in types)
                    {
                        if (t == null || t.FullName != "MapMod.CustomLevelLoader") continue;
                        _loader = t;
                        _levelsField = t.GetField("_customLevels", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                        break;
                    }
                    if (_loader != null) break;
                }
            }
            catch { }
        }

        /// <summary>MapMod 本体在不在（读 .mapmod 的那个插件）。</summary>
        internal static bool LoaderPresent { get { Look(); return _loader != null; } }

        /// <summary>MapMod 插件目录（.mapmod 就放在它旁边）。</summary>
        static string PluginsDir()
        {
            Look();
            try
            {
                if (_loader != null)
                {
                    var loc = _loader.Assembly.Location;
                    if (!string.IsNullOrEmpty(loc)) return Path.GetDirectoryName(loc);
                }
            }
            catch { }
            try
            {
                var mine = typeof(MapModProbe).Assembly.Location;
                if (!string.IsNullOrEmpty(mine)) return Path.GetDirectoryName(mine);
            }
            catch { }
            return null;
        }

        /// <summary>插件目录里现有的 .mapmod 文件名（MapMod 自己只读第一张，所以这里照实列出全部）。</summary>
        internal static List<string> Files()
        {
            var list = new List<string>();
            var dir = PluginsDir();
            if (string.IsNullOrEmpty(dir)) return list;
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.mapmod")) list.Add(Path.GetFileName(f));
            }
            catch { }
            return list;
        }

        /// <summary>某个文件名（可能是"a+b"合写）现在还在不在插件目录里。</summary>
        internal static bool FilePresent(string marker)
        {
            if (string.IsNullOrEmpty(marker)) return true;
            var have = Files();
            foreach (var part in marker.Split('+'))
            {
                var p = part.Trim();
                if (p.Length == 0) continue;
                bool found = false;
                foreach (var h in have)
                    if (string.Equals(h, p, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        /// <summary>存档时调：当前这一关是不是 .mapmod 造的？是就把那张 mod 的文件名记下来（原版关卡返回空）。</summary>
        internal static string CurrentProvider()
        {
            Look();
            if (_loader == null) return "";
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var g = gm != null ? gm.currentLevelDataGroup : null;
                if (g == null) return "";
                if (!MadeByMapMod(g)) return "";
                var files = Files();
                if (files.Count == 0) return "";
                return files.Count == 1 ? files[0] : string.Join("+", files.ToArray());
            }
            catch (Exception e)
            {
                ModLog.W("[地图mod] 判断当前关卡来源失败: " + e.Message);
                return "";
            }
        }

        /// <summary>当前这一关是不是 .mapmod 造的？**只按对象引用**判断 —— 按名字比会把示例地图里
        /// 同名的原版关卡一起算进去（实测 Level 1-S 就被误判成自定义关），拿来当兼容闸门会误伤。</summary>
        internal static bool IsLiveLevelFromMapMod()
        {
            Look();
            if (_loader == null || _levelsField == null) return false;
            try
            {
                var dict = _levelsField.GetValue(null) as System.Collections.IDictionary;
                if (dict == null) return false;
                var gm = Singleton<GameManager>.Instance;
                var g = gm != null ? gm.currentLevelDataGroup : null;
                if (g == null) return false;
                foreach (System.Collections.DictionaryEntry e in dict)
                    if (ReferenceEquals(e.Value, g)) return true;
                return false;
            }
            catch { return false; }
        }

        /// <summary>这个关卡组是哪张 .mapmod 造的吗？是就返回文件名（MapMod 自己只读第一张），原版返回空。
        /// 抓目录时用它把「哪一章哪一关 → 哪张 mod」记下来，以后那张 mod 没了就能点名。</summary>
        internal static string ProviderOfGroup(LevelDataGroup_SO g)
        {
            Look();
            if (_loader == null || g == null) return "";
            try
            {
                if (!MadeByMapMod(g)) return "";
                var files = Files();
                return files.Count == 0 ? "" : files[0];
            }
            catch { return ""; }
        }

        static bool MadeByMapMod(LevelDataGroup_SO live)
        {
            try
            {
                if (_levelsField == null) return false;
                var dict = _levelsField.GetValue(null) as IDictionary;
                if (dict == null) return false;
                foreach (DictionaryEntry e in dict)
                {
                    var v = e.Value as LevelDataGroup_SO;
                    if (v == null) continue;
                    if (ReferenceEquals(v, live)) return true;
                    if (!string.IsNullOrEmpty(v.levelNameText) && v.levelNameText == live.levelNameText) return true;
                    var key = e.Key as string;
                    if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(live.name) && key == live.name) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>这张档缺不缺地图 mod：缺就返回一句给人看的原因（带 mod 文件名），不缺返回 null。</summary>
        internal static string MissingReason(string marker)
        {
            if (string.IsNullOrEmpty(marker)) return null;      // 原版档 / 老档（没记来源）：一律不拦
            Look();
            if (_loader == null) return "MapMod（读 .mapmod 的插件）没装，这张档要 " + marker;
            if (!FilePresent(marker)) return marker + " 不在插件目录里了";
            return null;
        }

        /// <summary>把这些信息打进日志（存/读档时各一次，方便事后对账）。</summary>
        internal static void LogState(string where)
        {
            Look();
            string line = "[地图mod] " + where + "：MapMod=" + (_loader != null ? "在" : "不在")
                + " 目录=" + (PluginsDir() ?? "?")
                + " 文件=[" + string.Join(",", Files().ToArray()) + "]"
                + " 当前关卡来源=" + (CurrentProvider() is string s && s.Length > 0 ? s : "原版");
            if (line != _logged) { _logged = line; ModLog.I(line); }
        }
    }
}
