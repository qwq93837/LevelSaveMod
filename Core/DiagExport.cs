using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 一键导出诊断包：给试玩的人用，别让他们去翻 AppData。
    /// 老板键 F10 / 驱动步骤「导出诊断」：在桌面上建一个文件夹，把当前存档、地图目录、
    /// BepInEx 日志、Player.log、版本信息一起放进去，然后自动打开资源管理器。
    /// </summary>
    internal static class DiagExport
    {
        internal static string LastDir;

        /// <summary>
        /// 导出那一刻的"现场"。经验来源：2026-12-07 外部环境报"通关后卡在胜利镜头"，光有日志分不清
        /// 是 timeScale 被按成 0（胜利分支全程 WaitForSeconds，0 倍速永不推进）、还是卡在
        /// LoadSceneAsync，还是地图太大导致黑屏被推迟（等待时长 = max((对角线+5)×0.1, 5.5) 秒）。
        /// </summary>
        static string SceneLine()
        {
            var s = new StringBuilder();
            s.Append("场景=").Append(Safe(() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, "?"));
            s.Append(" timeScale=").Append(Safe(() => Time.timeScale.ToString("0.###"), "?"));
            s.Append(" 关卡状态=").Append(Safe(() => Singleton<LevelStateManager>.Instance.CurrentLevelState.ToString(), "?"));
            s.Append(" 地图=").Append(Safe(() => Singleton<MapDataManager>.Instance.Width + "x" + Singleton<MapDataManager>.Instance.Height, "?"));
            s.Append(" 幕布=").Append(Safe(() => CurtainKeeper.Visible ? "在" : "无", "?"));
            s.Append(" 在关卡=").Append(Safe(() => SlotLoader.ManagerInited() ? "是" : "否", "?"));
            return s.ToString();
        }

        static string Safe(Func<string> f, string fallback)
        {
            try { return f() ?? fallback; } catch { return fallback; }
        }

        public static string Run(int slot)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desktop)) desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string dir = Path.Combine(desktop, "LevelSaveMod_诊断_" + stamp);
                Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine("LevelSaveMod 诊断包");
                sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("mod 版本：" + Plugin.Version);
                sb.AppendLine("游戏版本：" + Application.version);
                sb.AppendLine("导出的槽位：" + (slot >= 0 ? "slot_" + slot : "（没选中任何存档）"));
                sb.AppendLine("现场：" + SceneLine());
                sb.AppendLine();

                // 1) 存档本体（meta + snapshot）
                if (slot >= 0)
                {
                    string src = Path.Combine(SaveSlot.DirOf(slot));
                    if (Directory.Exists(src))
                    {
                        string dst = Path.Combine(dir, "slot_" + slot);
                        Directory.CreateDirectory(dst);
                        foreach (var f in Directory.GetFiles(src))
                            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
                        sb.AppendLine("[有] 存档 slot_" + slot);
                    }
                    else sb.AppendLine("[缺] 存档 slot_" + slot + " 目录不存在");
                    var m = SaveSlot.ReadMeta(slot);
                    if (m != null)
                    {
                        sb.AppendLine("  名字：" + m.Name);
                        sb.AppendLine("  关卡：" + m.ChapterName + " / " + m.LevelNo + " / " + m.LevelName);
                        sb.AppendLine("  需要的地图 mod：" + (string.IsNullOrEmpty(m.MapMod) ? "（无）" : m.MapMod));
                        sb.AppendLine("  存档时装了 " + (m.Plugins != null ? m.Plugins.Count : 0) + " 个插件");
                    }
                }
                sb.AppendLine();

                // 2) 地图目录（判定缺 mod 的历史库）
                string catalog = Path.Combine(SaveSlot.DirOf(0), "..", "地图目录.json");
                try
                {
                    catalog = Path.GetFullPath(catalog);
                    if (File.Exists(catalog)) { File.Copy(catalog, Path.Combine(dir, "地图目录.json"), true); sb.AppendLine("[有] 地图目录.json"); }
                    else sb.AppendLine("[缺] 地图目录.json");
                }
                catch { sb.AppendLine("[缺] 地图目录.json"); }

                // 3) 日志
                string logs = Path.Combine(Directory.GetCurrentDirectory(), "BepInEx");
                string logFile = Path.Combine(logs, "LogOutput.log");
                if (File.Exists(logFile)) { File.Copy(logFile, Path.Combine(dir, "LogOutput.log"), true); sb.AppendLine("[有] BepInEx/LogOutput.log"); }
                else sb.AppendLine("[缺] BepInEx/LogOutput.log");

                try
                {
                    string plog = Path.Combine(Application.persistentDataPath, "Player.log");
                    if (File.Exists(plog)) { File.Copy(plog, Path.Combine(dir, "Player.log"), true); sb.AppendLine("[有] Player.log"); }
                }
                catch { }

                // 4) 插件清单
                try
                {
                    var ll = PluginFiles.Current();
                    sb.AppendLine();
                    sb.AppendLine("当前插件目录里的文件（" + ll.Count + " 个）：");
                    foreach (var n in ll) sb.AppendLine("  " + n);
                }
                catch { }

                sb.AppendLine();
                sb.AppendLine("把整个文件夹打包发给作者就行。").AppendLine("（有问题时请顺带说一句：什么时候按的存档、读档前在做什么。）");
                File.WriteAllText(Path.Combine(dir, "说明.txt"), sb.ToString(), new UTF8Encoding(false));

                LastDir = dir;
                // 剪贴板：本工程没引 UnityEngine.IMGUIModule，走反射（失败也无所谓，资源管理器会自己弹出来）
                try
                {
                    var gt = System.Type.GetType("UnityEngine.GUIUtility, UnityEngine.IMGUIModule");
                    var gp = gt != null ? gt.GetProperty("systemCopyBuffer", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) : null;
                    if (gp != null) gp.SetValue(null, dir, null);
                }
                catch { }
                try { System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
                ModLog.I("[诊断] 已导出到 " + dir + "（路径已复制到剪贴板）");
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("已导出诊断包", 0.3f, 1.5f, 0.5f, 0f); } catch { }
                return dir;
            }
            catch (Exception e)
            {
                ModLog.E("[诊断] 导出失败: " + e.Message);
                return "导出失败: " + e.Message;
            }
        }
    }
}
