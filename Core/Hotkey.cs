using UnityEngine;

namespace LevelSaveMod.Core
{
    public class Hotkey : MonoBehaviour
    {
        static int _slot = -1;
        internal static int Slot { get { return _slot < 0 ? 0 : _slot; } }

        /// <summary>没选过存档行时用配置里的 General/SaveSlot 作为起点。</summary>
        static int SlotOrDefault()
        {
            if (_slot < 0) _slot = Plugin.DefaultSlot != null ? Mathf.Clamp(Plugin.DefaultSlot.Value, 0, SaveSlot.MaxSlot) : 0;
            return _slot;
        }

        void Update()
        {
            if (Input.GetKeyDown(KeyCode.F5)) Save();
            if (Input.GetKeyDown(KeyCode.F9)) Load();
            if (Input.GetKeyDown(KeyCode.F7)) LevelSaveMod.UI.SlotWindow.Toggle();   // 存档窗口（菜单/关卡内都能开）
            if (Input.GetKeyDown(KeyCode.F8)) { VFSRestore.Dump("手动F8"); LiveDiag.Dump("手动F8"); }   // 场上体检（核对用）
            // F10 = 导出诊断包到桌面（给试玩的人报 bug 用，省得他们去翻 AppData）
            if (Input.GetKeyDown(KeyCode.F10)) { try { DiagExport.Run(SlotOrDefault()); } catch (System.Exception e) { ModLog.E("[诊断] " + e.Message); } }
        }

        /// <summary>F5 连按的冷却：手抖/连点不该一下刷出七八张几乎一样的档。</summary>
        static float _nextQuickSaveAt;
        const float QuickSaveGap = 1.2f;

        /// <summary>
        /// F5 = 快速存档：每次都写到「列表现有最大编号 +1」那格，顺着列表往下排，
        /// 不再固定挤在 999（那样连按几次只会把同一格覆盖掉）。标题用和普通档一样的自动名。
        /// 1.2 秒冷却：连按时只有第一次真正写盘。
        /// </summary>
        internal static bool QuickSave()
        {
            float now = UnityEngine.Time.unscaledTime;      // 用不受暂停影响的时间
            if (now < _nextQuickSaveAt)
            {
                ModLog.I("[存档] 快速存档冷却中（还剩 " + (_nextQuickSaveAt - now).ToString("0.00") + "s），忽略这次");
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("刚存过，等一下", 0.3f, 1.5f, 0.5f, 0f); } catch { }
                return false;
            }
            int slot = SaveSlot.NextQuickSlot();
            if (slot < 0) { ModLog.W("[存档] 没有空存档位了，先删几个再按 F5"); return false; }
            bool ok = SaveCore(slot);
            if (ok) _nextQuickSaveAt = now + QuickSaveGap;
            return ok;
        }

        public static string QuickSaveForTest()
        {
            int slot = SaveSlot.NextQuickSlot();
            if (slot < 0) return "快速存档失败（没有空位）";
            return QuickSave() ? "快速存档已写 slot " + slot : "快速存档被拒（冷却中 / 没进关 / 退关途中）";
        }

        void Save()
        {
            try { QuickSave(); }
            catch (System.Exception e) { ModLog.E("[存档] 保存失败: " + e); }
        }

        void Load()
        {
            // 说清楚"这一次 F9 到底读的是哪一格、依据是什么"：窗口里选过就跟着选区走，
            // 没选过则退到配置 General/SaveSlot（默认 0）—— 这条以前没有任何日志，出了问题看不出来。
            int slot = SlotOrDefault();
            bool fromWindow = _slot >= 0;
            ModLog.I("[读档] F9 → 槽位 " + slot + (fromWindow ? "（来源：F7 窗口里选中那一行）" : "（来源：配置 General/SaveSlot 默认值）"));
            if (!fromWindow)
            {
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("未选中存档，按配置默认槽位 " + slot, 0.32f, 2.0f, 0.5f, 0f); } catch { }
            }
            try { LoadCore(slot); }
            catch (System.Exception e) { ModLog.E("[存档] 读档失败: " + e); }
        }

        /// <summary>存档到指定槽位（自测夹具也走这条真实路径，不走旁路）。</summary>
        internal static bool SaveCore(int slot)
        {
            if (!CanOperate()) { ModLog.W("[存档] 当前状态不允许（未进关）"); return false; }

            var snap = SnapshotCapture.Capture();
            if (snap == null) { ModLog.W("无法捕获快照"); return false; }

            if (!SaveSlot.Write(slot, snap)) { ModLog.W("[存档] 落盘失败"); return false; }
            if (ObjectRegistry.ReleaseAfterSave) ObjectRegistry.ReleaseCaptureMaps();   // 别把这一关的对象引用挂到场景卸载之后
            ModLog.I($"已保存到槽位 {slot}: {snap.LevelName} Day{snap.Day + 1} 关卡标识={snap.LevelGroup}#{snap.LevelIndex}");

            Singleton<DamageNumberManager>.Instance?.CreateTitleText("已保存", 0.3f, 1.5f, 0.5f, 0f);
            return true;
        }

        internal static bool LoadCore(int slot)
        {
            // 缺地图 mod 的档：F9 当没按（cris 要求「如果是 F9 那就无反应」）。
            // 这个集合在存档列表刷新时算好，窗口没开过时为空，不影响正常读档。
            if (UI.SlotWindow.IsSlotUnavailable(slot))
            {
                ModLog.I("[读档] 槽位 " + slot + " 需要的地图 mod 当前缺失，F9 忽略");
                return false;
            }
            // 读档不要求"当前在关卡内"：在选关界面同样能挑一个别的关卡的档去读
            return SlotLoader.Begin(slot);
        }

        /// <summary>列表里选中某行后：F9 读它是哪一个（F5 现在固定写快速存档，不受影响）。</summary>
        internal static void SetSlot(int slot)
        {
            if (slot < 0 || slot == _slot) return;
            _slot = slot;
        }

        internal static bool CanOperate()
        {
            var ls = Singleton<LevelStateManager>.Instance;
            if (ls == null) return false;
            // 正在退关（UnloadLevel 之后、下一关就绪之前）：场景对象正在被销毁，
            // 这时候截的快照是"半拆解"的，读回来必然是坏档 —— 一律拒绝。
            if (LevelExitHook.Leaving)
            {
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("正在退出关卡，不能存档", 0.35f, 1.8f, 0.5f, 0f); } catch { }
                ModLog.W("[存档] 正在退关，拒绝存档（场景对象正在销毁，快照无法自洽）");
                return false;
            }
            // 读档流程进行中也不许存档（两个流程的快照/对象表会搅在一起）
            if (SlotLoader.Busy)
            {
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("正在读档，不能存档", 0.35f, 1.8f, 0.5f, 0f); } catch { }
                ModLog.W("[存档] 读档流程进行中，拒绝存档");
                return false;
            }
            // ★ 清场窗口（胜利/失败动画那十几秒）**不再允许存档**。
            //   以前允许，理由是"玩家可能想存下刚过关那一刻"，但实测代价是：这种快照读回来一定不一致——
            //   敌人已清场却按存档复原（敌人在场）、清场/无敌标记被写回（敌人无敌）、
            //   时间条特殊进度满格（全黄）、关卡状态却是刚开战前的准备态（能选塔、暂停）。
            //   即"刚过关那一刻"本身不是一个可以继续玩的状态，存下来没有意义。cris 报的就是这条。
            // 结算画面（Win/Lose）允许存档，但它只记"这局打完了"：
            // 读回来不重建关卡内实体，直接显示结算画面（快照里 LevelOver=true 会走那条路）。
            if (ls.CurrentLevelState == LevelState.Win || ls.CurrentLevelState == LevelState.Lose)
            {
                // 结算画面那一刻游戏正在结束关卡（敌人已清场、清场/无敌标记还挂着、时间条特殊进度满格），
                // 快照读回来没有"可继续的局面"，只会得到空关卡 —— 所以存档端直接拒绝，
                // 并且不再假装"可以存"。老档的加载端在 SlotLoader 里单独拦（可配置强制）。
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("结算中不能存档", 0.35f, 1.8f, 0.5f, 0f); } catch { }
                ModLog.W("[存档] 关卡正在结算（" + ls.CurrentLevelState + "），拒绝存档：那一刻没有可继续的局面");
                return false;
            }
            return ls.CurrentLevelState == LevelState.Fight
                || ls.CurrentLevelState == LevelState.Preparation;
        }
    }
}
