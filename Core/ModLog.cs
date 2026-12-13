using System;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 日志门面。发布版默认把详细日志与调试文件产出全关掉（用户口述：日志占性能，还会建文件占空间）。
    /// 开关 = 配置 [Debug] VerboseLog，Plugin.Awake 里赋给 Enabled。
    /// 约定：I/W 受开关控制；E 是错误，永远写；Always 只留给版本/已加载、存档写入结果、读档结果这几行。
    /// 注：类名不叫 Diag —— CoroutineTimers / RuntimeTemplate / StableId / TemplateRegistry 里已经有叫 Diag 的成员，
    /// 同名会把门面遮住（改名前实测撞了 29 个编译错误）。
    /// </summary>
    internal static class ModLog
    {
        internal static bool Enabled;

        internal static void I(string s)
        {
            if (!Enabled) return;
            Plugin.Log?.LogInfo(s ?? string.Empty);
        }

        internal static void W(string s)
        {
            if (!Enabled) return;
            Plugin.Log?.LogWarning(s ?? string.Empty);
        }

        internal static void E(string s)
        {
            Plugin.Log?.LogError(s ?? string.Empty);
        }

        internal static void Always(string s)
        {
            Plugin.Log?.LogInfo(s ?? string.Empty);
        }
    }
}
