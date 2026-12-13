using System;
using System.Collections;
using System.Collections.Generic;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 读档入口：同一关卡就地还原；不同关卡则"退出本关 → 回到菜单 → 载入目标关卡 → 等地图就绪 → 还原"。
    /// 关卡载入必须走 GameManager.LoadLevel（它会跑 MapTowerManager.Init 等全套初始化），
    /// 直接 SceneManager.LoadSceneAsync 只会加载战斗场景、不建地图，塔和格位全是空的。
    /// </summary>
    public static class SlotLoader
    {
        public static float EnterTimeout = 60f;
        /// <summary>主界面读档时"进地图"最多等多久（地图场景加载 + 关卡选择按钮实例化）。</summary>
        public static float MapKickWait = 30f;

        /// <summary>关卡场景名（实测日志：进关后 场景=BattleScene，退关后 场景=Map）。所有关卡共用这一个战斗场景。</summary>
        const string BattleSceneName = "BattleScene";

        /// <summary>当前是否在关卡里。注意：UnloadLevel 之后 GameManager.currentLevelDataGroup 仍指向旧关卡，不能拿它判断。</summary>
        public static bool InLevel => SceneManager.GetActiveScene().name == BattleSceneName;

        /// <summary>真 = 抑制 LevelEventHander.CallLevelOverEvent，避免"为了读别的档而退关"被游戏记成关卡失败。</summary>
        public static bool SuppressLevelOver;

        public static int PendingSlot { get; private set; } = -2;   // -2 = 空闲；>=0 = 正在跨关卡读取
        public static bool Busy => PendingSlot >= 0;

        /// <summary>游戏自己的 LoadLevelIE 走完最后一步（CallEnableUIEvent）时由 LevelReadyProbe 调用。</summary>
        public static void NotifyLevelReady()
        {
            LevelExitHook.ClearLeaving("新关卡就绪");
            if (Busy) _quietDone = true;
        }

        static Snapshot _pending;
        /// <summary>界面兜底：直接调游戏自己的「显示全部 HUD」入口。
        /// 场景：HUD（钱/时间/建造栏）整片消失时，说明 CallEnableUIEvent 没跑到或有面板被别的流程关掉了。</summary>
        internal static void ArmUiFallback()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.currentLevelData == null) return;
                LevelEventHander.CallEnableUIEvent(gm.currentLevelData);
                LevelEventHander.CallRefreshBuildButtonEvent();
                ModLog.I("[读档] 界面兜底：已调 CallEnableUIEvent + CallRefreshBuildButtonEvent（游戏自己的显示入口）");
            }
            catch (System.Exception e) { ModLog.W("[读档] 界面兜底失败: " + e.Message); }
        }

        /// <summary>静默载入是否已经走完最后一步（CallEnableUIEvent）。</summary>
        static bool _quietDone;

        static float _quietUntil;
        static bool _fastAnimeBackup;
        static int _readyFrames;

        /// <summary>
        /// 读档期间 + 结束后的短窗口内，一律不生成标题/描述字幕。
        /// 天气播报（LevelBuff_Cloudy.OnWeatherEnter 里的 CreateTitleText）在还原之后还会被
        /// 游戏自己的时序触发一次，光靠"载入期间"挡不住，所以窗口要盖到还原之后。
        /// </summary>
        public static bool SuppressBroadcast =>
            Busy || UnityEngine.Time.realtimeSinceStartup < _quietUntil;

        /// <summary>还原窗口内不许重放"区域激活"（LevelBuff_Move*Bound），否则地图会当场挪一次。</summary>
        public static bool SuppressRegion =>
            Busy || UnityEngine.Time.realtimeSinceStartup < _quietUntil;
        static int _phase;
        static float _deadline;
        static string _groupName;
        /// <summary>关卡身份（资源名，或"名:显示名"）。</summary>
        static string _pendingKey;
        /// <summary>读档开始时人还站在关卡里 → 记住活着的组实例与索引，退关后照样能重开这一关。</summary>
        static LevelDataGroup_SO _liveGroup;
        static int _liveIndex = -1;
        /// <summary>读档前玩家选的倍速（重载关卡会把它拨回 1，还原后要还回去）。</summary>
        static float _speedBefore = -1f;
        /// <summary>存档那一刻是暂停的吗（timeScale=0）。读档要在揭幕之后把暂停也还回去，
        /// 否则玩家"暂停着存档、读回来自己动起来"。</summary>
        static bool _pausedAtSave;
        /// <summary>这张档是"结算画面存的"：不重建关卡内实体，只恢复结算画面。</summary>
        static bool _settlementOnly;
        /// <summary>结算档要写回的关卡状态（3=Win / 4=Lose，见 LevelState）。-1=不是结算档。</summary>
        static int _settlementState = -1;
        /// <summary>主界面（还没进地图）读档：已经替玩家按过"开始游戏"进地图了吗。</summary>
        static bool _kickedMap;
        /// <summary>退关之后隔多久才重新载入关卡（0=立刻）。给别的 mod 一点"关卡真的卸载完"的空档。</summary>
        internal static float ReloadCooldown = 0.8f;
        static float _leftLevelAt = -1f;
        static bool _cooldownLogged;

        /// <summary>读档。返回 true = 已处理（就地还原，或已开始跨关卡流程）。</summary>
        public static bool Begin(int slot)
        {
            // 刚存完就点读档：后台线程可能还没写完，先等它落盘，否则读到的是上一份内容
            if (!SaveSlot.WaitJobs()) ModLog.W("[读档] 后台写档超时，按现状继续");
            var snap = SaveSlot.Read(slot);
            if (snap == null) { ModLog.W("[读档] 槽位 " + slot + " 无存档"); return false; }

            // ★ 不提供"就地还原"这条路：同一关卡也一律走"退关 → 重新载入关卡 → 还原"。
            //   就地还原是把这一局的活实例原样复用（塔/敌/子弹/协程/事件订阅都还在），
            //   省时间，但等于把上一局的残留状态混进存档结果里；这条路径已经按用户要求封掉。
            if (InLevel && SaveSlot.SameLevel(snap))
                SnapshotRestore.DisableReuse = true;   // 重载会销毁旧对象，复用它们会原生崩溃
                ModLog.I("[读档] 同一关卡 ⇒ 仍然完整重载关卡（不就地复用） slot " + slot);

            if (Busy) { ModLog.W("[读档] 已有跨关卡读取在进行中（slot " + PendingSlot + "），忽略 slot " + slot); return false; }

            // 真旧档＝组名、关卡资源名、显示名全没有。地图替换类 mod 的关卡组名和资源名都是空的，
            // 身份只剩界面显示名（"名:Level5-8"），以前把它当旧档拒掉，这类关卡永远读不回来。
            string key = snap.LevelDataKey;
            if (string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(snap.LevelName)) key = "名:" + snap.LevelName;
            if (string.IsNullOrEmpty(snap.LevelGroup) && string.IsNullOrEmpty(key))
            {
                ModLog.E("[读档] 槽位 " + slot + " 是旧格式（没有关卡标识），只能在同一关卡里读；请进到「" + snap.LevelName + "」再读");
                return false;
            }

            _pending = snap;
            _groupName = snap.LevelGroup;
            _pendingKey = key;
            // 站在这一关里时，先把当前关卡组实例记下来：mod 造出来的组在退关后可能就查不到了。
            var gmNow = Singleton<GameManager>.Instance;
            _liveGroup = (InLevel && gmNow != null) ? gmNow.currentLevelDataGroup : null;
            _liveIndex = (InLevel && gmNow != null) ? SnapshotCapture.CurrentLevelIndex(gmNow) : -1;
            // 存档那一刻真实在跑的时间缩放才是最可靠的"玩家倍速"；
            // TimeScaleController 可能有好几个实例（菜单里那个一直在 x1），不能只问它。
            // 玩家眼里的"暂停"= 倍速按钮停在暂停档（index 0）；真的冻结 = Time.timeScale==0。
            // 两者常常只有一个是 0（别人只改 timescale、不动按钮），所以任一成立都按暂停处理。
            _pausedAtSave = (snap.Version >= 2 && snap.TimeScale <= 0.0001f) || snap.TimeScaleIndex == 0;
            if (_pausedAtSave && snap.TimeScale > 0.0001f)
                ModLog.W("[读档] 存档里按钮在暂停档（index=" + snap.TimeScaleIndex + "）但 timeScale="
                    + snap.TimeScale.ToString("0.##") + " ⇒ 按暂停处理（这正是「暂停按着、时间在跑」的来源）");
            _kickedMap = false;
            _speedBefore = InLevel
                ? (UnityEngine.Time.timeScale > 0f ? UnityEngine.Time.timeScale : SpeedKeeper.Chosen())
                : -1f;
            PendingSlot = slot;
            CurtainKeeper.Show();       // 按下读档就遮黑：退关、载入、还原三段的半成品都不给玩家看
            _phase = 0;
            _deadline = Time.realtimeSinceStartup + EnterTimeout;
            _readStartAt = Time.realtimeSinceStartup;
            _phase2At = 0f;
            _waitLoggedAt = -1f;
            _waitLast = null;
            ModLog.I("[读档] 跨关卡读取 slot " + slot + " → " + snap.LevelGroup + "#" + snap.LevelIndex);
            // ★ 窗口从这里就开：从此刻起旧关卡要退、新关卡要载，场景对象正在被拆。
            //   （以前我把它放在静默载入协程里，但实测崩点常常在"退关"这一步就已经发生，比那更早。）
            读档窗口.Open();
            ModLog.I("[读档窗口] 开窗（跨关卡流程开始）");
            Singleton<DamageNumberManager>.Instance?.CreateTitleText("读取中…", 0.3f, 1.5f, 0.5f, 0f);
            return true;
        }

        // 暂停启动/预备启动的看护：读档后游戏自己的 TimeScaleController 会在一两秒后把时间拨回 1
        // （实测 +0.3s 是 0，+2.8s 又变成 1），所以设一次不够，要在接下来几秒里一直按住。
        static float _holdPauseUntil = -1f;
        internal static int _holdPauseLogs;

        /// <summary>正在为"暂停启动/预备启动"按住时间吗（补丁用它决定要不要压回 0）。</summary>
        internal static bool HoldPauseActive => _holdPauseUntil > 0f && UnityEngine.Time.realtimeSinceStartup <= _holdPauseUntil;
        /// <summary>正在为"预备启动"按住关卡状态吗。</summary>
        internal static bool HoldPrepareActive => HoldPauseActive && OptForcePrepare;
        /// <summary>补丁内部写回状态用，避免自己的写入又被自己的补丁拦一次。</summary>
        internal static bool HoldSelfWrite;

        /// <summary>玩家有任何操作（点倍速、点开始游戏）就立刻停止看护，绝不跟玩家抢控制权。</summary>
        internal static void ReleaseHold(string why)
        {
            if (_holdPauseUntil < 0f) return;
            _holdPauseUntil = -1f;
            ModLog.I("[读档] 放开停表看护（" + why + "）");
        }

        static void HoldPause()
        {
            if (_holdPauseUntil < 0f) return;
            if (Time.realtimeSinceStartup > _holdPauseUntil) { _holdPauseUntil = -1f; return; }
            // 玩家/别的插件在动手（鼠标按下、敲键、滚轮）⇒ 立刻让开，包括用 GUI 滑条改倍速的那种。
            if (Input.GetMouseButton(0) || Input.GetMouseButtonDown(0) || Input.anyKeyDown || Input.mouseScrollDelta.sqrMagnitude > 0.01f)
            {
                ReleaseHold("检测到玩家输入");
                return;
            }
            // 游戏改倍速的唯一漏斗是 LevelStateManager.SetTimeScale（TimeScaleController 的所有按钮
            // 最终都走它），那里已被补丁按住；所以这里只要发现时间还是 >0，就说明**不是游戏那条路**
            // 改的（GUI 插件、控制台直接写 Time.timeScale、别的 mod）⇒ 那是别人的意愿，立刻放手。
            if (Time.timeScale > 0.01f)
            {
                ReleaseHold("时间倍率被游戏之外的代码改了（不是 SetTimeScale 那条路）");
                return;
            }
        }

        public static void Tick()
        {
            HoldPause();
            if (!Busy) return;
            // 揭幕期间按住时钟：这段窗口里游戏自己会把倍速拨回 1 并继续累加 currentSecond
            if (_revealedSnap != null) { try { SnapshotRestore.LatchClockDuringRestore(_revealedSnap); } catch { } }
            var now = Time.realtimeSinceStartup;
            if (now > _deadline) { Cancel("超时"); return; }

            var gm = Singleton<GameManager>.Instance;
            if (gm == null) return;

            if (_phase == 0)
            {
                WaitLog(now, "等当前关卡退出（还没开始退）");
                if (!InLevel) { _phase = 1; _leftLevelAt = now; _deadline = now + EnterTimeout; return; }
                ModLog.I("[读档] 先退出当前关卡（UnloadLevel(false, selfKill=true, restart=false)，抑制关卡失败事件）");
                SuppressLevelOver = true;
                gm.UnloadLevel(false, true, false);
                _phase = 1;
                _deadline = now + EnterTimeout;
                return;
            }

            if (_phase == 1)
            {
                if (InLevel) { WaitLog(now, "等退关完成（关卡还活着）"); return; }   // 还没退干净
                SuppressLevelOver = false;
                // 【实测 2026-11-20】这里原来"优先用活组"，导致跨关卡读档根本读不对：
                // 站在 1-1 里读 1-3 的档，用的还是 1-1 的组，关卡标识仍是 LevelW1-1，
                // 结果把 1-3 的塔塞进 1-1 的地图（[场景mod] 还原 成功=4 缺=5）。
                // 改成：先按存档里的关卡标识解析；解析不出来才退回活组。
                // ★ 存档自己记了"这一关是哪张 .mapmod 造的"：那张文件不在了就直接点名，别再往下猜。
                string modWhy = MapModProbe.MissingReason(_pending.MapMod);
                if (modWhy != null)
                {
                    ModLog.W("[读档] 这张档需要的地图 mod 不在了：" + modWhy + "（关卡组=" + (_groupName ?? "?") + "）");
                    try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("缺少地图 mod：" + modWhy, 0.4f, 2.5f, 0.5f, 0f); } catch { }
                    Cancel("缺少地图 mod（" + modWhy + "）", silent: true);
                    return;
                }
                var g = SaveSlot.ResolveGroup(_groupName, _pendingKey);
                // ★ 只有"老存档、里面根本没记关卡标识"时才允许退回当前活组（那是兼容旧档的兜底）。
                //   新存档记了标识却解析不出来，说明这张档需要的地图模组没装/被删了 —— 这时候退回活组
                //   等于把 A 地图的塔塞进 B 地图（实测就是这样），比直接拒绝更糟。
                bool hasKey = !string.IsNullOrEmpty(_groupName) || !string.IsNullOrEmpty(_pendingKey);
                // 退回活组只在这两种情况下允许：①老存档没记标识；②存档记的组就是当前这个活组（同一张地图）。
                // 存档说要 A 组、手上只有 B 组 ⇒ 一律不退回（那是"缺地图 mod"，退回等于把 A 的塔塞进 B）。
                bool liveMatches = _liveGroup != null
                    && (!hasKey
                        || (!string.IsNullOrEmpty(_groupName) && (_liveGroup.name == _groupName || _liveGroup.levelNameText == _groupName)));
                if (g == null && liveMatches && _liveGroup.levelDatas != null && _liveGroup.levelDatas.Length > 0)
                {
                    g = _liveGroup;
                    ModLog.W("[读档] 关卡组按标识没解析出来，但存档说的就是当前活组 " + g.name + " ⇒ 用它");
                }
                if (g == null)
                {
                    // 站在主界面/标题画面时，关卡组资源还没被加载（它们挂在关卡选择界面的按钮上），
                    // 所以这里查不到是正常的：替玩家走一次游戏自己的「开始游戏」进地图，等组加载出来再继续。
                    if (!_kickedMap)
                    {
                        _kickedMap = true;
                        ModLog.I("[读档] 主界面还没有关卡组资源 ⇒ 先走游戏自己的「开始游戏」进地图（和按钮同一条路）");
                        try
                        {
                            Singleton<TranstionManager>.Instance.SetTranstion(
                                Singleton<ConstManager>.Instance.gameConstConfig.mapSceneIndex);
                        }
                        catch (System.Exception e)
                        {
                            ModLog.W("[读档] 进地图失败: " + e.GetType().Name + " " + e.Message);
                            Cancel("进地图失败（找不到关卡组 " + _groupName + " / " + _pendingKey + "）");
                            return;
                        }
                        _deadline = now + MapKickWait;   // 地图场景加载 + 按钮实例化要几秒
                        return;
                    }
                    if (now < _deadline) return;   // 地图还在加载，继续等
                    // 到这里就是"地图场景已经加载完，但存档要的那个关卡组不存在" ——最常见的成因是
                    // 存档用了加地图的 mod（MapMod / 大型综合 mod）而这次没装。明确说清楚，别让人以为是坏档。
                    // 点名：存档时在、现在不在了的 mod 文件（任意地图 mod 都适用，不依赖 .mapmod 格式）
                    string goneNames = "";
                    try
                    {
                        var gone = PluginFiles.Removed(_pending.Plugins);
                        if (gone != null && gone.Count > 0)
                        {
                            var few = gone.GetRange(0, System.Math.Min(gone.Count, 3));
                            goneNames = string.Join("、", few.ToArray());
                            if (gone.Count > few.Count) goneNames += " 等 " + gone.Count + " 个文件";
                        }
                    }
                    catch { }
                    ModLog.W("[读档] 这张档需要的地图模块缺失：关卡组=" + (_groupName ?? "?") + " 标识=" + (_pendingKey ?? "?")
                        + (goneNames.Length > 0 ? " ｜自存档以来不见了的 mod：" + goneNames : "")
                        + " —— 安装对应地图 mod 后再读，或换一张档");
                    try
                    {
                        Singleton<DamageNumberManager>.Instance?.CreateTitleText(
                            goneNames.Length > 0 ? "缺少地图 mod：" + goneNames : "缺少这张档用的地图 mod", 0.4f, 2.5f, 0.5f, 0f);
                    }
                    catch { }
                    Cancel("缺少地图模块（关卡组 " + _groupName + " / " + _pendingKey
                        + (goneNames.Length > 0 ? "；不见了的 mod：" + goneNames : "") + "）", silent: true);
                    return;
                }
                if (g.levelDatas == null || g.levelDatas.Length == 0) { Cancel("关卡组 " + _groupName + " 里没有关卡"); return; }
                // 关卡组里只有一关是常态，先按存档标识定位；定不准再用列出的索引
                int idx = MatchByDataKey(g, _pendingKey);
                if (idx < 0 && g == _liveGroup && _liveIndex >= 0) idx = _liveIndex;
                if (idx < 0 && _pending.LevelIndex >= 0 && _pending.LevelIndex < g.levelDatas.Length) idx = _pending.LevelIndex;
                // 存档索引是 -1（战役/挑战关的关卡数据是运行时拼的，组里查不到）：
                // 组里只有一关时它只能是 0，多关时按关卡名/预制体名再对一遍。以前这里直接判"越界"中止，
                // 于是 SC-13 这类关存了就读不回来（试玩复现：读档中止：关卡索引越界（存档 -1，组内 1 关））。
                if (idx < 0 && g.levelDatas.Length == 1) idx = 0;
                if (idx < 0 && g.levelDatas.Length > 1)
                {
                    string want = (_pendingKey ?? "").Replace("名:", "");
                    for (int i = 0; i < g.levelDatas.Length; i++)
                    {
                        var ld = g.levelDatas[i];
                        if (ld == null) continue;
                        if (ld.name == want || ld.levelPrefab != null && ld.levelPrefab.name == want
                            || (!string.IsNullOrEmpty(want) && want.StartsWith(ld.name)))
                        { idx = i; break; }
                    }
                }
                if (idx < 0 || idx >= g.levelDatas.Length)
                {
                    Cancel("关卡索引越界（存档 " + _pending.LevelIndex + "，组内 " + g.levelDatas.Length + " 关）");
                    return;
                }
                // 关卡刚卸载、地图场景还在异步切换时就重载，装了塔配置编辑器的实例会原生崩溃（实测 3/3）；
                // 留一点空档让它把自己的东西收干净。
                if (ReloadCooldown > 0f && _leftLevelAt > 0f && now < _leftLevelAt + ReloadCooldown)
                {
                    if (!_cooldownLogged) { _cooldownLogged = true; ModLog.I("[读档] 退关后等 " + ReloadCooldown.ToString("0.##") + " 秒再重载关卡"); }
                    return;
                }
                _cooldownLogged = false;
                ModLog.I("[读档] 载入关卡 " + g.name + "#" + idx + "（" + g.levelDatas[idx].name + "）");
                // 用静默版替换 gm.LoadLevel：同一套流程，去掉关卡名/章节/任务三种播报和 7 秒等待
                // 走游戏自己的 LoadLevel，只把它内部的"给玩家看的动画时长"拨快到最短：
                // 自己重写一份载入流程（当年为了省 7 秒）在装了塔配置编辑器的实例里会原生崩溃，
                // 而游戏原版流程不会 —— 差别不在这 7 秒，重写成什么样都对不上，所以别再自己拼一遍。
                _fastAnimeBackup = _useFastAnime(gm);
                _quietDone = false;
                _readyFrames = 0;
                if (Plugin.FastLoadAnime.Value) _useFastAnime(gm) = true;
                _loadGroup = g; _loadIdx = idx;
                gm.LoadLevel(g, idx);
                // 剧情弹窗插件会在"进入关卡"时补播剧情：一进来就把它按住，别等到揭幕
                // 存档时剧情面板是关着的 ⇒ 整个读档窗口内不许它再被造出来（见 Patches/Suppress_StoryInfoPanel）
                SnapshotRestore.SuppressInfoPanel = !_pending.InfoPanelOpen;
                SnapshotRestore.ArmSuppressionFuse(45f);
                _phase = 2;
                _deadline = now + EnterTimeout;
                return;
            }

            if (_phase == 2)
            {
                if (!InLevel) return;
                // ★ 必须等静默载入整个协程走完（含最后的 CallEnableUIEvent）再还原。
                //   否则还原跑在它前面，它随后又把准备面板激活、把天气播报触发一遍 ——
                //   那正是"读档后准备面板还在、天气字幕又播一次"的原因。
                if (DebugStallQuietDone) _quietDone = false;   // 测试开关：故意让"静默载入没结束"这条路跑起来
                if (!_quietDone)
                {
                    // 静默载入没走完就一直等，但要把"在等什么"写出来 ——
                    // 试玩里出现过"读档后画面停在半成品且没有后续日志"，光看日志看不出卡在哪一步。
                    if (_phase2At <= 0f) _phase2At = now;
                    if (now - _phase2At > Phase2Timeout)
                    {
                        var g2 = Singleton<GameManager>.Instance?.currentLevelDataGroup;
                        Cancel("关卡载入没走完（等了 " + Phase2Timeout.ToString("0") + " 秒：静默载入协程没结束"
                            + "，当前组=" + (g2 == null ? "null" : g2.name) + "）");
                        return;
                    }
                    WaitLog(now, "等静默载入协程结束（_quietDone=false）");
                    return;
                }
                if (Plugin.RestoreDelayFrames.Value > 0 && _readyFrames < Plugin.RestoreDelayFrames.Value) { _readyFrames++; return; }
                var mtm = Singleton<MapTowerManager>.Instance;
                var md = Singleton<MapDataManager>.Instance;
                if (mtm == null || md == null) { WaitLog(now, "等地图管理器（MapTowerManager=" + (mtm == null ? "null" : "有") + " MapDataManager=" + (md == null ? "null" : "有") + "）"); return; }
                if (mtm.Towermap_Type == null || md.Width <= 0 || md.Height <= 0)
                {
                    if (_phase2At <= 0f) _phase2At = now;
                    if (now - _phase2At > Phase2Timeout)
                    {
                        Cancel("关卡载入没走完（等了 " + Phase2Timeout.ToString("0") + " 秒：地图形状没就绪"
                            + "，Towermap=" + (mtm.Towermap_Type == null ? "null" : "有") + " " + md.Width + "x" + md.Height + "）");
                        return;
                    }
                    WaitLog(now, "等地图形状（Towermap=" + (mtm.Towermap_Type == null ? "null" : "有") + " " + md.Width + "x" + md.Height + "）");
                    return;
                }

                var snap = _pending;
                int slot = PendingSlot;
                Cancel(null, true);
                ModLog.I("[读档] 关卡就绪，开始还原 slot " + slot + "（地图 " + md.Width + "x" + md.Height + "）");
                try { _useFastAnime(gm) = _fastAnimeBackup; } catch { }
                _quietUntil = UnityEngine.Time.realtimeSinceStartup + 5f;

                // 遮黑 → 还原 → 推进两帧 → 揭幕。
                // 还原本身在一帧内做完，玩家看不到中间态；但拖尾、粒子这些需要"再跑一帧"才成立的
                // 东西会在第一帧露出半成品（尾巴没长出来/特效还没铺开）。所以先用游戏自己的
                // 黑幕盖住，等推进两帧（一帧让世界走一步、一帧让渲染稳下来）之后再揭开。
                // 关卡身份核对：战役/挑战变体的关卡是运行时拼出来的，组的 levelDatas 里未必有它，
                // 存档里的索引可能是 -1。先比一下"现在载入的关卡"和"存档记的关卡"，不一致就明确喊出来，
                // 免得把 A 关的塔还原进 B 关的地图（试玩报的"读档后地图一片格子"就是这一类）。
                try
                {
                    string curKey = SnapshotCapture.LevelDataKeyOf(gm);
                    if (!string.IsNullOrEmpty(snap.LevelDataKey) && curKey != snap.LevelDataKey)
                        ModLog.W("[读档] 关卡身份不一致：存档=" + snap.LevelDataKey + " 现在=" + curKey
                            + "（存档索引=" + snap.LevelIndex + "，仍按现在载入的关卡还原）");
                }
                catch { }
                if (!Plugin.SkipCover.Value) CoverForRestore();
                _revealedSnap = snap;
                // 随机数：重建期间让游戏抽一条"占位序列"（哨兵种子），别把建塔/建敌/特效消耗
                // 算到玩家头上。揭幕前再把存档那一刻的状态钉回去 —— 这样读档之后玩家自己触发的
                // 加权随机（比如"3 个 1 还是 1 个 3"）和没读档时走同一条序列。
                try { RngState.Freeze(snap.RandomState); } catch (System.Exception e) { ModLog.W("[随机数] 冻结失败: " + e.Message); }

            // ★ 还原期间把时间冻住：这一步以前没做，结果是"从揭幕前的那几秒游戏还在跑"——
            //   塔会白打几发（视觉上黑幕后多出一把定格的箭）、敌人会往前挪几格、刷怪计时也走掉几帧。
            //   幕布本来就盖着，冻住对玩家零感知；揭幕末尾按存档/按钮档把倍速放回去（已有逻辑）。
            try { if (UnityEngine.Time.timeScale > 0f) { UnityEngine.Time.timeScale = 0f; ModLog.I("[读档] 还原期间冻结时间（timeScale=0），揭幕末尾再放回"); } }
            catch { }

            // ★ 结算档（在 Win/Lose 画面按 F5 存的那种）：那一刻"关卡已经结束"，敌人被清场、
            //   清场/无敌标记还在、时间条特殊进度是满的 —— 把这些按快照重建回来，得到的是一个
            //   "看着像战斗、其实永远不会结束"的假局面（这就是最早那批瓦片错位/特效不消失/黑幕的来源）。
            //   正确语义：结算档只记录"这局打完了"，读回来**不重建关卡内实体**，只恢复结算画面。
            //   做法很轻：把快照里的实体列表清空，Restore 自然什么都不建；相机/界面/时间/区域照常恢复。
            if (snap.LevelOver && !(Plugin.LoadSettlementSave != null && Plugin.LoadSettlementSave.Value))
            {
                ModLog.W("[结算档] 拒绝加载：这张档存于结算画面（LevelOver=true），那一刻游戏正在结束关卡，没有可继续的局面");
                try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("结算存档不能继续", 0.4f, 2.2f, 0.5f, 0f); } catch { }
                Cancel("这是结算画面存的档，没有可继续的局面（Advanced/LoadSettlementSave 可强制加载）");
                return;
            }
            if (snap.LevelOver)
            {
                int nt = snap.Towers != null ? snap.Towers.Count : 0;
                int ne = snap.Enemies != null ? snap.Enemies.Count : 0;
                int nb = snap.Bullets != null ? snap.Bullets.Count : 0;
                if (snap.Towers != null) snap.Towers.Clear();
                if (snap.Enemies != null) snap.Enemies.Clear();
                if (snap.Bullets != null) snap.Bullets.Clear();
                if (snap.Particles != null) snap.Particles.Clear();
                if (snap.OneShotVfx != null) snap.OneShotVfx.Clear();
                _settlementOnly = true;
                _settlementState = snap.LevelState;
                ModLog.I("[结算档] LevelOver=true ⇒ 不重建关卡内实体（塔" + nt + "/敌" + ne + "/弹" + nb
                    + " 已跳过），只恢复结算画面；关卡状态将按存档写回 " + snap.LevelState);
            }
                var __swr = System.Diagnostics.Stopwatch.StartNew();
                if (_loadSw == null) _loadSw = System.Diagnostics.Stopwatch.StartNew();
                SnapshotRestore.Restore(snap);
                __swr.Stop();
                ModLog.I("[性能] 字段还原耗时 " + __swr.ElapsedMilliseconds + "ms（首次含反射预热）");
                if (!Plugin.SkipReveal.Value) Plugin.Instance.StartCoroutine(RevealAfterRestoreIE());
                else
                {
                    // 不走揭幕协程时，压制标记必须在这里放开，否则会一直吞掉剧情卡片
                    SnapshotRestore.SuppressInfoPanel = false;
                    try { SnapshotRestore.ReconcileInputBlock("跳过揭幕"); } catch { }
                    try { Singleton<ScreenVFXManager>.Instance?.FadeOut(0.12f); } catch { }
                }
                Singleton<DamageNumberManager>.Instance?.CreateTitleText("已读取", 0.3f, 1.5f, 0.5f, 0f);
            }
        }

        /// <summary>还原期间把画面遮黑（用游戏自己的 FadeUI，不额外造 Canvas）。</summary>
        static void CoverForRestore()
        {
            try
            {
                CurtainKeeper.Show();
                var sm = Singleton<ScreenVFXManager>.Instance;
                if (sm == null || sm.fadeVFX == null || sm.fadeVFX.fadeUI == null)
                {
                    ModLog.I("[读档] 没有 FadeUI，无法遮黑（跳过）");
                    return;
                }
                var cg = sm.fadeVFX.fadeUI.GetComponent<CanvasGroup>();
                if (cg != null)
                {
                    cg.DOKill();
                    cg.alpha = 1f;
                }
                sm.fadeVFX.fadeUI.color = sm.defaultFadeColor;
                ModLog.I("[读档] 还原期间已上黑幕，揭幕前会推进 2 帧");
            }
            catch (System.Exception e) { ModLog.W("[读档] 遮黑失败: " + e.Message); }
        }

        /// <summary>推进两帧（世界走一步 + 渲染稳一帧）再揭幕，保证第一眼看到的是成品。</summary>
        static Snapshot _revealedSnap;
        static System.Diagnostics.Stopwatch _loadSw;

        /// <summary>启动方式：暂停启动（无视存档里的倍速，进去就停）。</summary>
        public static bool OptForcePause;
        /// <summary>启动方式：预备启动（进去进预备模式、必然暂停，显示开始游戏与选塔按钮）。</summary>
        public static bool OptForcePrepare;

        /// <summary>读档开始前的倍速，揭幕后还回去（读档期间强制 1 倍）。</summary>
        static float _savedTimeScale = 1f;

        static System.Collections.IEnumerator RevealAfterRestoreIE()
        {
            ModLog.I("[读档] 揭幕协程启动");
            yield return null;
            yield return null;
            // 关卡自己的"占位塔替换 / 预置塔"协程常常比我们晚几帧才落地，
            // 所以清点要分几次做：多出来的（快照里没有的）塔一律清掉，只留快照那一套。
            try { SnapshotRestore.ReconcileTowers(_revealedSnap, "揭幕前"); }
            catch (System.Exception e) { ModLog.W("[读档] 塔对账(揭幕前)失败: " + e.GetType().Name + " " + e.Message); }
            for (int i = 0; i < 10; i++) yield return null;
            try { SnapshotRestore.RestoreInfoPanel(_revealedSnap, "揭幕后", false); } catch { }
            try { SnapshotRestore.RetryPendingEnemyInits("10 帧后"); } catch (System.Exception e) { ModLog.W("[读档] 敌人 Init 重试失败: " + e.Message); }
        try { SnapshotRestore.ReconcileTowers(_revealedSnap, "10 帧后"); }
            catch (System.Exception e) { ModLog.W("[读档] 塔对账(10帧)失败: " + e.GetType().Name + " " + e.Message); }
            for (int i = 0; i < 30; i++) yield return null;
            try { if (Plugin.AutoDiag != null && Plugin.AutoDiag.Value) DebugDriver.ArmAutoDiag(4.5f); } catch { }
            try { SnapshotRestore.RetryPendingEnemyInits("40 帧后"); } catch (System.Exception e) { ModLog.W("[读档] 敌人 Init 重试失败: " + e.Message); }
        try { SnapshotRestore.ReconcileTowers(_revealedSnap, "40 帧后"); }
            catch (System.Exception e) { ModLog.W("[读档] 塔对账(40帧)失败: " + e.GetType().Name + " " + e.Message); }
            // 塔对账跑完（塔是最终实例了）、敌人也已落地，这时候才接锁定目标，否则接的是即将被替换的旧塔。
            try { SnapshotRestore.RestoreTowerLocks(_revealedSnap); }
            catch (System.Exception e) { ModLog.W("[读档] 接锁定目标失败: " + e.GetType().Name + " " + e.Message); }
            // 塔定下来之后重建占用表：CanBuild 的最后一个条件就是这张表，不重建的话
            // "看着有塔的格子"照样能建（cris 报的那条）。
            try { SnapshotRestore.RebuildTowerOccupancy("塔对账后"); }
            catch (System.Exception e) { ModLog.W("[占用] 重建失败: " + e.GetType().Name + " " + e.Message); }
            // 倍速跟着人走：重载关卡时游戏自己会 ResetData 把时间缩放拨回 1，
            // 推到最后一帧再还回去，免得被关卡收尾再覆盖一次。
            // 玩家没按过「开始游戏」就读档：存档是战斗态就替他把开始游戏走了（否则会一直停在预备）
            if (!OptForcePrepare) { try { SnapshotRestore.EnterMatchState(_revealedSnap, "揭幕后"); } catch { } }

            if (_pausedAtSave)
            {
                UnityEngine.Time.timeScale = 0f;
                SnapshotRestore.AlignPauseButton();
                ModLog.I("[读档] 存档时是暂停的 ⇒ 读档后保持暂停（timeScale=0，倍速按钮停在暂停档）");
            }
            else if (OptForcePause || OptForcePrepare) { /* 下面统一处理 */ }
            else if (_speedBefore > 0f && !Mathf.Approximately(_speedBefore, UnityEngine.Time.timeScale))
            {
                SpeedKeeper.Apply(_speedBefore);
                ModLog.I("[读档] 倍速沿用读档前的 x" + _speedBefore.ToString("0.##") + "（重载关卡会把它拨回 1）");
            }
            // 启动方式（界面上的两个勾选框）：预备启动 > 暂停启动，都是"进去就停住"。
            if (OptForcePrepare || OptForcePause)
            {
                try
                {
                    if (OptForcePrepare)
                    {
                        Singleton<LevelStateManager>.Instance.CurrentLevelState = LevelState.Preparation;
                        try { PrepareBarProbe.MoveIn(); } catch { }
                        ModLog.I("[读档] 预备启动：已切到预备模式并暂停（显示开始游戏/选塔）");
                    }
                    UnityEngine.Time.timeScale = 0f;
                    _holdPauseUntil = UnityEngine.Time.realtimeSinceStartup + 4f;   // 只按住 4 秒（游戏在 2~3 秒内会拨回一次），玩家一动就立刻放开
                    SnapshotRestore.AlignPauseButton();
                    ModLog.I("[读档] " + (OptForcePrepare ? "预备启动" : "暂停启动") + "：timeScale=0，无视存档里的倍速");
                }
                catch (System.Exception e) { ModLog.W("[读档] 启动方式设置失败: " + e.Message); }
            }

            // 迟到一遍：弹窗、建造栏、天气字幕这些常被关卡自己的时序在载入后又推一次，
            // 所以等安静窗口快结束时，按存档里的状态再摆一次 —— 目标不是"禁掉它们"，
            // 而是让读档后的画面等于存档那一刻（字幕播到哪、哪块面板开着）。
            for (int i = 0; i < 60; i++) yield return null;
            if (_revealedSnap != null)
            {
                try { UISnapshot.HideDescribe("读档后"); } catch { }
                try { UISnapshot.RestoreNodes(_revealedSnap.UINodes); } catch (System.Exception e) { ModLog.W("[读档] 面板补摆失败: " + e.Message); }
                try { UISnapshot.ApplyBroadcasts(_revealedSnap.Broadcasts); } catch (System.Exception e) { ModLog.W("[读档] 字幕补摆失败: " + e.Message); }
        // 揭幕前再回填一次静态状态：关卡自己的 ScanMap/Reset 在载入过程中会清掉一批静态容器
        // （天蓝矿的产量余数 ProductionRemainders 就是这么被清空的，804 项还原成功但读出来是 0 项）。
        if (_revealedSnap != null && _revealedSnap.StaticFields != null && _revealedSnap.StaticFields.Count > 0)
        {
            try
            {
                LevelSaveMod.Core.StaticModStateIO.Apply(_revealedSnap.StaticFields);
                ModLog.I("[静态] 揭幕前二次回填（等关卡自己的 Reset 跑完）");
            }
            catch (System.Exception e) { ModLog.W("[读档] 静态二次回填失败: " + e.Message); }
        }
        // mod 的静态字典（键是场景对象、值是自定义类）：要等对象都在了才回填。
        // 实例是 Re: End of Hakuran 的 Stage7_8Controller→ControllerData（第 5 天五个事件 flag）。
        if (_revealedSnap != null && _revealedSnap.ModObjectDicts != null && _revealedSnap.ModObjectDicts.Count > 0)
        {
            try { LevelSaveMod.Core.ModObjectDictIO.Apply(_revealedSnap.ModObjectDicts); }
            catch (System.Exception e) { ModLog.W("[读档] mod 静态字典回填失败: " + e.Message); }
        }
        // 随机数状态最后再写回一次。读档重建（建塔、建敌、生成特效、静态回填）本身会抽不少随机，
        // 这些消耗不该算到玩家头上 —— 否则读档之后那几次「加权随机」的结果会被重建过程带走。
        if (_revealedSnap != null && !string.IsNullOrEmpty(_revealedSnap.RandomState))
        {
            try { LevelSaveMod.Core.RngState.Restore(_revealedSnap.RandomState); ModLog.I("[随机数] 揭幕前钉回存档状态（重建期间用的是哨兵序列）"); }
            catch (System.Exception e) { ModLog.W("[读档] 随机数收尾回填失败: " + e.Message); }
        }

        // mod 挂在塔上的自定义数据也要再回填一次：塔配置编辑器会在塔生成/面板初始化时
        // 重建自己的 塔自定义数据类，我们第一次写进去的升级历史会被它盖掉（实测：写了 21/22 条，读出来 0 条）。
        if (_revealedSnap != null && _revealedSnap.ModTowerData != null && _revealedSnap.ModTowerData.Count > 0)
        {
            try
            {
                LevelSaveMod.Core.ModTowerDataIO.Apply(_revealedSnap.ModTowerData);
                ModLog.I("[mod塔数据] 揭幕前二次回填");
            }
            catch (System.Exception e) { ModLog.W("[读档] mod塔数据二次回填失败: " + e.Message); }
        }
                // 相机也再盖一次：载入后的入场缩放会把 size 拽回 startSize（实测 5.52 → 6.00）
                if (_revealedSnap != null) { try { LevelSaveMod.Core.SnapshotRestore.RestoreCameraLate(_revealedSnap); } catch (System.Exception e) { ModLog.W("[读档] 相机二次回填失败: " + e.Message); } }
                try { LevelSaveMod.Core.SnapshotRestore.RestoreLevelModeLate(_revealedSnap); } catch (System.Exception e) { ModLog.W("[读档] 模式状态回填失败: " + e.Message); }
                try { LevelSaveMod.Core.SnapshotRestore.RestoreTimeBarLate(_revealedSnap); LevelSaveMod.Core.SnapshotRestore.ArmTimeBarLate(_revealedSnap); } catch (System.Exception e) { ModLog.W("[流程] 时间条回填失败: " + e.Message); }
                try { LevelSaveMod.Core.SnapshotRestore.RestoreAudioLate(_revealedSnap); } catch (System.Exception e) { ModLog.W("[读档] 音乐回填失败: " + e.Message); }
                // 滤镜：天气 buff 重放 + 按时间态重设色调（CheckTimeState 只在切态时 SetTone，读档不触发切换）
                try { LevelSaveMod.Core.SnapshotRestore.RestoreWeatherLate(_revealedSnap, "揭幕前"); } catch (System.Exception e) { ModLog.W("[滤镜] 揭幕前重设失败: " + e.Message); }
                // 定步长：把 Time.deltaTime 接管成 1/fixedDeltaTime（模式 1/2 时），长期才能逐位复现。
                try { LevelSaveMod.Core.DeterministicReplay.OnLoadDone(); } catch { }
                // 结算档：实体一个都没建，这里只把"关卡状态"写回存档那一刻，让结算界面重新出现。
                // 必须写在协程体内 —— 结尾那段（_revealedSnap 已置 null 之后）里的分支是死代码。
                if (_settlementState >= 0)
                {
                    try
                    {
                        var ls0 = Singleton<LevelStateManager>.Instance;
                        var want0 = (LevelState)_settlementState;
                        if (ls0 != null && (want0 == LevelState.Win || want0 == LevelState.Lose))
                        {
                            ls0.CurrentLevelState = want0;
                            ModLog.I("[结算档] 已按结算态恢复：LevelState=" + ls0.CurrentLevelState + "（塔/敌/弹均未重建）");
                            try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("这是结算存档（只显示结算画面）", 0.4f, 2.2f, 0.5f, 0f); } catch { }
                        }
                    }
                    catch (System.Exception e) { ModLog.W("[结算档] 写回结算态失败: " + e.Message); }
                    _settlementState = -1;
                    _settlementOnly = false;
                }
                if (_revealedSnap != null && _revealedSnap.PrepareBarIn) { try { PrepareBarProbe.MoveIn(); } catch (System.Exception e) { ModLog.W("[读档] 建造栏补滑失败: " + e.Message); } }
            }

            // 最后一步：把"当时点开的那座塔"选回来。必须等塔全部补建完（上面那几轮对账），
            // 否则选中的是马上就要被换掉的旧实例，详情页会被清空。仍盖在黑幕里，玩家看不到过程。
            if (_revealedSnap != null && _revealedSnap.HasSelectedTower)
            {
                try { SnapshotRestore.RestoreSelectedTower(_revealedSnap); }
                catch (System.Exception e) { ModLog.W("[读档] 选中塔补选失败: " + e.Message); }
            }
            // 塔集合到此为止（补选/收尾都不会再建塔），占用表再收口重建一次。
            try { SnapshotRestore.RebuildTowerOccupancy("揭幕前收口"); } catch { }

            // 揭幕前最后复查一次剧情面板：插件常在载入后好几帧才把卡片推上来，10 帧后那次看不见它；这次同时解除压制
            // 揭幕前复查：把已弹出的关掉，但**不解除压制**。
            // 依据实测：剧情插件有延时弹窗（DelayCreatePatch），读档后 9 秒内还会补推一张，
            // 于是"存档时没有卡 → 读档 9 秒后又弹出来 → 键盘又被锁"。压制再顶 20 秒。
            try { SnapshotRestore.RestoreInfoPanel(_revealedSnap, "揭幕前复查", false); } catch { }
            SnapshotRestore.ArmSuppressionFuse(20f);
            // 输入锁对账：读档后 1-4 选卡、空格开战全哑，多半是 IgnoreInput 卡在 true（面板开了没关）
            try { SnapshotRestore.ReconcileInputBlock("揭幕后"); } catch { }

            // 调试用的一次性连拍（_特效连拍.json 在才拍，拍前自动改名），正常游玩不会触发
            if (ModLog.Enabled && Plugin.Instance != null) Plugin.Instance.StartCoroutine(ShotBurst.Run("burst"));
            // 倍速还回去：优先存档里记的，其次读档前那个
        // 【实测 2026-11-20】暂停的存档走到这里曾被重新设回 1 倍 ⇒ 症状正是
        // 「暂停按钮按着，但时间是跑的」（按钮档被 AlignPauseButton 设成暂停，timeScale 却被这里改成 1）。
        // 存档是暂停的就让它停着，最后一步不要再动。
        // 启动方式（暂停启动/预备启动）也必须在**最后一步**生效：上面那次（揭幕前）设了 0，
        // 走到这里又被"倍速还原"改回存档里的倍速，就是"暂停按钮按着但时间在跑"的真凶。
        bool wantStop = OptForcePause || OptForcePrepare;
        if (_pausedAtSave || wantStop)
        {
            UnityEngine.Time.timeScale = 0f;
            SnapshotRestore.AlignPauseButton();
            ModLog.I("[读档] 保持暂停：最后一步不改倍速，timeScale=" + UnityEngine.Time.timeScale.ToString("0.##")
                + (_pausedAtSave ? "（存档时就是暂停的）" : OptForcePrepare ? "（预备启动）" : "（暂停启动）"));
        }
        else
        {
            float wantScale = _revealedSnap != null && _revealedSnap.TimeScale > 0f
                ? _revealedSnap.TimeScale
                : (_savedTimeScale > 0f ? _savedTimeScale : 1f);   // 存档/读档前都是 0 时用 1，别把玩家留在冻结状态
            if (wantScale > 0f && Math.Abs(UnityEngine.Time.timeScale - wantScale) > 0.01f)
            {
                UnityEngine.Time.timeScale = wantScale;
                ModLog.I("[读档] 倍速还原 → " + wantScale.ToString("0.##"));
            }
        }
        // 时间与状态的**唯一**最终决定点：上面那些步骤（存档状态回填、倍速还原、按钮对齐）各写各的，
        // 只要启动方式要停表，就由这里统一覆盖一次，别人不再管。
        try
        {
            var lsm = Singleton<LevelStateManager>.Instance;
            if (OptForcePrepare && lsm != null) lsm.CurrentLevelState = LevelState.Preparation;
            // 状态和倍速必须自洽：**准备态就是停表的**（游戏自己的准备阶段 timeScale=0，
            // 玩家按「开始游戏」才走）。否则时间会一路跑到黄昏，关卡把"作战开始"的事件链跑掉，
            // 表现就是 cris 报的「时间走到黄昏相当于开战了 / 什么操作都做不了」。
            bool finalPrepare = lsm != null && lsm.CurrentLevelState == LevelState.Preparation;
            bool stop = _pausedAtSave || OptForcePause || OptForcePrepare || finalPrepare;
            // ★ 关键：走游戏自己的「显示全部 HUD」入口。
            //   面板用的是 MovePanel（划入/划出），读档重载后它们停在"已经划出去"的位置——
            //   实测读档后 BuildButtonGroup 从 (20,240)-(260,960) 跑到 (-230,240)-(10,960)、
            //   UpgradeButtonGroup 从 (460,0)-(1460,240) 跑到 (460,-240)-(1460,0)，也就是整块滑出了画面。
            //   CallEnableUIEvent 会让各控制器 MoveIn() 并按 CurrentTowerList 重建建造栏按钮，
            //   所以必须放在"选卡清单回填"之后、时钟/状态最终决定之前。
            try
            {
                var gmUi = Singleton<GameManager>.Instance;
                if (gmUi != null && gmUi.currentLevelData != null)
                {
                    LevelEventHander.CallEnableUIEvent(gmUi.currentLevelData);
                    LevelEventHander.CallRefreshBuildButtonEvent();
                    ModLog.I("[读档] 已调游戏自己的 CallEnableUIEvent + CallRefreshBuildButtonEvent（把划出去的面板划回来、重建建造栏）");
                }
            }
            catch (System.Exception e) { ModLog.W("[读档] 恢复 HUD 失败: " + e.Message); }

            // 建造栏刚被 CreateButtons 重建过，每张卡的冷却都是 0；必须按存档填回去。
            try { if (_revealedSnap != null) SnapshotRestore.RestoreBuildCooldowns(_revealedSnap); } catch { }

            if (finalPrepare)
            {
                // 准备态必须把「开始游戏 / 选塔」这颗按钮重新摆出来，否则玩家看着是准备阶段却点不动
                // （cris 报的"什么操作都做不了"）。
                try
                {
                    var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                    if (pp != null) { pp.MoveInButtons(); ModLog.I("[读档] 准备态：已把开始游戏/选塔按钮摆回面板"); }
                }
                catch (System.Exception e) { ModLog.W("[读档] 准备态摆按钮失败: " + e.Message); }
            }
            if (stop)
            {
                if (lsm != null) lsm.SetTimeScale(0f); else UnityEngine.Time.timeScale = 0f;
                SnapshotRestore.AlignPauseButton();
                ReleaseHold("最终决定点已生效，不需要再看护");
            }
            // ★ 必须放在 AlignPauseButton 之后：那次对齐会把 canClick 打开，
            //   而准备阶段按空格本不该动时间（原版 TimeScaleController.OnStartSelectTowerEvent 门）。
            // ★ 战斗态的存档：上面那句 CallEnableUIEvent 会把「开始游戏 / 选塔」按钮又摆出来
            //   （PreparePanelController.OnEnableUIEvent → MoveInButtons，无条件），
            //   战斗里没人再收 —— 于是玩家看到「游戏在跑，但开始游戏/选塔还在」。
            //   用游戏自己的 OnEndSelectTowerEvent 把它收回去（只收按钮，不触发刷怪）。
            if (!finalPrepare)
            {
                try
                {
                    var pp2 = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                    if (pp2 != null) { pp2.OnEndSelectTowerEvent(); ModLog.I("[读档] 战斗态：已收回开始游戏/选塔按钮（OnEndSelectTowerEvent → MoveOutButtons）"); }
                }
                catch (System.Exception e) { ModLog.W("[读档] 收回准备按钮失败: " + e.Message); }
            }
            if (finalPrepare) SnapshotRestore.SealPreparationClock();
            else if (!stop)
            {
                // 传"存档里的倍速"，不是"当前 timeScale"：中途几步可能已经把它改过，
                // 传当前值等于把改动过的结果当目标（自定义倍速就丢在这一步）。
                float intended = (_revealedSnap != null && _revealedSnap.TimeScale > 0f)
                    ? _revealedSnap.TimeScale : UnityEngine.Time.timeScale;
                SnapshotRestore.OpenFightClock(intended);
                // 按钮档之外的自定义倍速（mod 设的 5/10/40）在 OpenFightClock 里不会点按钮，
                // 这里再钉一次，保证最终就是存档里那个值。
                if (intended > 0f && Math.Abs(UnityEngine.Time.timeScale - intended) > 0.01f)
                {
                    UnityEngine.Time.timeScale = intended;
                    ModLog.I("[读档] 自定义倍速钉回 → " + intended.ToString("0.##"));
                }
            }
            // 时钟回正必须在上面的冻结之后：揭幕那 1~3 秒游戏一直按 deltaTime 往前推，
            // 不写回就会看到「读档后时间前进一小段」（准备态存档尤其明显，因为它本该一秒都不走）。
            try { if (_revealedSnap != null) SnapshotRestore.ResyncTimeAtEnd(_revealedSnap); } catch { }
            // 关卡加载尾巴还在跑（倍速 1、levelStarted 还 true），继续按 6 秒，确认回到准备态才收手
            try { if (_revealedSnap != null && (finalPrepare || _pausedAtSave)) SnapshotRestore.ArmClockHold(_revealedSnap, 6f); } catch { }

            ModLog.Always("[读档] 最终时钟/状态：状态=" + (lsm != null ? lsm.CurrentLevelState.ToString() : "?")
                + " timeScale=" + UnityEngine.Time.timeScale.ToString("0.##")
                + "（" + (_pausedAtSave ? "存档暂停" : OptForcePrepare ? "预备启动" : OptForcePause ? "暂停启动" : "照存档") + "）");
        }
        catch (System.Exception e) { ModLog.W("[读档] 最终时钟/状态写入失败: " + e.Message); }
        _savedTimeScale = 1f;
        // ★ 揭幕之后这份快照就没用了：一个快照展开后是几十 MB 的对象图，
        //   连续读档时留着它会让内存一路涨（实测连读几次就吃掉好几个 GB）。
        //   所有需要它的步骤都在上面跑完了，这里直接放掉。
        try
        {
            if (_loadSw != null)
            {
                _loadSw.Stop();
                ModLog.I("[性能] 读档总耗时 " + _loadSw.ElapsedMilliseconds + "ms（点读到揭幕结束；首次最久，之后会明显变短）");
                _loadSw = null;
            }
        }
        catch { }
        _pending = null;
        _revealedSnap = null;
        // 幕布再多盖 1.6 秒：读档后游戏会把时间条的特殊进度条拉满一瞬（实测 +1s 时 特殊=1.00、+3s 才回 0），
            // 这段"闪一下全黄"正好落在幕布后面，玩家看不到。
            // 别的 mod（塔配置编辑器）在这里重放它们写进 TowerData_SO 的配置：
            // 我们上面恢复字段会盖掉它们的值，放在这里就盖在最后、又还在幕布后面。
            // 老存档可能在「通关结算中」存过：那种档读回来状态一定不一致（敌人无敌/清场标记/时间条全黄）。
            // 现在存档端已经拒绝这种时刻，这里只负责把老档说清楚，别让人以为是随机 bug。
            if (_settlementOnly && _revealedSnap != null)
            {
                // 结算档：只把"关卡状态"写回存档那一刻，让游戏自己的结算界面重新出现。
                // 关卡内实体一个都没建（见前面清空列表那段），所以不会再出现"敌人无敌/特效不散/瓦片错位"。
                try
                {
                    var ls = Singleton<LevelStateManager>.Instance;
                    var want = (LevelState)_revealedSnap.LevelState;
                    if (ls != null && (want == LevelState.Win || want == LevelState.Lose))
                        ls.CurrentLevelState = want;
                    ModLog.I("[结算档] 已按结算态恢复：LevelState=" + (ls != null ? ls.CurrentLevelState.ToString() : "?")
                        + "（塔/敌/弹均未重建）");
                    try { Singleton<DamageNumberManager>.Instance?.CreateTitleText("这是结算存档（只显示结算画面）", 0.4f, 2.2f, 0.5f, 0f); } catch { }
                }
                catch (System.Exception e) { ModLog.W("[结算档] 写回结算态失败: " + e.Message); }
                _settlementOnly = false;
            }
            try { 读档事件.Fire(); } catch (System.Exception e) { ModLog.W("[读档事件] 广播失败: " + e.Message); }
            读档窗口.Close();
            ModLog.I("[读档窗口] 关窗（还原与广播都完成）");
            CurtainKeeper.HideLater(1.6f, 0.25f);      // 幕布淡出，这时候才让玩家看到成品
            try { Singleton<ScreenVFXManager>.Instance?.FadeOut(0.12f); }
            catch (System.Exception e) { ModLog.W("[读档] 揭幕失败: " + e.Message); }
            ModLog.I("[读档] 已推进 2 帧，揭幕");
        }

        // ---- 静默载入所需的私有字段 ----
        static readonly AccessTools.FieldRef<GameManager, List<GameObject>> _startTowerList =
            AccessTools.FieldRefAccess<GameManager, List<GameObject>>("startTowerList");
        static readonly AccessTools.FieldRef<GameManager, bool> _isLevelCreated =
            AccessTools.FieldRefAccess<GameManager, bool>("isLevelCreated");
        static readonly AccessTools.FieldRef<GameManager, bool> _useFastAnime =
            AccessTools.FieldRefAccess<GameManager, bool>("useFastAnime");
        static readonly AccessTools.FieldRef<GameManager, bool> _isManagerInited =
            AccessTools.FieldRefAccess<GameManager, bool>("isManagerInited");

        /// <summary>
        /// 新本体（2026-11-29 那版）给 `GameManager.UnloadLevel` 加了 `if (isManagerInited)` 闸门：
        /// 字段为 false 时整段退出流程（CallLevelOverEvent / CallUIDisableEvent / UnloadLevelIE 协程）全部跳过。
        /// 而胜利只触发一次 —— `LevelTimeManager.TimeUpdate` 第 156 行调完 UnloadLevel 就 return，
        /// 那时 CurrentDay 已被推过越界，之后每帧都在 136 行直接 return ⇒ 被跳过就等于"通关后永远退不出去"，
        /// 而且不抛异常、不写日志。所以静默载入退场时，这个不变量必须由我们补上。
        /// </summary>
        internal static bool ManagerInited()
        {
            var gm = Singleton<GameManager>.Instance;
            return gm != null && _isManagerInited(gm);
        }

        internal static void EnsureManagerInited(GameManager gm, string why)
        {
            if (gm == null) return;
            if (_isManagerInited(gm)) return;
            _isManagerInited(gm) = true;
            ModLog.W("[静默载入] isManagerInited 原本是 false，已补成 true（" + why + "）——不补的话通关会被新本体的闸门吞掉");
        }

        /// <summary>
        /// 静默载入关卡。照抄 GameManager.LoadLevelIE 的顺序（见 ExportedProject/Assets/Scripts/Assembly-CSharp/GameManager.cs:209），
        /// 只删掉"给玩家看"的部分：
        ///
        ///   原版 234 行 CreateTitleText(关卡名, 1, 6, 1, 1)      ⇒ 删
        ///   原版 235 行 CreateDescribeText(章节-关卡, 1, 2, .5, 1) ⇒ 删
        ///   原版 238 行 CreateDescribeText(任务描述, .5, 3, 1)     ⇒ 删
        ///   原版 232 / 242 / 255 / 264 四处 WaitForSecondsRealtime(1+2+1+3=7 秒) ⇒ 压到 2 帧
        ///   原版 251 行 CallStartSelectTowerEvent(first:true)      ⇒ 删（那是"开始选塔/天气"，
        ///                                                          会弹选塔面板、播天气字幕、把状态压回准备态）
        ///
        /// 保留全部"让关卡真正成立"的步骤：清池、LoadSceneAsync、写 currentLevelData/Group/Index、
        /// 恢复 LockTower 的临时塔表、TryCreateLevelPrefab、CallLevelLoadedEvent、CallLevelStartEvent、
        /// isManagerInited=true、FadeOut、CallEnableUIEvent。
        /// </summary>
        public static IEnumerator LoadLevelQuietIE(LevelDataGroup_SO group, int index)
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null || group == null || group.levelDatas == null || index < 0 || index >= group.levelDatas.Length)
                yield break;

            var sm = Singleton<ScreenVFXManager>.Instance;
            try { Singleton<AudioManager>.Instance.FadeOutLoopMusic(AudioType.BGM); } catch (Exception e) { ModLog.W("[静默载入] 音乐: " + e.Message); }
            try { sm.FadeIn(sm.defaultFadeColor, 0.75f); } catch (Exception e) { ModLog.W("[静默载入] 淡入: " + e.Message); }
            yield return new WaitForSecondsRealtime(0.75f);

            try { Singleton<PoolManager>.Instance.ClearObject(); } catch { }
            yield return SceneManager.LoadSceneAsync(Singleton<ConstManager>.Instance.gameConstConfig.battleSceneIndex);
            if (gm == null) yield break;

            gm.currentLevelData = group.levelDatas[index];
            gm.currentLevelDataGroup = group;
            gm.currentChallengeIndex = index;
            _startTowerList(gm) = Singleton<GameDataManager>.Instance.CurrentTowerList;
            if (group.levelDatas[index].levelGameMode == GameMode.LockTower)
                Singleton<GameDataManager>.Instance.CurrentTowerList = group.levelDatas[index].lockModeTowers;

            _isLevelCreated(gm) = false;
            _isManagerInited(gm) = false;
            // 中间任何一步抛异常（TryCreateLevelPrefab、CallLevelLoadedEvent 的订阅者、CallLevelStartEvent…）
            // 都会让迭代器当场结束。旧本体不在乎（UnloadLevel 无条件执行），新本体会因此把通关吞掉 ⇒ 用 finally 兜住。
            try
            {
                gm.TryCreateLevelPrefab();

                // 原版在这里等 1 秒播关卡名；我们只让一帧过去，让 Instantiate 的 Awake 跑完
                if (Plugin.QuietFullWait.Value) yield return new WaitForSecondsRealtime(1f);
                yield return null;
                yield return null;

                LevelEventHander.CallLevelLoadedEvent(gm.currentLevelData);
                LevelEventHander.CallLevelStartEvent(gm.currentLevelData);
                // ★ 默认不调 CallStartSelectTowerEvent(first:true)（选塔/天气入口会压回准备态）
                if (Plugin.QuietCallSelect.Value) { try { LevelEventHander.CallStartSelectTowerEvent(true); } catch (Exception e) { ModLog.W("[静默载入] 选塔事件: " + e.Message); } }
            }
            finally { EnsureManagerInited(gm, "静默载入退场"); }

            yield return null;
            try { sm.FadeOut(); } catch { }
            if (Plugin.QuietFullWait.Value) yield return new WaitForSecondsRealtime(2f + 1f + 3f);
            yield return null;
            LevelEventHander.CallEnableUIEvent(gm.currentLevelData);

            ModLog.I("[静默载入] 完成 " + group.name + "#" + index + "（播报已跳过）");
            ArmUiFallback();
            _quietDone = true;
            _quietUntil = UnityEngine.Time.realtimeSinceStartup + 5f;   // 覆盖还原之后那几帧
        }

        static int MatchByDataKey(LevelDataGroup_SO g, string key)
        {
            if (string.IsNullOrEmpty(key) || g?.levelDatas == null) return -1;
            if (key.StartsWith("名:"))
            {
                string want = key.Substring(2);
                // 组本身就是那一关（mod 造出来的组常常"一组一关"），显示名对上就算。
                if (!string.IsNullOrEmpty(g.levelNameText) && g.levelNameText == want) return 0;
                for (int i = 0; i < g.levelDatas.Length; i++)
                    if (g.levelDatas[i] != null && g.levelDatas[i].name == want) return i;
                return -1;
            }
            for (int i = 0; i < g.levelDatas.Length; i++)
                if (g.levelDatas[i] != null && g.levelDatas[i].name == key) return i;
            return -1;
        }

        // 每 2 秒把"卡在等什么"写一次，日志才解释得清（试玩反馈：只看到载入关卡那行就没了后续）
        static float _waitLoggedAt = -1f;
        static string _waitLast;
        static float _readStartAt;
        static float _phase2At;
        static LevelDataGroup_SO _loadGroup;
        static int _loadIdx = -1;

        static void WaitLog(float now, string why)
        {
            if (why == _waitLast && _waitLoggedAt > 0f && now - _waitLoggedAt < 2f) return;
            _waitLast = why;
            _waitLoggedAt = now;
            ModLog.I("[读档] 等待 " + (now - _readStartAt).ToString("0.0") + "s：" + why);
        }

        /// <summary>还原阶段（关卡已载入、还没开始还原）最多等多久，超了就中止并把幕布还回去。</summary>
        internal static float Phase2Timeout = 20f;

        /// <summary>测试开关：假装"静默载入协程没结束"，用来验证超时兜底真的会中止并撤幕布。</summary>
        internal static bool DebugStallQuietDone;

        public static void Cancel(string why = null, bool silent = false)
        {
            if (!silent && !string.IsNullOrEmpty(why))
                ModLog.E("[读档] 跨关卡读取中止：" + why + "（slot " + PendingSlot + "）");
            if (!silent) CurtainKeeper.Hide(0.2f);   // 中止了要把幕布与音量还回去，别把玩家关在黑屏里
            // ★ 中止发生在"关卡载到一半"时（超时最常见），只撤幕布会把半成品地图直接亮给玩家
            //   —— 试玩反馈的"读档后一片格子、塔没建出来、时间还在走"就是这个画面。
            //   这里调用游戏自己的 LoadLevel 把这一关重新走一遍：玩家至少落在一个完整、可玩的关卡里。
            if (!silent && why != null && _loadGroup != null && _loadIdx >= 0 && InLevel)
            {
                try
                {
                    ModLog.W("[读档] 中止后重建关卡 " + _loadGroup.name + "#" + _loadIdx + "（不还原存档，只把这一关重新载入成完整状态）");
                    var gm2 = Singleton<GameManager>.Instance;
                    if (gm2 != null) gm2.LoadLevel(_loadGroup, _loadIdx);
                }
                catch (System.Exception e) { ModLog.W("[读档] 中止后重建关卡失败: " + e.GetType().Name + " " + e.Message); }
            }
            _loadGroup = null; _loadIdx = -1;
            PendingSlot = -2;
            _pending = null;
            _phase = 0;
            _quietDone = false;
            _groupName = null;
            _pendingKey = null;
            _liveGroup = null;
            _liveIndex = -1;
            // _speedBefore 故意不在这里清：Cancel 在"还原成功"时也会被调用，
            // 清了它，揭幕那一帧就没法把玩家倍速还回去（实测就是这么丢掉 x2 的）。
            SuppressLevelOver = false;
        }
    }
}