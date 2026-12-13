using System;
using LevelSaveMod.Core;

namespace LevelSaveMod
{
    /// <summary>
    /// 读档完成事件：塔/敌/子弹字段全部恢复完、揭幕之前触发一次。
    /// 给别的 mod 用（例如塔配置编辑器）：它们写进 TowerData_SO 的值会被我们还原字段盖掉，
    /// 订阅这里重放一次即可，不用去抢 Harmony 的补丁顺序。
    /// 用法：LevelSaveMod.读档事件.读档完成 += () => { 重新应用配置(); };
    /// </summary>
    public static class 读档事件
    {
        /// <summary>读档完成回调。触发时会吞掉并记录订阅者的异常，不影响读档本身。</summary>
        public static event Action 读档完成;

        internal static void Fire()
        {
            var h = 读档完成;
            if (h == null) return;
            int n = h.GetInvocationList().Length;
            try
            {
                h();
                ModLog.I("[读档事件] 读档完成 → 订阅者 " + n + " 个，已全部回调");
            }
            catch (Exception e)
            {
                ModLog.W("[读档事件] 订阅者报错（已忽略，不影响读档）: " + e.GetType().Name + " " + e.Message);
            }
        }
    }
}