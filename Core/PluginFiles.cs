using System;
using System.Collections.Generic;
using System.IO;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 插件目录里现在有哪些 mod 文件（.dll / .mapmod）。存档时记一份，之后一比就知道「哪些 mod 不见了」。
    /// 这是**唯一**能对任意地图 mod 点名缺哪个文件的依据（地图 mod 自己造的关卡类型还是游戏原生的，
    /// 没法从关卡对象反推出是哪张 mod）。
    /// </summary>
    internal static class PluginFiles
    {
        static string Dir()
        {
            try
            {
                var loc = typeof(PluginFiles).Assembly.Location;
                if (!string.IsNullOrEmpty(loc)) return Path.GetDirectoryName(loc);
            }
            catch { }
            return null;
        }

        /// <summary>当前插件目录里的 mod 文件名（排序后返回，便于比对）。</summary>
        internal static List<string> Current()
        {
            var list = new List<string>();
            var dir = Dir();
            if (string.IsNullOrEmpty(dir)) return list;
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.dll")) list.Add(Path.GetFileName(f));
                foreach (var f in Directory.GetFiles(dir, "*.mapmod")) list.Add(Path.GetFileName(f));
            }
            catch { }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        /// <summary>存档时在、现在不在了的 mod 文件。</summary>
        internal static List<string> Removed(List<string> saved)
        {
            var gone = new List<string>();
            if (saved == null || saved.Count == 0) return gone;
            var now = Current();
            foreach (var name in saved)
            {
                if (string.IsNullOrEmpty(name)) continue;
                bool found = false;
                foreach (var n in now)
                    if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                if (!found) gone.Add(name);
            }
            return gone;
        }
    }
}
