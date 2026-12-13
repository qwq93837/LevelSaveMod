using System;
using System.Collections.Generic;

namespace LevelSaveMod.Core
{
    [Serializable]
    public class AudioSnap
    {
        public int Type;          // 0=BGM 1=BGS 2=ME（对应 AudioType）
        public string Clip;       // 曲子名（Unity 资源名）
        public float Time;        // 播到第几秒
        public float Volume = 1f;
        public bool Loop = true;
        public bool Playing;
    }

    public class Snapshot
    {
        /// <summary>5 = 含卡槽（currentTowerList 的顺序与种类）；
        /// 4 = 含刷怪权重（出生点 spawnValue/spawnRadio、hpExtraMulRate、levelStart）；
        /// 3 = 含波次刷新状态（waveCooldown 等）；2 = 含游戏状态 / 时间缩放 / 界面状态；1 = 旧格式。</summary>
        public int Version = 12;
        /// <summary>存档那一刻剧情信息面板是开着的吗（第三方剧情弹窗插件会自己重放，读档后按这个状态收回去）。</summary>
        public bool InfoPanelOpen;
        /// <summary>存档那一刻关卡已经结算完成（Win/Lose 动画窗口）。这种快照读回来状态一定不一致
        /// （敌人已清场、清场标记与无敌标记都在、时间条特殊进度满格），所以现在这种时刻直接不允许存档；
        /// 这个字段只用来给老存档报警。</summary>
        public bool LevelOver;
        public string SavedAt;
        public string ModVersion;
        public string LevelName;
        /// <summary>关卡组资源名（LevelDataGroup_SO.name）。跨关卡读档靠它定位关卡，不能只靠显示名。</summary>
        public string LevelGroup;
        /// <summary>关卡组内索引（LevelDataGroup_SO.levelDatas 里 currentLevelData 的下标）；-1 = 取不到。</summary>
        public int LevelIndex = -1;
        /// <summary>关卡数据资源名（LevelData_SO.name），索引对不上时的兜底。</summary>
        public string LevelDataKey;
        /// <summary>这一关是哪张 .mapmod 提供的（存档那一刻问 MapMod 得到的文件名）；原版关卡为空。
        /// 只在"记了来源、那张文件却不在了"时才判缺 mod —— 不靠关卡组解析猜。</summary>
        public string MapMod;

        /// <summary>UnityEngine.Random 的状态（四个 int，逗号分隔）。不存这个的话，读档之后
        /// 接下来的随机数和"不中断玩下去"就对不上 —— 制图圈会拿这一点说事。</summary>
        public string RandomState;
        /// <summary>存档那一刻插件目录里的 mod 文件名（.dll/.mapmod）。之后一比就知道哪些 mod 不见了 —— 对任意地图 mod 都能点名。</summary>
        public System.Collections.Generic.List<string> Plugins;
        /// <summary>章节显示名（levelChapterNameText），存档列表里分组用。</summary>
        public string ChapterName;
        public int ChallengeIdx;
        public int Difficulty;

        /// <summary>
        /// 卡槽（v5）：预部署面板底部那排防御塔卡的**顺序与种类**。
        /// 它不在关卡数据里，而是 GameDataManager.currentTowerList（跟着玩家档案走），
        /// 所以玩家在别的关卡里换过塔之后，读这份存档就会看到"别人的"卡槽 —— 必须自己存。
        /// </summary>
        public List<string> CardSlots = new();
        /// <summary>固定选卡（GameMode.LockTower）时玩家带到场上的塔名，按顺序。
        /// 关卡自己会按"天数/关卡数据"给一份可建塔清单，读档后重进会用上另一份，
        /// 所以必须按存档里这一份还原（试玩反馈：读档后卡片列表空了/变了）。</summary>
        public List<string> LockTowerNames = new();

        /// <summary>建造栏每张塔卡的冷却（BuildButton.cdTime / cdTimeTotal）。
        /// 不存的话读档后所有卡都是"刚建好"的状态、冷却全清零 —— 玩家一眼就能看出不是原样。</summary>
        public class BuildCdState
        {
            public string Tower;
            public float Cd;
            public float Total;
        }
        public List<BuildCdState> BuildCooldowns = new();
        /// <summary>循环音乐的播放状态（BGM/BGS/ME）：曲子名、播到第几秒、音量、是否循环、是否在播。
        /// 不存的话读档后音乐要么从头开始、要么直接没了。</summary>
        public List<AudioSnap> Audio = new();

        /// <summary>
        /// 选中状态（v5）：存档时点开的那座塔的详情页（TowerInfoPanelController.currentTower）。
        /// 点开哪座塔，读档后就该还是哪座；不存的话读档回来详情页是空的，得重新点一遍。
        /// 记位置不记引用 —— 塔实例是读档时重建的，只能靠位置认回来。
        /// </summary>
        public bool HasSelectedTower;
        public string SelectedTowerName;
        public float SelectedTowerX, SelectedTowerY;

        /// <summary>
        /// 区域激活（LevelBuff_Move*Bound）挪出来的可玩区域。这几个数是"区域内缩了多少"
        /// （*Minus），读档时直接摆回去，不靠重放事件 —— 重放会让地图当场挪一次。
        /// </summary>
        [Serializable]
        public class AreaState
        {
            public float LeftBound, UpBound, RightBound, DownBound;
            public float LeftMinus, UpMinus, RightMinus, DownMinus;
            public float CamLeftBound, CamRightBound, CamUpBound, CamDownBound;
            public float CamX, CamY, CamZ, OrthoSize;
        }

        public AreaState Area;

        /// <summary>补丁式 mod 的静态字典（键是场景对象、值是自定义类），例如 Re: End of Hakuran
        /// 的 Stage7_8Controller → ControllerData（第 5 天五个事件 flag）。不存的话读档后这些 flag
        /// 全部复位，已经触发过的事件会再来一遍。</summary>
        public List<ModObjectDictIO.DictSnap> ModObjectDicts = new List<ModObjectDictIO.DictSnap>();

        /// <summary>每座塔的锁定目标（Tower.lockTarget）。不存的话读档后塔是新建实例、lockTarget 为空，
        /// 下一帧 OnCoolDownState 判 TargetExsit(null) 失败 ⇒ 全体回到 SearchTarget，
        /// 玩家看到的就是"读档的时候防御塔会重新索敌"（CRISPER 反馈）。</summary>
        [Serializable]
        public class TowerLockRef
        {
            public float TowerX, TowerY;
            public float EnemyX, EnemyY;
            public string EnemyType;
        }

        public List<TowerLockRef> TowerLocks = new List<TowerLockRef>();

        /// <summary>一次性特效对象（法术塔那个旋转十字架这类，不是粒子也不是 LineVFX）。
        /// 以前完全不收，读档后它就不见了。</summary>
        public List<OneShotVfxIO.Item> OneShotVfx = new List<OneShotVfxIO.Item>();

        /// <summary>管理器上那几个值类型开关（无敌/事件已清/选卡面板已开始）。</summary>
        public List<GameFlagIO.FlagSnap> GameFlags = new List<GameFlagIO.FlagSnap>();

        /// <summary>挂在 Managers 根下的 mod 组件（管理器旁表），不随塔/敌人/子弹走。</summary>
        public System.Collections.Generic.List<ManagerStateIO.ManagerCompSnap> ModManagers;

        /// <summary>既不挂在塔上、也不在 Managers/ 下的 mod 组件（天蓝矿 AzureMineRuntime 的 _amount 就在这）。</summary>
        public System.Collections.Generic.List<SceneModStateIO.SceneModSnap> SceneMods = new();

        /// <summary>mod 程序集里的静态标量（天蓝矿 AzureMineRuntime._amount 就在这）。</summary>
        public System.Collections.Generic.List<StaticModStateIO.StaticFieldSnap> StaticFields = new();

        public int Money, Rock, TechLevel, KillCount;

        public int Day, TimeState;
        public float Second;
        public float SpawnPerWave, SpawnMul;
        public int EveningWaveCount;

        // 波次刷新状态（v3）。少这几个，读档后就「敌人等很久才刷新」：
        // waveCooldown 是距下一波的倒计时，不恢复就从 0 重新攒满一个间隔。
        public float WaveCooldown;
        public bool FirstWave;
        public float SpawnStrength;
        public float LevelStrength;
        public float LevelStrengthPerWave;
        public int SpawnDay;
        public int SpawnTimeState;

        // 刷怪权重（v4）。levelData 里的敌人表是静态配置，但出生点的权重 / 半径、
        // 以及 hpExtraMulRate（难度血量倍率）都是运行期可变的；不存就等于读档后
        // 按 prefab 默认值重新刷，和存档那一刻的刷怪节奏对不上。
        public float HpExtraMulRate = 1f;
        public bool SpawnLevelStart;
        public List<SpawnpointSnap> Spawnpoints = new();

        /// <summary>
        /// 刷怪/时间两个管理器上的**全部数值字段**（float / int / bool / 枚举）的通用快照。
        /// 上面那些具名字段是为了可读性；这一层是兜底：只要游戏里叫得出名字的数值状态
        /// （waveCooldown、spawnStrengthPerWave、spawnStrengthMulRate、levelStrengthPerWave、
        /// eveningWaveCount、hpExtraMulRate、levelStart、currentSecond、reached 标记……）
        /// 都在里面，将来 mod 给管理器加字段也不会漏。
        /// </summary>
        public List<FieldValue> SpawnFields = new();
        public List<FieldValue> TimeFields = new();

        /// <summary>存档那一刻的 Time.timeScale（0 = 暂停中）；读档要按它还原，不是按读档当下的值。</summary>
        public float TimeScale = 1f;
        /// <summary>存档那一刻倍速按钮停在哪一档（TimeScaleController.GetCurrentIndex）。
        /// 玩家看到的"暂停"是按钮档，真正决定画面冻结的是 Time.timeScale；两者可能不同步
        /// （别人只改 timescale 不改按钮），这时按按钮档判断才是玩家眼里的状态。默认 -1 = 老存档没有这项。</summary>
        public int TimeScaleIndex = -1;
        /// <summary>LevelStateManager.CurrentLevelState：准备 / 战斗 / 结算。</summary>
        public int LevelState;

        // 相机（v3）。跨关卡流程会重新载入关卡，相机回到默认位置并播一遍入场缩放，
        // 所以读档后必须把镜头摆回存档那一刻的位置。
        public bool HasCamera;
        public float CamX, CamY, CamZ;
        public float CamSize;
        /// <summary>相机状态（0=Free 1=Locked），只用来判断"存档时关卡开场是不是还没放行镜头"。</summary>
        public int CamState = -1;

        /// <summary>存档时"正停在计时等待上"的协程（塔/敌身上的），读档按剩余时间续跑。</summary>
        public List<CoroutineState> Coroutines = new List<CoroutineState>();

        /// <summary>关卡内界面状态（字幕/横幅/数字/面板可见性）。</summary>
        public List<UISnap> UI = new();
        public List<UISnapshot.UiNode> UINodes = new();
        public List<UISnapshot.BroadcastState> Broadcasts = new();
        /// <summary>界面元素采集撞到 MaxItems 被截断了：这种存档只还原外观，不还原显隐。</summary>
        public bool UITruncated;
        /// <summary>存档那一刻预部署面板（"开始游戏/防御塔"那条栏）是不是推进来了。</summary>
        public bool PrepareBarIn;

        public GameObjectSnap SunTower;
        public List<TowerInstance> Towers = new();
        public List<EnemyInstance> Enemies = new();
        public List<BulletInstance> Bullets = new();
        public List<BuffSnap> Buffs = new();

        public List<VFXInstance> Particles = new();
        public List<LineVFXInstance> Lines = new();
        public ScreenVFXState Screen = new();

        /// <summary>场景里"预先存在"的对象（路径点 / 出生点），用于读档时把 ID 绑回原对象。</summary>
        public List<SceneObjRef> SceneObjects = new();

        /// <summary>别的 mod 挂在塔上的"自定义数据"（塔配置编辑器的 塔自定义数据类：升级历史等）。
        /// 它不在 Tower 的成员链上，而是在 mod 自己以 Tower 为键的静态缓存里，所以只能单独存，
        /// 并且按「预制体名 + 位置」在重建的塔上找回来。</summary>
        public List<ModTowerDataSnap> ModTowerData = new();
    }

    [Serializable]
    public class SpawnpointSnap
    {
        /// <summary>出生点世界坐标，用来和场景里的出生点对上（关卡重载后是新的实例）。</summary>
        public float X, Y;
        /// <summary>加权随机选点的权重。</summary>
        public float SpawnValue;
        /// <summary>落点随机半径。</summary>
        public float SpawnRadio;
    }

    /// <summary>一座塔的 mod 自定义数据快照（只存值字段，不存引用资产的字段）。</summary>
    [Serializable]
    public class ModTowerDataSnap
    {
        public string PrefabName;
        public float X, Y, Z;
        public ValueSnap Data;
    }

    [Serializable]
    public class SceneObjRef
    {
        public int Id;
        public string TypeName;     // "TargetPosition" / "EnemySpawnpoint"
        public float X, Y, Z;
    }

    [Serializable]
    public class TowerInstance
    {
        public int Id;
        public string PrefabName;
        /// <summary>模板描述（稳定身份键 + 组件类型清单）。旧档没有这个字段（null）⇒ 回退按名找。</summary>
        public TemplateSpec Template;
        public GameObjectSnap Object;

        public bool AttackInProgress;
        public float CoroutineStartAge;
        public float ComboTime;
        public int ComboCountAtStart;

        /// <summary>
        /// 冷却进度（v5）：塔的当前状态 / 状态计时 / 攻击冷却。
        /// 这三个是 Tower 的私有字段，组件字段表里也会存一份，但那份在 Init 之后被游戏覆写，
        /// 所以单独存一份并在最后强制写回 —— 否则读档后塔会从"冷却中"跳回"找目标"，等于白冷却。
        /// </summary>
        public bool HasTiming;
        public int ActiveState = -1;
        public float StateTime;
        public float AttackCooldown;
    }

    /// <summary>一个协程迭代器对象的状态：宿主 + 迭代器类型 + 停在第几个 yield + 还要等多久 + 字段值。</summary>
    [Serializable]
    public class CoroutineState
    {
        public int HostId;
        /// <summary>最内层的迭代器类型（旧字段；新档用 Stack）。</summary>
        public string TypeName;
        public int State;
        public float WaitRemaining;
        /// <summary>最内层的字段（旧字段；新档用 Stack）。</summary>
        public List<CorField> Fields = new List<CorField>();

        /// <summary>
        /// 嵌套链（二档，v5）：[0] 最外层 … [n-1] 正在跑的那层。
        /// 单层协程就是 1 个元素；旧档这里是空表，回退用 TypeName/State/Fields。
        /// </summary>
        public List<CoroutineFrame> Stack = new List<CoroutineFrame>();
    }

    /// <summary>嵌套链里的一层：迭代器类型 + 停在第几个 yield + 捕获到的字段。</summary>
    [Serializable]
    public class CoroutineFrame
    {
        public string TypeName;
        public int State;
        public List<CorField> Fields = new List<CorField>();
    }

    /// <summary>
    /// 协程状态机（或它捕获的局部量）里的一个值，按类型分型存：
    /// prim（基本类型/枚举/字符串）、null、obj（对象注册表里的 Unity 对象）、
    /// vec2 / vec3、list、dict、node（自定义 class / struct，字段递归进 Children）。
    /// </summary>
    [Serializable]
    public class CorField
    {
        public string Name;
        public string Kind;
        public string Text;
        public string TypeName;
        public int ObjId;
        /// <summary>list / dict / node 的子值（dict 是 k,v 成对扁平排列）。</summary>
        public List<CorField> Children = new List<CorField>();
    }

    [Serializable]
    public class EnemyInstance
    {
        public int Id;
        /// <summary>enemyData.enemyType（游戏里用来区分敌人的键，例如 "Square"）。</summary>
        public string PrefabName;
        /// <summary>enemyData 资源名（例如 "NormalSquare"），PrefabName 对不上时用它兜底。</summary>
        public string DataName;
        /// <summary>敌人组件的 C# 类型名（例如 LargeHexagon）。同一种 enemyType 下有多个变体时，只有它能区分。</summary>
        public string TypeName;
        /// <summary>对象名（去掉 (Clone)）：mod 的围墙这一类只有它能区分（NormalCircalWall / BossCircalWall2 的 C# 类型都叫 EnemyWall）。</summary>
        public string GoName;
        /// <summary>存档那一刻这只敌人身上到底有没有 enemyData（mod 的"墙"类 EnemyWall 就是没有）。</summary>
        public bool HadData = true;
        /// <summary>模板描述，同上。</summary>
        public TemplateSpec Template;
        public GameObjectSnap Object;
    }

    [Serializable]
    public class BulletInstance
    {
        public int Id;
        public string PrefabName;
        /// <summary>模板描述，同上。</summary>
        public TemplateSpec Template;
        public float VelX, VelY;
        public GameObjectSnap Object;

        // 子弹的"身份"（v4）。只还原位置和速度的话，读档后这发子弹打人不掉血：
        // 伤害/穿透/反弹/飞行计时/带的状态全是 Init 的入参，之前一律填 0 / null。
        public int AttackPower;
        public int PenetrationTimes;
        public int BounceTimes;
        public float FlyingTime;
        public float StateTime;
        public float ExistTime = -1f;
        /// <summary>发射它的塔：记坐标，读档按坐标认领（塔先重建，坐标唯一）。</summary>
        public bool HasOwner;
        public float OwnerX, OwnerY;
        /// <summary>发射它的塔的类型名。读档后按坐标找不到时按类型再找一次 ——
        /// 极引导轨塔(MegaCastTower)那类子弹的 Init 会解引用 tower，owner 为空就直接 NRE、子弹被跳过。</summary>
        public string OwnerType;
        /// <summary>子弹携带的敌人状态资源名（EnemyStateData_SO.name），读档按名找回。</summary>
        public string EnemyStateName;
    }

    [Serializable]
    public class BuffSnap
    {
        public int Type;
        public float Param;
        /// <summary>该 buff 的层数栈，从上到下。</summary>
        public List<float> Stack = new();
    }
}
