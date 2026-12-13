using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using LevelSaveMod.Core;
using LevelSaveMod.Patches;
using LevelSaveMod.UI;
using UnityEngine;

namespace LevelSaveMod
{
    [BepInPlugin(GUID, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string GUID = "mtd.qwq93837.levelsave";
        public const string Name = "Level Save (Universal)";
        /// <summary>对外版本号（大版本.次版本.小版本.补丁），由 csproj 的 SemVer 生成。</summary>
        public const string Version = BuildVersion.Version;
        /// <summary>带内部构建号的全量版本（形如 0.0.1.0+git200），只进日志/诊断包，不给玩家看。</summary>
        public const string VersionFull = BuildVersion.Full;

        internal static ManualLogSource Log;
        internal static Plugin Instance;
    internal static ConfigEntry<bool> AutoDiag;

        internal static ConfigEntry<int> DefaultSlot;   // 配置键名仍是 "SaveSlot"，配置文件不用改
        internal static ConfigEntry<bool> IncludeVFX;
        internal static ConfigEntry<bool> IncludeBullets;
        internal static ConfigEntry<bool> RestoreAttackProgress;
        internal static ConfigEntry<bool> SkipTowerRestore;   // 诊断用：整段跳过塔的还原
        internal static ConfigEntry<bool> QuietLoad;          // 诊断用：用游戏原版 LoadLevel（含 7 秒播报）
        internal static ConfigEntry<bool> SkipManagerRestore;  // 诊断用：跳过 mod 管理器/区域状态还原
        internal static ConfigEntry<bool> SkipUiRestore;       // 诊断用：跳过界面还原（面板/字幕/按钮）
        internal static ConfigEntry<bool> DryLoad;             // 诊断用：读档流程照走，但一处都不还原
        internal static ConfigEntry<bool> QuietCallSelect;     // 诊断用：静默载入里补调 CallStartSelectTowerEvent
        internal static ConfigEntry<bool> QuietFullWait;       // 诊断用：静默载入里保留原版 7 秒等待
        internal static ConfigEntry<bool> SkipCover;           // 诊断用：还原期间不遮黑
        internal static ConfigEntry<bool> FastLoadAnime;       // 读档重载关卡时把 useFastAnime 拨快
        internal static ConfigEntry<bool> SkipReveal;          // 诊断用：不启动揭幕协程
        internal static ConfigEntry<bool> SkipCoreState;       // 诊断用：不还原关卡管理器数值/场景对象/相机
        internal static ConfigEntry<bool> SkipCamera;          // 诊断用：不还原相机
        internal static ConfigEntry<bool> StopAfterPrepare;    // 诊断用：准备阶段做完就收工
        internal static ConfigEntry<bool> EarlyBuildTowers;    // 揭幕前那次对账要不要补建塔
        internal static ConfigEntry<int> RestoreDelayFrames;   // 关卡就绪后再等几帧才开始还原
        internal static ConfigEntry<bool> CrashBreadcrumb;     // 崩溃面包屑（记录最后进出的方法）
        internal static ConfigEntry<bool> VerboseLog;          // 总开关：详细日志与调试文件（发布版默认关）
        internal static ConfigEntry<bool> RestoreCoroutines;
        internal static ConfigEntry<bool> RestoreModStatics;
        /// <summary>结算画面存的档（LevelOver=true）是否允许加载。默认关：那种档没有可继续的局面
        /// （那一刻游戏正在结束关卡、敌人已清场），读回来只会得到一个空关卡，看起来像坏档。</summary>
        internal static ConfigEntry<bool> LoadSettlementSave;
        // 关卡结束（胜/负）看门狗：卡黑幕时至少能留下时间缩放/幕布/场景的现场
        internal static LevelState _lastState = (LevelState)(-1);
        internal static void WatchLevelEnd()
        {
            try
            {
                var lsm = Singleton<LevelStateManager>.Instance;
                if (lsm == null) return;
                var st = lsm.CurrentLevelState;
                if (st == _lastState) return;
                bool wasFight = _lastState == LevelState.Fight;
                _lastState = st;
                if (!wasFight) return;
                ModLog.I("[关卡结束] Fight → " + st
                    + "  timeScale=" + UnityEngine.Time.timeScale.ToString("0.##")
                    + " 幕布=" + (Core.CurtainKeeper.Visible ? "在" : "无")
                    + " 场景=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
            }
            catch { }
        }

        internal static ConfigEntry<bool> RestoreTrail;
        internal static ConfigEntry<bool> AutoSelfTest;
        /// <summary>调试驱动：每帧强行把 timeScale 推回 1。默认关 —— 它会吃掉玩家的暂停。</summary>
        internal static ConfigEntry<bool> EnableDebugDriver;
        /// <summary>关卡内右上角常驻的「存档 F7」按钮。默认关：它是一块 sortingOrder=30000 的全屏 Canvas，
        /// 跟游戏自己的 UI 叠在一起，位置撞上就可能挡点击。存档功能走 F7 一样用。</summary>
        internal static ConfigEntry<bool> ShowEntryButton;
        internal static ConfigEntry<bool> StableKey;         // 稳定身份键总开关
        internal static ConfigEntry<bool> PreferStableKey;   // 稳定键优先于按名匹配
        internal static ConfigEntry<bool> SkeletonRebuild;   // 四级全失效时骨架重建
        internal static ConfigEntry<bool> SnapshotAsTemplate; // 快照当模板（第 3 关）
        internal static ConfigEntry<bool> ReuseLiveObjects;    // 保身份：读档时复用原实例而不是销毁重建
        /// <summary>静态状态采集/回写的排除前缀（逗号分隔，命中 FullName 前缀就整份跳过）。</summary>
        internal static ConfigEntry<string> SkipStaticTypes;

        private Harmony _harmony;

        void Awake()
        {
            Instance = this;
            Log = Logger;

            DefaultSlot = Config.Bind("General", "SaveSlot", 0, "默认存档槽位");
            IncludeVFX = Config.Bind("Capture", "IncludeVFX", true, "是否包含特效");
            IncludeBullets = Config.Bind("Capture", "IncludeBullets", true, "是否包含子弹");
            RestoreAttackProgress = Config.Bind("Restore", "RestoreAttackProgress", true, "读档后恢复攻击进度");
            SkipTowerRestore = Config.Bind("Restore", "SkipTowerRestore", false, "诊断用：跳过塔的还原（只为了定位兼容性问题，正常别开）");
            SkipManagerRestore = Config.Bind("Restore", "SkipManagerRestore", false, "诊断用：跳过 mod 管理器与区域状态的还原");
            SkipUiRestore = Config.Bind("Restore", "SkipUiRestore", false, "诊断用：跳过界面还原（面板/字幕/按钮/界面元素）");
            DryLoad = Config.Bind("Restore", "DryLoad", false, "诊断用：读档流程照走（重载关卡+揭幕），但完全不还原任何数据");
            // 总开关：详细日志与全部调试文件产出（面包屑、调试抓图、自测报告）。发布版默认关，排查时才打开。
            VerboseLog = Config.Bind("Debug", "VerboseLog", false,
                "详细日志与调试文件：排查问题时才打开。关闭时只写版本/已加载、存档写入结果、读档结果和错误，也不建任何调试文件");
            ModLog.Enabled = VerboseLog.Value;

            CrashBreadcrumb = Config.Bind("Debug", "CrashBreadcrumb", false, "崩溃面包屑：把塔/管理器方法进出和还原步骤记到 _崩溃面包屑.txt，用来定位原生崩溃前最后跑的是谁（还要 VerboseLog 也开着才生效）");
            LevelSaveMod.Core.CrashBreadcrumb.Enabled = CrashBreadcrumb.Value && ModLog.Enabled;

            // ---- 高级：原来写死的上限/超时，现在都能在 cfg 里改（默认值 = 原来的常数）----
            var enterTimeout = Config.Bind("Advanced", "EnterTimeoutSeconds", 60f,
                "读档跨关卡流程每一步最多等多久（秒）。慢机器或装了大型 mod 载入很慢时调大");
            var mapKick = Config.Bind("Advanced", "EnterMapWaitSeconds", 30f,
                "从标题画面直接读档时，等地图场景加载出来的最长时间（秒）");
            var uiNodes = Config.Bind("Advanced", "UiMaxNodes", 8000,
                "界面快照最多记多少个节点。调大更完整但读档更慢，调小省时间但可能漏掉界面元素");
            var uiItems = Config.Bind("Advanced", "UiMaxItems", 4000,
                "界面快照每类控件最多记多少条（按钮/文本/面板各自计）");
            var staticFields = Config.Bind("Advanced", "StaticMaxFields", 2000,
                "静态标量还原最多处理多少个字段（mod 程序集里的静态量）");
            var staticItems = Config.Bind("Advanced", "StaticMaxCollectionItems", 4000,
                "静态集合超过这个项数就跳过（防止超大集合拖垮存档）");
            var sceneSnaps = Config.Bind("Advanced", "SceneModMaxSnaps", 300,
                "场景里 mod 组件的快照最多记多少条");
            var crumbCap = Config.Bind("Advanced", "CrashBreadcrumbCapacity", 240,
                "崩溃面包屑保留多少行（只在 CrashBreadcrumb 打开时有意义）");
            var stRuns = Config.Bind("Advanced", "SelfTestRuns", 2, "自动自测跑几轮");
            var stWarm = Config.Bind("Advanced", "SelfTestWarmupSeconds", 22f, "自动自测进关后热身多少秒（等敌人上场）");
            var stBetween = Config.Bind("Advanced", "SelfTestBetweenSeconds", 45f, "自动自测两轮之间隔多少秒");
            var reloadCooldown = Config.Bind("Advanced", "ReloadCooldownSeconds", 0.8f,
                "退关之后隔多少秒才重新载入关卡。某些 mod（例如塔配置编辑器）在关卡刚卸载、场景还在异步切换时就重载会原生崩溃，留一点空档就没事。");
            // 黑幕期间丢掉一次性音效（塔升级/建造音）。读档是重建，游戏会在全黑时补播这些音效。
        var curtainSfx = Config.Bind("Advanced", "CurtainMuteEffects", true,
            "读档遮黑期间丢掉一次性音效（塔升级/建造的声音），幕布撤掉后恢复");
        Core.CurtainKeeper.BlockSfxDuringCurtain = curtainSfx.Value;
        curtainSfx.SettingChanged += (s, e) => Core.CurtainKeeper.BlockSfxDuringCurtain = curtainSfx.Value;
        var fixWitch = Config.Bind("Advanced", "FixWitchTowerSearch", true,
            "修法术塔索敌的空目标崩溃（原版圈内没目标时每帧抛 IndexOutOfRangeException，塔永远不打）。");
        LevelSaveMod.Patches.WitchTowerSearchFix.Enabled = fixWitch.Value;
        fixWitch.SettingChanged += (s, e) => LevelSaveMod.Patches.WitchTowerSearchFix.Enabled = fixWitch.Value;
        var oneShotVfx = Config.Bind("Advanced", "SaveOneShotVfx", true,
            "存一次性特效对象（法术塔那个旋转十字架这类、由 VFXManager.InitVFX 生成的非粒子特效）。已验证：抓 4 还原 4。");
        Core.OneShotVfxIO.Enabled = oneShotVfx.Value;
        oneShotVfx.SettingChanged += (s, e) => Core.OneShotVfxIO.Enabled = oneShotVfx.Value;
        var curtainMute = Config.Bind("Advanced", "CurtainMuteAudio", false,
                "读档期间把主音量（AudioListener.volume）掐到 0。默认关：实测个别音频类 mod 会因为主音量被外部改动而原生崩溃（0xC0000005），关掉就没事。");

            LevelSaveMod.Core.CurtainKeeper.MuteAudio = curtainMute.Value;
            LevelSaveMod.Core.SlotLoader.ReloadCooldown = Mathf.Clamp(reloadCooldown.Value, 0f, 10f);
            LevelSaveMod.Core.ObjectRegistry.ReleaseAfterSave = Config.Bind("Advanced", "ReleaseCaptureMaps", true,
                "存档写完就丢掉「对象 → ID」表。表里挂着整关的塔/敌/弹引用，留着会被拖过场景卸载（诊断用：置 false 可复现旧行为）。").Value;
            LevelSaveMod.Core.SlotLoader.EnterTimeout = enterTimeout.Value;
            LevelSaveMod.Core.SlotLoader.MapKickWait = mapKick.Value;
            LevelSaveMod.Core.UISnapshot.MaxNodes = Mathf.Max(100, uiNodes.Value);
            LevelSaveMod.Core.UISnapshot.MaxItems = Mathf.Max(50, uiItems.Value);
            LevelSaveMod.Core.StaticModStateIO.MaxFields = Mathf.Max(50, staticFields.Value);
            LevelSaveMod.Core.StaticModStateIO.MaxCollectionItems = Mathf.Max(50, staticItems.Value);
            LevelSaveMod.Core.SceneModStateIO.MaxSnaps = Mathf.Max(10, sceneSnaps.Value);
            LevelSaveMod.Core.CrashBreadcrumb.Capacity = Mathf.Max(20, crumbCap.Value);
            LevelSaveMod.Core.SelfTest.MaxRuns = Mathf.Max(1, stRuns.Value);
            LevelSaveMod.Core.SelfTest.WarmupSeconds = Mathf.Max(1f, stWarm.Value);
            LevelSaveMod.Core.SelfTest.BetweenRuns = Mathf.Max(1f, stBetween.Value);
            ModLog.Always("[版本] " + VersionFull + "（对外版本 " + Version + "；+gitN 是内部构建号，玩家看不到）");
            ModLog.I("[高级] 超时 " + enterTimeout.Value + "s/" + mapKick.Value + "s · 界面节点 " + uiNodes.Value
                + " · 静态字段 " + staticFields.Value + " · 场景快照 " + sceneSnaps.Value);
            RestoreModStatics = Config.Bind("Restore", "RestoreModStatics", true, "还原 mod 程序集的静态标量与静态集合（天蓝矿数量就属于这类）。诊断时可关");
        RestoreDelayFrames = Config.Bind("Restore", "RestoreDelayFrames", 0, "关卡就绪后先空等几帧再开始还原（0=立即）。某些 mod 在关卡刚载入的几帧里被造塔会原生崩溃，可以调大");
            LevelSaveMod.Core.DeterministicReplay.Mode = Config.Bind("Advanced", "DeterministicReplay", 0, "定步长：0=关（默认），1=读档后自动接管 Time.deltaTime，2=一直开。接管后 deltaTime 恒为 1/fixedDeltaTime，长期逐位复现；代价是帧率与真实时间解耦（60fps 渲染时约 1.2 倍速），并且会改变刷怪节奏的观感").Value;
            LevelSaveMod.Patches.DeterministicSpawnClock.Enabled = Config.Bind("Advanced", "DeterministicSpawnClock", false, "刷怪定序：把 waveCooldown 换成绝对游戏时刻表（读档后刷怪时刻可复现）。默认关 —— 它会改变第一波的时间点，先在默认关闭状态确认原版刷怪无回归").Value;
            LevelSaveMod.Core.DeterministicReplay.ForceOnModLevels = Config.Bind("Advanced", "DeterministicOnModMaps", false, "在自定义地图（MapMod）上也接管 deltaTime 与刷怪时钟。默认关：模组地图按真实帧长写脚本较多，接管会放大速度差").Value;
            LevelSaveMod.Core.SaveSlot.CaptureThumbEnabled = Config.Bind("Capture", "Thumbnail", true, "存档后拍缩略图（关掉可排查与重型模组共存时的原生崩溃）").Value;
            LoadSettlementSave = Config.Bind("Advanced", "LoadSettlementSave", false, "允许加载结算画面存的档（只恢复结算态、不重建关卡实体；默认关：那种档没有可继续的局面）");
            AutoDiag = Config.Bind("DebugDriver", "AutoDiag", true,
                "读档结束后自动打一份「界面核对 + 点击核对」日志（面板屏幕坐标、铺满屏幕的射线目标）。试玩反馈 UI 点不动时用它。");
            EarlyBuildTowers = Config.Bind("Restore", "EarlyBuildTowers", true, "揭幕前那次塔对账要不要补建缺的塔；某些 mod（塔配置编辑器）在关卡刚载入时被造塔会原生崩溃，可关掉只认领");
            StopAfterPrepare = Config.Bind("Restore", "StopAfterPrepare", false, "诊断用：清场/登记等准备步骤做完就返回，后面的还原一概不做");
            SkipCamera = Config.Bind("Restore", "SkipCamera", false, "诊断用：不还原相机位置与锁定状态");
            SkipCoreState = Config.Bind("Restore", "SkipCoreState", false, "诊断用：不还原关卡管理器数值、场景对象绑定与相机");
            SkipReveal = Config.Bind("Restore", "SkipReveal", false, "诊断用：还原后不启动揭幕协程（不推进那 2 帧、不对账塔）");
            FastLoadAnime = Config.Bind("Restore", "FastLoadAnime", true, "读档重载关卡时临时把游戏的 useFastAnime 拨快（省 7 秒）。某些 mod 需要完整开场动画才不崩，可以关掉");
            SkipCover = Config.Bind("Restore", "SkipCover", false, "诊断用：还原期间不遮黑（不动游戏的 FadeUI/DOFade）");
            QuietFullWait = Config.Bind("Restore", "QuietFullWait", false, "诊断用：静默载入时保留原版那 7 秒等待（不压缩），排查 mod 兼容性");
            QuietCallSelect = Config.Bind("Restore", "QuietCallSelect", false, "诊断用：静默载入时补调原版的 CallStartSelectTowerEvent（选塔/天气入口），排查 mod 兼容性");
            QuietLoad = Config.Bind("Restore", "QuietLoad", true, "静默载入关卡（跳过关卡名/章节/任务播报和 7 秒等待）；关掉就走游戏原版 LoadLevel，用来排查 mod 兼容性");
            RestoreCoroutines = Config.Bind("Restore", "RestoreCoroutines", false,
                "读档后按剩余时间续跑塔/敌身上停在计时的协程（会拦截所有 StartCoroutine，实验性，默认关）");
            LevelSaveMod.Core.CoroutineTimers.Enabled = RestoreCoroutines.Value;
        LevelSaveMod.Core.StaticModStateIO.Enabled = RestoreModStatics.Value;
        ModLog.I("[静态] 还原开关 = " + (RestoreModStatics.Value ? "开" : "关"));
        ModLog.I("[Cor] 协程续跑（含嵌套链二档）=" + (RestoreCoroutines.Value ? "开" : "关"));
            RestoreTrail = Config.Bind("Restore", "RestoreTrail", true, "读档后重建子弹拖尾轨迹");
            AutoSelfTest = Config.Bind("Debug", "AutoSelfTest", false,
                "自动自测：进关后自动存档→读档→还原→逐字段比对，报告写 LevelSaves/selftest_report.txt（不依赖人工按 F5/F9）");
            SelfTest.Enable = AutoSelfTest.Value;
            EnableDebugDriver = Config.Bind("Debug", "EnableDebugDriver", false,
                "调试驱动（默认关）：每帧强制把关卡 timeScale 推回 1、把状态推到战斗态。" +
                "这是跑自动化测试用的，开着会让游戏的暂停完全失效 —— 玩家点暂停，下一帧就被推回去了。");
            DebugDriver.Enable = EnableDebugDriver.Value && ModLog.Enabled;   // 调试驱动会抓图/写文件，跟着总开关走
            SkipStaticTypes = Config.Bind("Advanced", "SkipStaticTypes", "_93837_s_mod",
            "静态状态采集/回写的排除前缀（逗号分隔）。命中的类型整份跳过：不抓、也不写回。\n" +
            "给「持有 Harmony / MethodBase / Delegate / 场景对象」的 mod 用：这类静态本来就不该跟存档走。\n" +
            "默认 _93837_s_mod（塔配置编辑器）。清空表示不排除任何类型。");
        ShowEntryButton = Config.Bind("UI", "ShowEntryButton", false,
                "关卡内右上角常驻「存档 F7」按钮（默认关）。开着会多一块 sortingOrder=30000 的 Canvas，" +
                "和游戏 UI 叠在一起；关掉不影响存档，按 F7 照样打开存档窗口。");
            SlotWindow.EntryEnabled = ShowEntryButton.Value;

            // 泛用性（工具箱级适配）：身份键与模板重建
            StableKey = Config.Bind("Restore", "StableKey", true,
                "用稳定身份键（章节+关卡+asset+类型全名+语义ID）回找模板/引用，不再只靠资源名");
            PreferStableKey = Config.Bind("Restore", "PreferStableKey", false,
                "稳定键优先于原来的按名匹配（默认关 = 按名先试、稳定键兜底，零回归）");
            SkeletonRebuild = Config.Bind("Restore", "SkeletonRebuild", true,
                "四级全失效时按类型清单骨架重建（运行期造出来的塔/敌不至于整只丢失）");
            TemplateRegistry.Enable = StableKey.Value;
            TemplateRegistry.PreferStableKey = PreferStableKey.Value;
            SnapshotAsTemplate = Config.Bind("Restore", "SnapshotAsTemplate", true,
                "快照当模板：按存档里的层级+组件类型把对象造回来，不依赖任何资产（运行期造的塔/敌靠这条）");
            TemplateRegistry.SkeletonFallback = SkeletonRebuild.Value;
            HierarchyBuilder.Enable = SnapshotAsTemplate.Value;

            // ⚠「复用原实例」机制已实测成立（21/21 复用、0 新建、22 座全激活），但出现过一次无法复现的异常
            //    （读档后 18 座墙停在未激活状态），根因未查清 ⇒ **默认关闭**，暂作实验开关。
            ReuseLiveObjects = Config.Bind("Restore", "ReuseLiveObjects", false,
                "保身份（实验）：读档时不销毁对象、复用原实例，对象图之外的 mod 状态靠这条继续有效；关掉则退回清场重建");

            // 旧格式存档（LevelSaves/slot_N.json）一次性迁到新目录结构；失败不影响启动
            try { SaveSlot.MigrateAllLegacy(); }
            catch (System.Exception e) { ModLog.W("[存档位] 迁移旧档异常: " + e.Message); }

            LevelSaveMod.Core.LevelExitHook.Bind();
            _harmony = new Harmony(GUID);
            // 单个补丁注册失败只记日志：以前一次 PatchAll 抛异常会把后面的注册（Hotkey、驱动、窗口）
            // 一起掐掉 —— 玩家看到的就是"插件没起来，F7 没反应"。
            void PatchSafe(System.Type t)
            {
                try { _harmony.PatchAll(t); }
                catch (System.Exception e)
                {
                    ModLog.E("[补丁] " + (t != null ? t.Name : "?") + " 注册失败: " + e.GetType().Name + " " + e.Message);
                }
            }
            PatchSafe(typeof(LevelSaveMod.Patches.Suppress_InfoPanelAdd));
            PatchSafe(typeof(LevelSaveMod.Patches.Suppress_InfoPanelAdd3));
            PatchSafe(typeof(LevelSaveMod.Patches.Suppress_InfoPanelCreate));
            PatchSafe(typeof(LevelSaveMod.Patches.LevelReadyProbe));
            PatchSafe(typeof(LevelSaveMod.Patches.ReleaseHold_OnTimeScaleClick));
            PatchSafe(typeof(LevelSaveMod.Patches.ReleaseHold_OnStartBattle));
            PatchSafe(typeof(LevelSaveMod.Patches.Hold_TimeScaleFunnel));
            PatchSafe(typeof(LevelSaveMod.Patches.Hold_LevelStateFunnel));
            PatchSafe(typeof(LevelSaveMod.Patches.WitchTowerSearchFix));
            PatchSafe(typeof(LevelSaveMod.Patches.Guard_TowerOnAttackState));
            PatchSafe(typeof(LevelSaveMod.Patches.DeterministicSpawnClock));
            PatchSafe(typeof(LevelSaveMod.Core.LevelExitHook.Release_OnUnloadLevel));
            PatchSafe(typeof(LevelSaveMod.Patches.Guard_TowerOnCoolDownState));
            PatchSafe(typeof(LevelSaveMod.Patches.VfxInitMarkPatch));
            PatchSafe(typeof(LevelSaveMod.Patches.PoolGetObjectPatch));
            PatchSafe(typeof(LevelSaveMod.Patches.Trace_TimeScale));
            PatchSafe(typeof(LevelSaveMod.Patches.Trace_LevelState));
            PatchSafe(typeof(LevelSaveMod.Core.Crumb_TowerUpdate));
            PatchSafe(typeof(LevelSaveMod.Core.Crumb_TowerSearch));
            PatchSafe(typeof(LevelSaveMod.Core.Crumb_TowerOnDestroy));
            PatchSafe(typeof(LevelSaveMod.Core.Crumb_BuildTower));
            PatchSafe(typeof(LevelSaveMod.Core.Crumb_DelTower));
            if (LevelSaveMod.Core.CrashBreadcrumb.Enabled)
            {
                try { LevelSaveMod.Core.ExternalCrumbs.Install(_harmony); }
                catch (System.Exception e) { ModLog.W("[面包屑] 外部探针失败 " + e.Message); }
            }
            PatchSafe(typeof(CoroutineTrackerPatch));
            PatchSafe(typeof(LevelSaveMod.Core.CoroutineProbe));
            PatchSafe(typeof(LevelSaveMod.Core.CoroutineTimerPatch));
            PatchSafe(typeof(ComboCountPatch));
            PatchSafe(typeof(ExcPatch_TowerUpdateState));
            PatchSafe(typeof(ExcPatch_TowerUpdate));
            PatchSafe(typeof(ExcPatch_EnemyUpdate));
            PatchSafe(typeof(ExcPatch_WallUpdate));
            PatchSafe(typeof(ExcPatch_LogException));
            PatchSafe(typeof(ExcPatch_SellButtonUpdateValue));
            PatchSafe(typeof(ExcPatch_TowerInfoPanelEndSelect));
            PatchSafe(typeof(Guard_TowerInfoPanelEndSelect));
            PatchSafe(typeof(Guard_SellButtonUpdateValue));
            PatchSafe(typeof(Guard_DegradeButtonUpdateValue));
            PatchSafe(typeof(Guard_LevelOverWhileLoading));
            PatchSafe(typeof(Suppress_CameraIntro));
            PatchSafe(typeof(Suppress_TitleText));
            PatchSafe(typeof(Suppress_DescribeText));
        PatchSafe(typeof(Probe_TimeScaleClick));
        PatchSafe(typeof(Probe_AddNewBuff));
        PatchSafe(typeof(Probe_OnBuffEnter));
        try { PatchSafe(typeof(LevelSaveMod.Patches.CurtainSfxPatch)); ModLog.I("[幕布] 音效掐断补丁已挂上（黑幕期间丢 PlaySoundEffect）"); }
        catch (System.Exception e) { ModLog.W("[幕布] 音效掐断补丁挂载失败: " + e.Message); }
        LevelSaveMod.Patches.RegionPatches.Install(_harmony);

            var go = new GameObject("LevelSaveHotkey");
            Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            go.AddComponent<Hotkey>();

            ModLog.Always($"{Name} v{Version} 已加载。F5=存档 F9=读档 F7=存档列表窗口");

            // 趁加载/菜单这段时间把存档窗口和列表建好，玩家按 F7 时是现成的
            try { SlotWindow.Prewarm(); } catch (System.Exception e) { ModLog.W("[存档窗口] 预建异常: " + e.Message); }
        }

        void Update()
        {
            SnapshotRestore.Nudge();      // 读档后短暂唤醒休眠刚体（见 SnapshotRestore.Nudge 注释）
            VFSRestore.Tick();            // 读档后 1 秒核对一次粒子（见 VFSRestore.Dump）
            OneShotVfxIO.Tick();          // 还原出来的一次性特效到点收走（保险丝，见 OneShotVfxIO.KeepSeconds）
            LiveDiag.Tick();              // 读档后定时体检（见 LiveDiag.Dump）
            SlotLoader.Tick();            // 跨关卡读档流程（退关 → 载入目标关 → 还原）
            LevelSaveMod.Core.DeterministicReplay.Tick();
            LevelSaveMod.Patches.DeterministicSpawnClock.Tick();
            SaveSlot.TickThumb();         // 存档缩略图：等渲染帧过去再拍（见 SlotWindow/缩略图说明）
            SaveSlot.PumpMain();          // 后台写档收尾（meta.json / 缩略图 / 日志）：没任务时零开销
            if (SlotWindow.EntryEnabled) SlotWindow.EnsureEntry();   // 入口按钮默认关（见 ShowEntryButton）     // 右上角「存档 F7」入口（自建 Canvas，一次即可）
            SelfTest.Tick();
            if (LevelSaveMod.Core.CrashBreadcrumb.Enabled) LevelSaveMod.Core.CrashBreadcrumb.Flush();
            LevelSaveMod.Core.CurtainKeeper.Tick();
            try { Core.SnapshotRestore.TickTimeBar(); } catch { }
            try { Core.SnapshotRestore.TickBuildCooldowns(); } catch { }
            try { Core.SnapshotRestore.TickClockDesync(); } catch { }
            try { Core.地图目录.Tick(); } catch { }
            WatchLevelEnd();   // 选关地图场景里把「这台机器有哪些关卡」记进目录（老存档判缺 mod 用）
            try { Core.CurtainKeeper.RepairMasterVolumeIfSilent(); } catch { }
            try { Core.SnapshotRestore.TickClockHold(); } catch { }
            if (ModLog.Enabled) { try { Core.DebugDriver.PumpAutoDiag(); } catch { } }   // 读档后把时间条三段按当天数据重排（见 ForceTimeBar）
            if (DebugDriver.Enable)       // 调试驱动会吃掉暂停，默认关（见 EnableDebugDriver 说明）
            {
                DebugDriver.推进时间();
                try { Core.SnapshotRestore.FuseSuppression(); } catch { }
                try { Core.MusicTailGuard.Tick(); } catch { }
                try { Core.SnapshotRestore.TickBgmKeeper(); } catch { }   // 读档后 8 秒守住 BGM
            DebugDriver.Tick();
                var shot = DebugDriver.PendingShot;
                if (shot != null)
                {
                    DebugDriver.PendingShot = null;
                    try { UnityEngine.ScreenCapture.CaptureScreenshot(shot); } catch (System.Exception e) { ModLog.W("[截图] 失败: " + e.Message); }
                }
            }
        }

        void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}