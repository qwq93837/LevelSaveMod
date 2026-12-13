using HarmonyLib;
using LevelSaveMod.Core;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 读档期间不许弹剧情信息卡片。
    ///
    /// 依据（ExportedProject/Assets/Scripts/Assembly-CSharp/InfoPanelController.cs 原文）：
    ///   AddPanel(InfoPanelData)          { infoPanelDatas.Enqueue(d); TryGetNext(); }  ← 唯一入队入口
    ///   AddPanel(Sprite,string,string)   同理
    ///   CreatePanel(...)                 { ... panelExsit = true; timeScaleController.OnClickButton(0); }  ← 顺带暂停游戏
    /// 拦住 AddPanel，卡片就进不了队列，也就不可能被造出来。
    ///
    /// CreatePanel 故意不拦：第三方剧情插件自己也 Patch 了它，我们再去 Patch 同一方法，
    /// 参数名一旦对不上就会把它的补丁一起搞崩（实测 IL Compile Error，整局卡住）。
    ///
    /// Prefix 的参数名必须与目标方法一致（infoPanelData），Harmony 按名字绑定。
    /// </summary>
    [HarmonyPatch(typeof(InfoPanelController), "AddPanel", new System.Type[] { typeof(InfoPanelData) })]
    internal static class Suppress_InfoPanelAdd
    {
        static bool Prefix(InfoPanelData infoPanelData)
        {
            if (!SnapshotRestore.SuppressInfoPanel) return true;
            if (SnapshotRestore.LevelIsOver()) { SnapshotRestore.ReleaseInfoSuppression("关卡已结束"); return true; }
            BlockLog.Log("AddPanel", infoPanelData);
            return false;
        }
    }

    [HarmonyPatch(typeof(InfoPanelController), "AddPanel", new System.Type[] { typeof(UnityEngine.Sprite), typeof(string), typeof(string) })]
    internal static class Suppress_InfoPanelAdd3
    {
        static bool Prefix()
        {
            if (!SnapshotRestore.SuppressInfoPanel) return true;
            if (SnapshotRestore.LevelIsOver()) { SnapshotRestore.ReleaseInfoSuppression("关卡已结束"); return true; }
            BlockLog.Log("AddPanel(3参)", null);
            return false;
        }
    }


    /// <summary>
    /// 剧情插件是**直接调 CreatePanel** 的（它自己日志里就写着 CreatePanelPatch），
    /// 所以只拦 AddPanel 拦不住；这条必须补上，参数名同样要对齐 infoPanelData。
    /// </summary>
    [HarmonyPatch(typeof(InfoPanelController), "CreatePanel", new System.Type[] { typeof(InfoPanelData) })]
    internal static class Suppress_InfoPanelCreate
    {
        static bool Prefix(InfoPanelData infoPanelData)
        {
            if (!SnapshotRestore.SuppressInfoPanel) return true;
            if (SnapshotRestore.LevelIsOver()) { SnapshotRestore.ReleaseInfoSuppression("关卡已结束"); return true; }
            BlockLog.Log("CreatePanel", infoPanelData);
            return false;
        }
    }
    /// <summary>拦下哪张卡片都记一笔，方便核对到底拦了什么。</summary>
    internal static class BlockLog
    {
        static int _n;
        public static void Log(string where, InfoPanelData data)
        {
            _n++;
            string title = "";
            try { title = data != null && data.title != null ? data.title.ToString() : ""; } catch { }
            ModLog.I("[UI] 读档窗口拦下剧情卡片 #" + _n + "（" + where + " 标题=" + (title.Length == 0 ? "?" : title) + "）");
        }
    }
}
