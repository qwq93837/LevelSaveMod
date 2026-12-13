using System;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 给别的 mod 的一个纯托管信号：整关重载从这一刻开始，到还原完成、读档事件广播完为止。
    /// </summary>
    public static class 读档窗口
    {
        /// <summary>整关重载进行中（含还原与广播）。</summary>
        public static bool 重载中 { get; private set; }

        /// <summary>开窗时刻（CLR 的 Environment.TickCount，不是 Unity 的 Time）。</summary>
        public static int 开始Tick { get; private set; }

        /// <summary>累计开窗次数，订阅者可用它判断「换过一次重载了」。</summary>
        public static int 次数 { get; private set; }

        internal static void Open()
        {
            开始Tick = Environment.TickCount;
            次数++;
            重载中 = true;
        }

        internal static void Close()
        {
            重载中 = false;
        }
    }
}