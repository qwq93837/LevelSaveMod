# LevelSaveMod — 关卡即时存档（Minimalist Tower Defense）

> 仓库：<https://github.com/qwq93837/LevelSaveMod> ｜ 下载现成版本：[Releases](https://github.com/qwq93837/LevelSaveMod/releases/latest)

按一下键，把**当前关卡的全部战斗状态**拍下来；再按一下，把那一刻原样恢复。
它不是"重开关卡"，而是**关卡中途存档**（类似模拟器即时存档）。

- 版本：`0.0.1.0` 四段式（大.次.小.补丁），唯一来源是 `LevelSaveMod.csproj` 的 `<SemVer>`；`git rev-list --count HEAD` 只写进 `ProductVersion`（形如 `0.0.1.0+git203`）供追溯，玩家看不到。规则见 `文档/版本号规则.md`，改版由内部工具 `版本号.py bump patch` 完成
- 插件 GUID：`mtd.qwq93837.levelsave`（配置文件同名，**发布后不可再改**）
- 目标游戏：Minimalist Tower Defense（Unity 2021.3 / Mono / BepInEx 5）
- 依赖：BepInEx 5.x + Harmony（游戏自带）
- **验证范围**：只在原版游戏环境（干净安装、版本与日志中列出的一致）里做过完整验证。与其它插件同时运行的情况没有验证，也不做兼容性承诺。

---

## 一、安装

不想自己编译：到 [Releases](https://github.com/qwq93837/LevelSaveMod/releases/latest) 下载 `LevelSaveMod_<版本>.zip`，解压后把 `LevelSaveMod.dll` 放进 `BepInEx\plugins\`（包里的 `INSTALL.txt` 是同一份说明）。

手动安装：

1. 把 `LevelSaveMod.dll` 放进 `<游戏目录>\BepInEx\plugins\`
2. 重启游戏。启动日志应出现：
   `[Info:Level Save (Universal)] Level Save (Universal) v0.0.1.0 已加载。F5=存档 F9=读档 F7=存档列表窗口`
   下一行：`[版本] 0.0.1.0+git203（对外版本 0.0.1.0；+gitN 是内部构建号，玩家看不到）`

## 二、按键与操作

| 键 / 位置 | 作用 |
| :-- | :-- |
| **F5** | **快速存档**：固定写 `SLOT 999`，列表里标题「快速存档（F5）」。窗口开着时这一行会自己冒出来并被选中 |
| **F9** | 从当前槽位读取（走完整"重载关卡 → 还原"流程） |
| **F7** | 打开 / 关闭存档列表窗口（主菜单和关卡内都能开） |
| **Esc** | 关窗（在批量模式里先退出批量；删除确认框里等于取消） |
| **Ins** | 在输入框里切换「插入 / 覆盖」两种输入模式（覆盖时光标变粗、变琥珀色） |
| 窗口标题栏 / 详情面板 **复制存档** | 把**选中的那个存档**整份复制到新的空槽位（快照+缩略图+信息），存完自动选中新行 |
| 详情面板「写入存档 · 存档到此位」 | 覆盖写入当前选中的那个槽位 |

**窗口按四组排布：找 → 管 → 写 → 读**

- **找**（第一排）：搜索框按标题过滤；右侧「排序」切换时间/关卡/难度，「正序 ↓」反转；滚到中段时右上角出现「回到顶部」。
- **管**（第二排）：左「批量」进入多选（拖动或 `↑↓`+`Enter` 切换、`Esc` 退出、搜索后可「过滤后全选」）；右「删除」。
- **写**（右侧详情面板底部）：复制存档 / 存档到此位。
- **读**（底部一条）：名称框改显示名 · 「读取方式」暂停启动 / 预备启动 · 「进入存档」。

滚轮滚动列表、左键单击选中、`↑`/`↓` 移动（按住可连续）、`Enter` 进入存档。

## 三、存档放在哪

```
%USERPROFILE%\AppData\LocalLow\HappyFairyGames\Minimalist Tower Defense\LevelSaves\slots\slot_NN\
    snapshot.json.gz   存档本体（gzip 压缩的 JSON）
    meta.json          列表用的元数据（名字/关卡/难度/时间/缩略图信息）
    thumb.png          列表右侧缩略图
```

- 显示名可以随便改（窗口底部的「名称」框），**标识符永远是 `slot_NN`**，改名字不影响读档。
- 默认显示名格式：`关卡编号(W1-3A) 关卡译名 难度译名 年/月/日 时:分:秒`.
- 槽位数是动态的：已有的槽位占着各自编号，全新槽位取当前最小的空闲编号（`slot_00`、`slot_01`……）。
- 卸载插件不会删这些文件；想清干净就删掉整个 `LevelSaves` 目录。

## 四、存了什么

| 内容 | 精度 | 说明 |
| :-- | :-- | :-- |
| 金币 / 水晶 / 科技等级 / 击杀数 | ✅ 精确 | 关卡资源与计数 |
| 天数 / 当天秒数 / 时段 | ✅ 精确 | 关卡时间 |
| 波次强度 / 成长率 / 晚间波数 | ✅ 精确 | 刷怪进度 |
| Buff / 天气列表 | ✅ 精确 | 事件状态 |
| 塔 / 敌人 / 子弹（含子类私有字段） | ✅ 精确 | 反射逐字段拍快照 |
| 塔的附加状态（等级、升级历史、冷却与生产进度） | ✅ 精确 | 通过游戏侧的数据接口读取与回写 |
| 对象引用（塔→目标、子弹→塔、敌人→路径） | ✅ 精确 | 两阶段恢复 + 整数 ID 重绑 |
| 界面（面板可见性 / 字幕 / 按钮状态） | ✅ 精确 | 默认上限见配置 `Advanced` |
| 攻击连击进度 | ⚠️ 近似 | 用连击计数覆盖 + 剩余等待时间推算 |
| 粒子 / 连线 / 屏幕闪白 | ⚠️ 视觉近似 | 粒子按时间点重新推进，不是逐粒子复刻 |

## 五、怎么实现的（三个关键点）

1. **通用反射序列化**：不针对任何具体塔/敌人写序列化器，遍历对象全部实例字段（含私有、含继承链）。
2. **两阶段恢复 + ID 重绑**：先建对象并登记 ID，第二遍才写字段，引用才能指回正确对象。
3. **场景预存对象按坐标重绑**：场景里预置的坐标点对象不被销毁，读档时绑回去。

只有两个 Harmony 补丁：`MonoBehaviour.StartCoroutine`（只对塔的攻击协程加壳）、`Tower.get_ComboCount`（读档时临时改写连击计数）。

## 六、配置（`BepInEx\config\mtd.qwq93837.levelsave.cfg`）

**你大概会想调的**

| 组 / 键 | 默认 | 作用 |
| :-- | :-- | :-- |
| `General/SaveSlot` | 0 | F9 一开始读的槽位（在列表里选中某行后就跟着那一行走）；F5 固定写快速存档槽 |
| `Capture/IncludeBullets` | true | 存不存子弹（关掉存档更小，读回来场上没子弹） |
| `Capture/IncludeVFX` | true | 存不存特效 |
| `UI/ShowEntryButton` | false | 屏幕角落显示「存档 F7」入口按钮 |
| `Restore/RestoreAttackProgress` | true | 读档后恢复攻击进度 |
| `Debug/CrashBreadcrumb` | **true** | 崩溃面包屑：把关键步骤写进 `_崩溃面包屑.txt`，崩了靠它定位 |

**高级（`Advanced`，默认值 = 原本写死的常数）**

| 键 | 默认 | 作用 |
| :-- | :-- | :-- |
| `EnterTimeoutSeconds` | 60 | 读档跨关卡流程每一步的上限（慢机器调大） |
| `EnterMapWaitSeconds` | 30 | 从标题画面读档时等地图加载的上限 |
| `ReloadCooldownSeconds` | 0.8 | 退关之后隔多久再重载关卡 |

| CurtainMuteEffects | true | 读档遮黑期间丢掉一次性音效（塔升级/建造声），幕布撤掉后恢复 |
| `UiMaxNodes` / `UiMaxItems` | 8000 / 4000 | 界面快照的上限（调大更完整、更慢；撞上限时该存档只还原外观、不还原界面显隐） |
| `CrashBreadcrumbCapacity` | 240 | 面包屑保留行数 |
| `SelfTestRuns` / `SelfTestWarmupSeconds` / `SelfTestBetweenSeconds` | 2 / 22 / 45 | 自动自测 |

撞到上限时日志会写明（例如 `[界面快照] 节点数到达上限 3000（配置 Advanced/UiMaxNodes 可调大）`）。

**诊断开关**（正常别动）：`DryLoad`（只走流程不还原）、`SkipTowerRestore` / `SkipUiRestore` /
`SkipManagerRestore` / `SkipCoreState` / `SkipCamera` / `SkipReveal`（分段跳过）、
`RestoreDelayFrames`（载入后先空若干帧再还原）、`FastLoadAnime`、`QuietLoad`、`EnableDebugDriver`。

## 七、已知限制（诚实清单）

1. **读档会重载关卡**：即使读的是"当前这一关"也走"退关 → 重新载入 → 还原"，因为就地复用会把上一局的残留混进来。
   所以读档会看到一次关卡重新入场（我们把它压缩到最短，并遮黑）。
2. **从标题画面直接读档会先闪一下地图**：标题画面里关卡资源还没加载，插件只能替玩家走一次游戏自己的「开始游戏」进地图，
   再载入目标关卡。这一步躲不掉。
3. **粒子特效只是"近似"**：恢复的是"看起来像"的同一时刻。
4. **协程进度是推算的**：剩余连击数按"已过时间 ÷ 单次间隔"整除得到，误差在一次连击内。
5. **不保存关卡脚本自身的进度**：若某关在特定秒数触发过事件，读档后该事件可能已经"过去了"。
6. **存档偏大**：通用反射会把组件里所有字段都写进去，中后期关卡可能几 MB。可关 `IncludeVFX` / `IncludeBullets`。
7. **同一存档反复读**：每次都清场重建，连续读可能残留少量特效节点（无可玩性影响）。
8. **游戏更新会打破它**：游戏改字段名/改结构后反射会失效（日志里能看到对应异常），需要跟着更新。
9. **没有和其它插件做过兼容验证**：本版本的验证全部在干净的原版环境里完成。若同时启用了别的插件，
   读档这类"重载关卡 + 释放资源"的流程可能被干扰；出问题时请先在只启用本插件的环境里复现一次。

## 八、风险声明（发布版必读）

这个 mod 会在运行时读取关卡里的对象与托管状态，并按记录回写，属于侵入式操作。可能发生：

- 与未知插件/未知游戏版本一起使用时**原生闪退**（不是托管异常，是 Unity 进程直接死）；
- 某些情况下关卡刚载入的几帧里就重建塔会出问题 —— 用 `RestoreDelayFrames` 绕。

崩溃了请提供：**`BepInEx\LogOutput.log` + `_崩溃面包屑.txt`**。`CrashBreadcrumb` 默认开着，
面包屑里会写崩之前最后跑的是哪一步。

## 九、排错

| 现象 | 处理 |
| :-- | :-- |
| F5 没反应 | 看日志有没有 `[Capture]`；没有就是 DLL 没放对或插件没加载 |
| 读档后敌人不动 | 对象引用没绑上，看日志里的"无法匹配场景对象" |
| 读档后塔消失 | 塔的预制体没找到，看日志 |
| 读档卡在中途 | 看 `[读档]` 最后一条停在哪一步；`EnterTimeoutSeconds` 可能太小 |
| 标题画面读档没反应 | 确认日志有 `[读档] 主界面还没有关卡组资源 ⇒ 先走游戏自己的「开始游戏」进地图` |
| UI 卡 / 掉帧 | 存档数量很多时列表会变长；把窗口关掉再看是否恢复 |

## 十、源码结构

```
LevelSaveMod/
├── LevelSaveMod.csproj          版本号由 git 提交数自动生成
├── Plugin.cs                    配置项 / 初始化
├── Core/                        快照、还原、存档位、读档流程、诊断
│   ├── Snapshot*.cs             数据结构与拍摄/还原
│   ├── SlotLoader.cs            跨关卡读档流程（退关 → 载入 → 还原 → 揭幕）
│   ├── SaveSlot.cs / SaveNaming.cs  存档位与显示名
│   └── CrashBreadcrumb.cs       崩溃面包屑
├── UI/SlotWindow.cs             存档列表窗口（全部 UI 都是运行时用代码搭的）
└── Patches/                     Harmony 补丁
```

编译（仓库里不写死游戏目录，构建时给）：

```powershell
dotnet build -c Release -p:GameDir="<游戏目录>"
Copy-Item .\bin\Release\netstandard2.1\LevelSaveMod.dll "<游戏目录>\BepInEx\plugins\" -Force
```

不想每次带参数，就设一次环境变量 `MTD_GAME_DIR=<游戏目录>`，之后直接 `dotnet build -c Release`。没指定时构建会报错停下，不会产出路径错误的 DLL。

## 十一、许可证

MIT，见 `LICENSE`。
