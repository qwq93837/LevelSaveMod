using System;
using System.Collections.Generic;
using System.IO;
using LevelSaveMod.Core;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace LevelSaveMod.UI
{
    /// <summary>
    /// 存档窗口（灰黑白 / 圆角 / 单栏列表 + 右侧详情）。
    ///
    /// 交互：
    ///   · 鼠标左键单击行 = 选中，滚轮滚动列表；
    ///   · ↑/↓ 移动选中，Esc 关闭；
    ///   · 搜索框按标题过滤；
    ///   · 排序按钮循环 时间 → 章节-关卡 → 关卡名，旁边按钮切正序/倒序；
    ///   · 名字可直接改（只改显示名，存档位编号不动）；
    ///   · 底部两个勾选框：暂停启动 / 预备启动，统一由「进入存档」进入。
    /// </summary>
    public class SlotWindow : MonoBehaviour
    {
        // ---------------- 主题（只用灰黑白） ----------------
        static readonly Color ColOverlay = new Color(0f, 0f, 0f, 0.80f);
        static readonly Color ColWindow = new Color(0.075f, 0.082f, 0.090f, 0.99f);
        static readonly Color ColPanel = new Color(0.110f, 0.118f, 0.126f, 1f);
        static readonly Color ColPanelAlt = new Color(0.086f, 0.093f, 0.100f, 1f);
        static readonly Color ColRow = new Color(0.140f, 0.150f, 0.160f, 1f);
        static readonly Color ColRowSel = new Color(0.238f, 0.252f, 0.270f, 1f);   // 选中：整卡背景提亮一档，不反白
        static readonly Color ColRowCursor = new Color(0.165f, 0.178f, 0.192f, 1f); // 批量模式里的光标行
        static readonly Color ColText = new Color(0.92f, 0.930f, 0.940f, 1f);
        static readonly Color ColTextSel = new Color(0.07f, 0.075f, 0.08f, 1f);
        static readonly Color ColDim = new Color(0.56f, 0.590f, 0.620f, 1f);
        static readonly Color ColDimSel = new Color(0.24f, 0.26f, 0.28f, 1f);
        static readonly Color ColStroke = new Color(1f, 1f, 1f, 0.09f);
        static readonly Color ColPrimary = new Color(0.90f, 0.91f, 0.92f, 1f);
        static readonly Color ColPrimaryText = new Color(0.07f, 0.075f, 0.08f, 1f);

        public enum ReadResult { None = 0, NeedConfirm = 1, Started = 2, Failed = 3 }
        enum SortMode { Slot = 0, Time = 1, Level = 2, Name = 3 }

        static SlotWindow _inst;
        GameObject _root;
        RectTransform _listContent;
        ScrollRect _scroll;
        Image _preview;
        TextMeshProUGUI _detail, _hint, _sortLabel, _orderLabel, _searchHint;
        TMP_InputField _search, _nameField;
        static TMP_FontAsset _font;
        static Sprite _round;

        readonly List<GameObject> _rows = new List<GameObject>();
        readonly List<SlotMeta> _metas = new List<SlotMeta>();
        readonly List<int> _slotOfRow = new List<int>();
        // _sel 是"可见行号"（位置），不是某个存档：换排序时选中的是同一个位置，那一行换成了别的存档
        int _sel = -1;
        // ---- 右侧详情的平滑切换（淡出→换内容→淡入）----
        int _detailTo = -2, _detailShown = -2, _detailPhase;
        float _detailT;
        bool _chkPause, _chkPrepare;
        SortMode _sort = SortMode.Slot;
        bool _asc = true;   // 默认正序：旧档在上、新档接在列表末尾，F5 的存档位编号自上而下递增
        string _searchText = "";
        bool _nameDirty;

        // ---- 批量选择 / 删除 ----
        bool _batch;
        readonly HashSet<int> _selSlots = new HashSet<int>();
        int _dragAnchor = -1;
        bool _dragging;
        Image _chipBatch, _chkAll, _chkAllMark;
        Image _chkFilterAll;
        TextMeshProUGUI _filterMark;
        float _nextMoveAt;
        int _heldDir;
        int _hoverRow = -1;
        // ---- 排序切换动画：顺序全部预建，切换时逐行自上而下替换，替换那一行闪一下选中视觉 ----
        List<int> _pendingOrder;
        float _scrollWant;
        bool _scrollAnim;
        float _switchT0, _switchStagger;
        int _switchDone;
        float _searchDue;
        float[] _switchDelay;
        bool[] _switchBound;
        readonly Dictionary<int, List<int>> _orderCache = new Dictionary<int, List<int>>();
        readonly List<RowView> _views = new List<RowView>();
        TextMeshProUGUI _batchText, _thumbText, _allMark, _filterAllLabel, _allLabel;
        CanvasGroup _cgAllBox, _cgAllLabel, _cgFilterBox, _cgFilterLabel;
        GameObject _confirm;
        TextMeshProUGUI _confirmText;
        HoverGrow _confirmCancelFx, _confirmOkFx;
        Button _btnDelete, _btnSave, _btnEnter, _btnNew;
        // ---- 缺地图 mod 的档：灰掉、不可选、不可进（cris 要求）----
        TextMeshProUGUI _missingTip;                       // 单行红字（做成按钮：悬停出描边＋放大，点开详情弹窗）
        GameObject _missChip, _missHover, _missBox;
        RectTransform _missHoverPanel, _missBoxPanel, _winRect;
        TextMeshProUGUI _missHoverText, _missBoxBody, _missBoxTitle;
        HoverGrow _missChipFx, _missBackFx;
        List<string> _missLines = new List<string>();
        SlotMeta _missMeta;
        string _missWhy;
        bool _missHoverOn;
        readonly Dictionary<string, bool> _groupOkCache = new Dictionary<string, bool>();
        static readonly HashSet<int> _unavailableSlots = new HashSet<int>();
        internal static bool SelectedMissing;
        static readonly Color ColRed = new Color(0.95f, 0.36f, 0.32f, 1f);
        static readonly Color ColRowMissing = new Color(0.070f, 0.073f, 0.078f, 1f);   // 缺 mod：明显压暗一档（以前 0.135 跟正常行几乎一样，看不出来）
        static readonly Color ColBtnOff = new Color(0.24f, 0.25f, 0.26f, 1f);
        Image _newBg;
        RectTransform _readOpts;
        TextMeshProUGUI _btnNewLabel;
        int _selSlotWant = -1;          // 刷完列表要定位到的存档位（新建槽位后用）
        Action _confirmYes;

        static readonly Color ColChipOn = new Color(0.295f, 0.315f, 0.335f, 1f);   // 批量按钮激活时的"亮起"底色
        static readonly Color OffBoxCol = new Color(0.18f, 0.19f, 0.20f, 1f);     // 未勾选时的框底色
        readonly BtnGroup _grpBottom = new BtnGroup();
        readonly BtnGroup _grpTop = new BtnGroup();
        readonly BtnGroup _grpWrite = new BtnGroup();      // 详情面板里的「写入存档」两个按钮
        const float ReadOptsW = 234f;                      // 「读取方式」容器宽度（组名在左 + 两行勾选纵向排）
        CanvasGroup _cgTopBtn;
        RectTransform _topBtnRt;

        internal BtnGroup GroupOfIndex(int group)
        {
            if (group == 3) return _grpWrite;
            if (group == 2) return _grpTop;
            if (group == 1) return _grpBottom;
            return null;
        }

        /// <summary>全选 / 过滤后全选 只在批量模式显示，用 CanvasGroup 做透明度淡入淡出。</summary>
        void TickFades()
        {
            if (_cgAllBox == null && _chkAll != null)
            {
                _cgAllBox = GroupOf(_chkAll.gameObject);
                _cgAllLabel = _allLabel != null ? GroupOf(_allLabel.gameObject) : null;
                _cgFilterBox = _chkFilterAll != null ? GroupOf(_chkFilterAll.gameObject) : null;
                _cgFilterLabel = _filterAllLabel != null ? GroupOf(_filterAllLabel.gameObject) : null;
            }
            if (_cgTopBtn != null) FadeGroup(_cgTopBtn, _listContent != null && _listContent.anchoredPosition.y > 6f);
            bool showFilter = _batch && !string.IsNullOrEmpty(_searchText);
            FadeGroup(_cgAllBox, _batch);
            FadeGroup(_cgAllLabel, _batch);
            FadeGroup(_cgFilterBox, showFilter);
            FadeGroup(_cgFilterLabel, showFilter);
        }

        /// <summary>把"按条件才出现"的几块直接按到隐藏状态（预建/刚开窗时不要先亮一下再淡出）。</summary>
        void ForceHideFades()
        {
            if (_cgAllBox == null && _chkAll != null)
            {
                _cgAllBox = GroupOf(_chkAll.gameObject);
                _cgAllLabel = _allLabel != null ? GroupOf(_allLabel.gameObject) : null;
                _cgFilterBox = _chkFilterAll != null ? GroupOf(_chkFilterAll.gameObject) : null;
                _cgFilterLabel = _filterAllLabel != null ? GroupOf(_filterAllLabel.gameObject) : null;
            }
            HideNow(_cgAllBox); HideNow(_cgAllLabel);
            HideNow(_cgFilterBox); HideNow(_cgFilterLabel);
        }

        static void HideNow(CanvasGroup cg)
        {
            if (cg == null) return;
            cg.alpha = 0f;
            cg.blocksRaycasts = false;
            cg.interactable = false;
            cg.gameObject.SetActive(false);
        }

        static CanvasGroup GroupOf(GameObject go)
        {
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            return cg;
        }

        static void FadeGroup(CanvasGroup cg, bool show)
        {
            if (cg == null) return;
            float target = show ? 1f : 0f;
            if (!cg.gameObject.activeSelf && target > 0f) cg.gameObject.SetActive(true);
            float a = Mathf.Lerp(cg.alpha, target, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
            if (Mathf.Abs(a - target) < 0.01f) a = target;
            cg.alpha = a;
            cg.blocksRaycasts = a > 0.5f;
            cg.interactable = a > 0.5f;
            if (a <= 0.01f && cg.gameObject.activeSelf) cg.gameObject.SetActive(false);
        }

        /// <summary>每排只有"当前被悬停的那一个"说了算，避免每个按钮各自上报 -1 互相覆盖。</summary>
        void UpdateFooterHover()
        {
            _grpBottom.UpdateHover();
            _grpTop.UpdateHover();
            _grpWrite.UpdateHover();

            // 「读取方式」贴着「进入存档」左边：每帧按它当前 x 算（悬停让位/缩放都不会错开）
            if (_readOpts != null && _btnEnter != null)
            {
                var ert = _btnEnter.transform as RectTransform;
                if (ert != null)
                {
                    float left = ert.anchoredPosition.x - ReadOptsW - 18f;
                    var rp = _readOpts.anchoredPosition;
                    if (Mathf.Abs(rp.x - left) > 0.5f)
                    {
                        rp.x = Mathf.Lerp(rp.x, left, 1f - Mathf.Exp(-20f * Time.unscaledDeltaTime));
                        _readOpts.anchoredPosition = rp;
                    }
                }
            }
        }


        const float RowH = 62f, RowGap = 8f, RowPad = 18f;   // RowPad 要大于下面放大造成的横向外扩
        const float HoverScale = 1.03f;                       // 存档卡悬停放大倍数
        const float TopPad = 4f;                              // 顶部留白，第一行放大也不会被裁

        // 窗口的 GameObject 一直是激活的（预建时就把 168 行的网格生成好，开窗那一帧才不卡），
        // 所以"开没开"看的是 _shown，不是 activeSelf。
        public static bool IsOpen => _inst != null && _inst._shown;

        public static void Toggle()
        {
            if (_inst == null)
            {
                var go = new GameObject("LevelSaveSlotWindow");
                DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideInHierarchy;
                _inst = go.AddComponent<SlotWindow>();
            }
            // 淡出途中再按一次：当成"重新打开"，不然会一直按不出窗口
            if (IsOpen && !_inst._closing) _inst.Close(); else _inst.Open();
        }

        /// <summary>
        /// 进游戏时就把窗口和存档列表建好（玩家还在加载/看菜单的时候），这样第一次按 F7 是"直接出现"，
        /// 不用等建界面那 30 毫秒和扫盘那 90 毫秒。
        /// </summary>
        public static void Prewarm()
        {
            if (_inst == null)
            {
                var go = new GameObject("LevelSaveSlotWindow");
                DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideInHierarchy;
                _inst = go.AddComponent<SlotWindow>();
            }
            if (_inst._prewarming || _inst._root != null) return;
            _inst._prewarming = true;
            _inst.StartCoroutine(_inst.PrewarmCo());
        }

        bool _prewarming;

        System.Collections.IEnumerator PrewarmCo()
        {
            // 等 TMP 字体就绪（游戏刚起来那几帧可能一个字体都还没有，这时候建 Label 会白字）
            float t0 = Time.realtimeSinceStartup;
            while (Font() == null && Time.realtimeSinceStartup - t0 < 20f) yield return null;
            yield return null;
            try
            {
                _sw.Restart(); EnsureBuilt(); TBuild = _sw.ElapsedMilliseconds;
                if (_cgRoot == null) _cgRoot = GroupOf(_root);
                _cgRoot.alpha = 0f;
                ForceHideFades();            // 全选/过滤后全选在预建里就是隐藏态，别等第一次开窗才淡出
                // 保持激活但全透明：让 Unity 在这一刻（玩家还在加载）把网格全生成好，
                // 之后 F7 只是把透明度和射线打开，不会再有建网格的卡顿
                _root.SetActive(true);
                _warm = true;
                _shown = false;
                // 用 1/255 而不是 0：全 0 时 Unity 可能整组跳过渲染，网格就白预热了；
                // 这个透明度肉眼看是黑的，但画布会真的走一遍合并
                _cgRoot.alpha = 0.004f;
                _fadeT = 0.004f;
                _fadeTarget = 0f;
                _cgRoot.blocksRaycasts = false;
                _cgRoot.interactable = false;
                KickScan();                  // 顺手在后台把存档扫一遍
                ModLog.I("[存档窗口] 预建完成 " + TBuild + "ms（进游戏时就建好，按 F7 不再卡）");
            }
            catch (Exception e) { ModLog.W("[存档窗口] 预建失败: " + e.Message); }
            _prewarming = false;
        }

        public static void OpenIfClosed() { if (_inst == null) Toggle(); else if (!IsOpen) _inst.Open(); }
        public static void CloseIfOpen() { if (IsOpen) _inst.Close(); }
        internal static GameObject OverlayRoot => _inst != null ? _inst._root : null;

        static GameObject _entry;
        internal static bool EntryEnabled;

        public static void EnsureEntry()
        {
            if (_entry != null) return;
            try
            {
                _entry = new GameObject("LevelSaveEntry", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
                DontDestroyOnLoad(_entry);
                var canvas = _entry.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000;
                var scaler = _entry.GetComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);
                scaler.matchWidthOrHeight = 0.5f;

                var img = Box("Open", _entry.transform, ColPanel, true);
                Anchor(img.rectTransform, new Vector2(1f, 1f), new Vector2(140, 48), new Vector2(-20, -20), new Vector2(1f, 1f));
                Image eRing, eFill; AddRing(img, out eRing, out eFill);
                var entryFx = img.gameObject.AddComponent<HoverGrow>();
                entryFx.Bind(eRing, eFill, ColPanel, Lighten(ColPanel, 0.07f));
                var btn = img.gameObject.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.onClick.AddListener(Toggle);
                var t = Label("Label", img.transform, "存档 F7", 20, TextAlignmentOptions.Center, ColText);
                Stretch(t.rectTransform);
            }
            catch (Exception e)
            {
                ModLog.W("[存档位] 入口按钮创建失败: " + e.Message);
                _entry = null;
            }
        }
        internal static GameObject EntryRoot => _entry;

        /// <summary>存档写完后调：窗口开着就把这一行加进来（F5 存的档不用关窗重开才看得见）。</summary>
        internal static void NotifySaved(int slot)
        {
            if (_inst == null) return;
            _inst._pendingSavedSlot = slot;
        }

        int _pendingSavedSlot = -1;

        internal static void NotifyThumbReady(int slot)
        {
            if (_inst == null || !IsOpen) return;
            int idx = _inst._slotOfRow.IndexOf(slot);
            if (idx < 0 || idx >= _inst._metas.Count) return;
            _inst._metas[idx].HasThumb = true;
            if (idx == _inst.SelectedMeta) _inst.ClearThumbCache();
            if (idx == _inst.SelectedMeta && _inst._detailPhase == 0) _inst.LoadThumb(idx);
        }

        public static string LastTiming = "";
        public static long TBuild, TScan, TRows, TShow, TRefresh;

        CanvasGroup _cgRoot;
        bool _shown;
        bool _warm;          // 预热期：窗口对象保持激活（只为首次开窗不卡）
        float _maxFrameMs;
        float _fadeTarget = 1f;
        float _fadeT, _fadeDur = 0.5f;
        bool _closing;

        // 扫描结果可在后台线程算，算完在主线程套用（省掉开窗那一帧的 100ms 磁盘+JSON）
        static List<(int slot, SlotMeta meta)> _scanCache;
        static volatile bool _scanBusy;
        List<(int slot, SlotMeta meta)> _scanPending;

        // 行是分帧建的：一帧建十几行，避免开窗那一帧建 168 行卡住
        List<int> _buildQueue;
        int _buildCursor;
        int _buildChunk = 18;
        static readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();

        public void Open()
        {
            // 开窗前抓一次"这台机器现在有哪些章节/关卡"（判缺 mod 要用本次运行里真出现过的章节）。
            // 只在这里和 Plugin.Update 的 8 秒节拍里抓：预建阶段抓会崩（资源没稳定）。
            try { 地图目录.Capture(); } catch { }
            EnsureEventSystem();
            _sw.Restart(); EnsureBuilt(); TBuild = _sw.ElapsedMilliseconds;
            // 首次之后就不再常驻：再开就正常激活/停用（网格会重建一次，可接受）
            if (!_warm) _root.SetActive(true);
            if (_cgRoot == null) _cgRoot = GroupOf(_root);
            _shown = true;
            _maxFrameMs = 0f;
            _cgRoot.blocksRaycasts = true;
            _cgRoot.interactable = true;
            _closing = false;
            _fadeTarget = 1f;
            _fadeDur = 0.5f;      // 淡入 0.5 秒
            _fadeT = _warm ? 0.004f : 0f;
            _cgRoot.alpha = _fadeT;
            try { ForceHideFades(); } catch { }
            _sw.Restart(); Refresh();
            // 开窗这一刻就把选中与详情定下来，别让右侧空白到下一次刷新
            if (_views.Count > 0 && _sel < 0) { _sel = 0; Highlight(); if (!_batch) RequestDetail(SelectedMeta); }

            // 先把上次扫到的存档直接摆出来，再让后台慢慢扫（扫完才更新列表）
            if (_scanCache == null) Hint("正在读取存档…", false);
            KickScan();
        }

        /// <summary>关窗：先淡出再隐藏（Esc / F7 都走这里）。</summary>
        public void Close()
        {
            if (_root == null) return;
            if (!_shown) return;
            _closing = true;
            _fadeTarget = 0f;
            _fadeDur = 0.35f;     // 淡出稍快一点
            _fadeT = Mathf.Max(_fadeT, _cgRoot != null ? _cgRoot.alpha : 0f);
            if (_cgRoot != null) _fadeT = Mathf.Max(_fadeT, 0.0001f);
        }

        static bool _raycastGuardLogged;

        void TickWindowFade()
        {
            if (_cgRoot == null) return;
            // 没开也没在关：钉死在预热透明度上（之前这里会朝 _fadeTarget=1 一路淡上去，
            // 于是游戏一启动窗口就自己显形了）
            if (!_shown && !_closing)
            {
                _cgRoot.alpha = _warm ? 0.004f : 0f;
                _fadeT = _cgRoot.alpha;
                _fadeTarget = 0f;
                // ★ 没开着的时候绝不许吃点击。实测读档后出现过 SlotRoot「alpha=0 但挡射线=True」，
                //   这块看不见的窗口 sortingOrder 32000 盖在所有 UI 上，于是整个界面都点不动。
                //   谁把 blocksRaycasts 拨回 true 都会被这里按回去。
                if (_cgRoot.blocksRaycasts || _cgRoot.interactable)
                {
                    _cgRoot.blocksRaycasts = false;
                    _cgRoot.interactable = false;
                    if (!_raycastGuardLogged)
                    {
                        _raycastGuardLogged = true;
                        ModLog.W("[存档窗口] 关着的窗口仍在挡点击（blocksRaycasts=True）⇒ 已按住，否则整个界面都点不动");
                    }
                }
                return;
            }
            if (Mathf.Abs(_fadeT - _fadeTarget) > 0.0005f)
            {
                // 按时长走（不是指数逼近），0.5 秒进 / 0.35 秒出，曲线是缓出
                _fadeT = Mathf.MoveTowards(_fadeT, _fadeTarget, Time.unscaledDeltaTime / Mathf.Max(0.05f, _fadeDur));
                float k = _fadeT * _fadeT * (3f - 2f * _fadeT);   // smoothstep：两头软、中间快
                _cgRoot.alpha = k;
            }
            if (_closing && _fadeT <= 0.0005f)
            {
                _cgRoot.alpha = 0f;
                _closing = false;
                _fadeT = 0f;
                _shown = false;
                _warm = false;
                _cgRoot.blocksRaycasts = false;   // 藏起来时别吃点击
                _cgRoot.interactable = false;
                // 网格预热只服务"首次开窗"：第一次关掉之后就不再常驻，省下那份画布开销
                _root.SetActive(false);
            }
        }

        static void EnsureEventSystem()
        {
            if (EventSystem.current != null) return;
            var es = new GameObject("LevelSaveEventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
            DontDestroyOnLoad(es);
        }

        static TMP_FontAsset Font()
        {
            if (_font != null) return _font;
            foreach (var t in Resources.FindObjectsOfTypeAll<TextMeshProUGUI>())
                if (t != null && t.font != null) { _font = t.font; break; }
            return _font;
        }

        // ---------------- 圆角素材 ----------------
        static Sprite Round()
        {
            if (_round != null) return _round;
            const int size = 64, r = 18;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(r - x, x - (size - 1 - r), 0);
                    float dy = Mathf.Max(r - y, y - (size - 1 - r), 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(r - d + 0.5f);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _round = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(r + 2, r + 2, r + 2, r + 2));
            return _round;
        }

        static Sprite _ringSprite;
        /// <summary>
        /// 描边素材：64px、半径 18、边宽 2px 的"空心圆角矩形"，九宫切图。
        /// 这样任意尺寸的按钮/卡片画出来的白边都是等宽的 2px —— 原来是"白底 + 内缩盖板"，
        /// 盖板内缩后圆角处的边会显得忽厚忽薄。
        /// </summary>
        static Sprite RingSprite()
        {
            if (_ringSprite != null) return _ringSprite;
            const int size = 64, r = 18;
            const float t = 2f;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(r - x, x - (size - 1 - r), 0);
                    float dy = Mathf.Max(r - y, y - (size - 1 - r), 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy) - r;      // 到圆角矩形边界的距离，内部为负
                    float a = Mathf.Clamp01(t + d + 0.5f) * Mathf.Clamp01(-d + 0.5f);   // 只在边界向内 t 的带子里
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _ringSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(r + 2, r + 2, r + 2, r + 2));
            return _ringSprite;
        }

        static Sprite _ringSmall;
        /// <summary>小尺寸描边：40px、半径 7、边宽 2px。24px 的勾选框用大半径素材会被切成圆的。</summary>
        static Sprite RingSpriteSmall()
        {
            if (_ringSmall != null) return _ringSmall;
            const int size = 40, r = 7;
            const float t = 2f;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(r - x, x - (size - 1 - r), 0);
                    float dy = Mathf.Max(r - y, y - (size - 1 - r), 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy) - r;
                    float a = Mathf.Clamp01(t + d + 0.5f) * Mathf.Clamp01(-d + 0.5f);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _ringSmall = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(r + 2, r + 2, r + 2, r + 2));
            return _ringSmall;
        }

        static Sprite _roundSmall;
        /// <summary>小圆角（勾选框、小按钮用）：62px 图 + 半径 6，24px 的框切图时不会变成圆点。</summary>
        static Sprite RoundSmall()
        {
            if (_roundSmall != null) return _roundSmall;
            const int size = 40, r = 7;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Max(r - x, x - (size - 1 - r), 0);
                    float dy = Mathf.Max(r - y, y - (size - 1 - r), 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(r - d + 0.5f);
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _roundSmall = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(r + 1, r + 1, r + 1, r + 1));
            return _roundSmall;
        }

        // ---------------- 基础件 ----------------
        static Image Box(string name, Transform parent, Color c, bool rounded)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = c;
            if (rounded) { img.sprite = Round(); img.type = Image.Type.Sliced; }
            return img;
        }

        static TextMeshProUGUI Label(string name, Transform parent, string text, float size, TextAlignmentOptions align, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshProUGUI>();
            var f = Font();
            if (f != null) t.font = f;
            t.text = text;
            t.fontSize = size;
            t.alignment = align;
            t.color = c;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Ellipsis;
            t.raycastTarget = false;
            return t;
        }

        static void Stretch(RectTransform rt, float pad = 0f)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(pad, pad);
            rt.offsetMax = new Vector2(-pad, -pad);
        }

        static void Anchor(RectTransform rt, Vector2 anchor, Vector2 size, Vector2 pos = default, Vector2? pivot = null)
        {
            rt.anchorMin = anchor;
            rt.anchorMax = anchor;
            rt.pivot = pivot ?? anchor;
            rt.sizeDelta = size;
            rt.anchoredPosition = pos;
        }

        /// <summary>窗口内定位：以左上角为原点，x 向右、y 向下（像素，1920x1080 基准）。</summary>
        static RectTransform Place(Transform parent, string name, float x, float y, float w, float h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = new Vector2(x, -y);
            return rt;
        }

        TMP_InputField InputFieldEx(string name, Transform parent, float x, float y, float w, float h, string placeholder, string value, int fontSize)
        {
            var bg = Box(name, parent, ColPanel, true);
            var rt = bg.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = new Vector2(x, -y);

            var area = new GameObject("Area", typeof(RectTransform));
            area.transform.SetParent(bg.transform, false);
            var areaRt = area.GetComponent<RectTransform>();
            areaRt.anchorMin = Vector2.zero; areaRt.anchorMax = Vector2.one;
            areaRt.offsetMin = new Vector2(14, 6); areaRt.offsetMax = new Vector2(-14, -6);
            area.AddComponent<RectMask2D>();

            var txt = Label("Text", area.transform, value, fontSize, TextAlignmentOptions.Left, ColText);
            Stretch(txt.rectTransform);
            txt.enableWordWrapping = false;
            // 关键：不能是 Ellipsis/Truncate，否则 TMP 把文字截成 "…"，就永远不会跟着光标滚动
            txt.overflowMode = TextOverflowModes.Overflow;
            txt.alignment = TextAlignmentOptions.Left;
            txt.margin = new Vector4(0, 0, 0, 0);

            var ph = Label("Placeholder", area.transform, placeholder, fontSize, TextAlignmentOptions.Left, ColDim);
            Stretch(ph.rectTransform);
            ph.enableWordWrapping = false;
            ph.overflowMode = TextOverflowModes.Ellipsis;

            var field = bg.gameObject.AddComponent<TMP_InputField>();
            field.textViewport = areaRt;
            field.textComponent = txt;
            field.placeholder = ph;
            field.targetGraphic = bg;
            field.lineType = TMP_InputField.LineType.SingleLine;
            field.fontAsset = Font();
            field.pointSize = fontSize;
            field.customCaretColor = true;
            field.caretColor = ColText;
            field.caretWidth = 2;
            // 选中文字的高亮：之前 35% 灰几乎看不见，这里提亮到能一眼看出选了什么
            field.selectionColor = new Color(0.85f, 0.88f, 0.92f, 0.38f);
            field.restoreOriginalTextOnEscape = false;
            field.text = value;
            var self = this;
            field.onValidateInput = (text, idx, ch) => self.ValidateInput(field, text, idx, ch);
            _inputs.Add(field);

            // 聚焦时描边亮起（"预选"：还没输入也能看出当前在编辑哪个框）
            Image ring, ringFill;
            AddRing(bg, out ring, out ringFill);
            var focus = bg.gameObject.AddComponent<FieldFocus>();
            focus.Ring = ring;
            focus.Field = field;
            focus.Placeholder = ph;
            return field;
        }

        readonly List<TMP_InputField> _inputs = new List<TMP_InputField>();

        // ---- 插入 / 覆盖 两种输入模式（Ins 切换，像老式编辑器） ----
        bool _overwrite;
        TMP_InputField _owField;
        int _owIndex = -1;
        char _owChar;

        internal bool Overwrite => _overwrite;

        void SetOverwrite(bool on)
        {
            _overwrite = on;
            var caret = on ? new Color(1f, 0.78f, 0.35f, 1f) : ColText;
            int cw = on ? 9 : 2;
            for (int i = 0; i < _inputs.Count; i++)
            {
                var f = _inputs[i];
                if (f == null) continue;
                f.caretWidth = cw;
                f.caretColor = caret;
            }
            Hint(on ? "输入模式：覆盖（Ins 切回插入）" : "输入模式：插入", false);
        }

        /// <summary>TMP 在真的插入之前会问这里：覆盖模式下把"插入这个字"改成"替换光标下的字"。</summary>
        char ValidateInput(TMP_InputField f, string text, int charIndex, char added)
        {
            if (char.IsControl(added)) return added;          // 退格/回车/删除照常走
            if (!_overwrite) return added;
            if (text == null) return added;
            int cp = Mathf.Clamp(charIndex, 0, text.Length);
            if (cp >= text.Length) return added;              // 已经在末尾，还是追加
            _owField = f; _owIndex = cp; _owChar = added;
            return '\0';                                    // 拒绝默认插入，下一帧自己替换
        }

        /// <summary>把待替换的那一笔落到文本上（放在 LateUpdate 里做，避免在 TMP 的输入回调里改文本）。</summary>
        void ApplyOverwrite()
        {
            var f = _owField;
            if (f == null) return;
            _owField = null;
            int idx = _owIndex; _owIndex = -1;
            string t = f.text ?? "";
            if (idx < 0 || idx >= t.Length) return;
            f.text = t.Substring(0, idx) + _owChar + t.Substring(idx + 1);
            f.caretPosition = idx + 1;
        }

        /// <summary>
        /// 单行输入框当"内置视窗"用：文字比框宽时，整段文字跟着光标横向平移，
        /// 光标永远留在可视区内（和现代文本输入框一样）。
        /// </summary>
        /// <summary>
        /// 光标在文字里的横向位置：拿一个不可见的量尺文本去量"光标前面那一段"的宽度，
        /// 比翻 TMP 的字符几何稳（换行/连字/中英混排都不会算歪）。
        /// </summary>
        TextMeshProUGUI _caretProbe;
        float InputCaretX(TMP_InputField f)
        {
            var txt = f.textComponent;
            int cp = Mathf.Clamp(f.caretPosition, 0, f.text != null ? f.text.Length : 0);
            if (cp <= 0) return 0f;
            if (_caretProbe == null && _root != null)
            {
                _caretProbe = Label("CaretProbe", _root.transform, "", 20, TextAlignmentOptions.Left, new Color(1f, 1f, 1f, 0f));
                _caretProbe.raycastTarget = false;
                _caretProbe.enableWordWrapping = false;
                _caretProbe.overflowMode = TextOverflowModes.Overflow;
                var prt = _caretProbe.rectTransform;
                prt.anchorMin = prt.anchorMax = new Vector2(0f, 1f);
                prt.pivot = new Vector2(0f, 1f);
                prt.sizeDelta = new Vector2(4000f, 40f);
                prt.anchoredPosition = new Vector2(0f, 0f);
            }
            if (_caretProbe == null) return 0f;
            _caretProbe.font = txt.font;
            _caretProbe.fontSize = txt.fontSize;
            _caretProbe.text = f.text.Substring(0, cp);
            return _caretProbe.preferredWidth;
        }

        float InputScrollTarget(TMP_InputField f, float off)
        {
            var txt = f.textComponent;
            var area = f.textViewport;
            if (area == null) return 0f;
            float viewW = area.rect.width;
            if (viewW <= 1f) return 0f;
            if (!f.isFocused || string.IsNullOrEmpty(txt.text)) return 0f;
            float caretX = InputCaretX(f);
            float margin = 10f;
            float target = 0f;
            if (caretX + off > viewW - margin) target = -(caretX - (viewW - margin));
            else if (caretX + off < margin) target = -caretX + margin;
            return Mathf.Min(0f, target);   // 左边到头就别再往右拖
        }

        void TickInputScroll(TMP_InputField f)
        {
            if (f == null || f.textComponent == null || f.textViewport == null) return;
            var txt = f.textComponent;
            float off = txt.rectTransform.anchoredPosition.x;
            float target = InputScrollTarget(f, off);
            if (Mathf.Abs(off - target) > 0.5f)
            {
                off = Mathf.Lerp(off, target, 1f - Mathf.Exp(-24f * Time.unscaledDeltaTime));
                var p = txt.rectTransform.anchoredPosition;
                p.x = off;
                txt.rectTransform.anchoredPosition = p;
            }
        }

        Button Btn(string name, Transform parent, float x, float y, float w, float h, string label, Color bg, Color fg, Action onClick, int group = 0)
        {
            var img = Box(name, parent, bg, true);
            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.sizeDelta = new Vector2(w, h);
            rt.anchoredPosition = new Vector2(x, -y);
            Image ring, fill;
            AddRing(img, out ring, out fill);
            bool light = bg.r > 0.7f && bg.g > 0.7f && bg.b > 0.7f;
            HoverGrow hover;
            var grp = GroupOfIndex(group);
            if (grp != null)
            {
                // 同一排的按钮：放大时左右邻居往两边让位（和存档卡让位同一套做法）
                var bfx = img.gameObject.AddComponent<BtnFx>();
                bfx.Window = this;
                bfx.Index = grp.Items.Count;
                bfx.BaseX = x;
                bfx.TargetX = x;
                bfx.Group = grp;
                grp.Items.Add(bfx);
                hover = bfx;
            }
            else hover = img.gameObject.AddComponent<HoverGrow>();

            if (light) hover.Bind(ring, fill, bg, new Color(1f, 1f, 1f, 1f), new Color(0.10f, 0.11f, 0.12f, 1f));
            else hover.Bind(ring, fill, bg, Lighten(bg, 0.075f));
            if (light && fill != null) fill.color = bg;
            hover.Scale = 1.045f;

            var btn = img.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(() => { try { onClick(); } catch (Exception e) { Hint("操作失败：" + e.Message, true); } });
            var t = Label("Label", img.transform, label, 20, TextAlignmentOptions.Center, fg);
            Stretch(t.rectTransform, 6);
            return btn;
        }

        /// <summary>
        /// 在 host 内部加一层"白色描边环"：白环铺满 host，再用一张底色图向内收 thickness 挡住中间。
        /// 白边因此落在原始尺寸的内侧，形状还是原来的圆角矩形（不是 Outline 那种往外溢出的描边）。
        /// 返回 (环, 盖板)；两者都排在 host 已有内容之前，不影响文字。
        /// </summary>
        static void AddRing(Image host, out Image ring, out Image fill, bool small = false)
        {
            ring = Box("Ring", host.transform, new Color(1f, 1f, 1f, 0f), true);
            ring.sprite = small ? RingSpriteSmall() : RingSprite();
            ring.type = Image.Type.Sliced;
            var rr = ring.rectTransform;
            rr.anchorMin = Vector2.zero; rr.anchorMax = Vector2.one;
            rr.offsetMin = Vector2.zero; rr.offsetMax = Vector2.zero;
            ring.raycastTarget = false;

            fill = null;   // 底色由宿主自己上色，不再需要内缩盖板
        }

        internal static Color Lighten(Color c, float add)
        {
            return new Color(Mathf.Clamp01(c.r + add), Mathf.Clamp01(c.g + add), Mathf.Clamp01(c.b + add), c.a);
        }

        // ---------------- 搭界面 ----------------
        TextMeshProUGUI _title;
        Image _pauseBox, _prepareBox;
        TextMeshProUGUI _pauseMark, _prepareMark, _countHint;

        void EnsureBuilt()
        {
            if (_root != null) return;

            _root = new GameObject("SlotRoot", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            _root.transform.SetParent(transform, false);

            // 先挂上空白的 CanvasGroup 再建子物体：整个建造过程都是透明的，
            // 不会在加载/预建时把窗口内容闪给玩家看
            _cgRoot = _root.AddComponent<CanvasGroup>();
            _cgRoot.alpha = 0f;
            _cgRoot.blocksRaycasts = false;
            _cgRoot.interactable = false;
            var canvas = _root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            var scaler = _root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 0.5f;

            var back = Box("Backdrop", _root.transform, ColOverlay, false);
            Stretch(back.rectTransform);

            const float W = 1360f, H = 780f;
            var win = Box("Window", _root.transform, ColWindow, true);
            Anchor(win.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(W, H));

            // 顶部标题栏
            var head = Box("Head", win.transform, ColPanelAlt, true);
            Anchor(head.rectTransform, new Vector2(0.5f, 1f), new Vector2(W - 4, 68), new Vector2(0, -2), new Vector2(0.5f, 1f));

            _title = Label("Title", head.transform, "存档 / 读档", 28, TextAlignmentOptions.Left, ColText);
            Anchor(_title.rectTransform, new Vector2(0f, 0.5f), new Vector2(500, 40), new Vector2(28, 0), new Vector2(0f, 0.5f));

            var close = Box("Close", head.transform, ColRow, true);
            Anchor(close.rectTransform, new Vector2(1f, 0.5f), new Vector2(40, 40), new Vector2(-18, 0), new Vector2(1f, 0.5f));
            Image cRing, cFill; AddRing(close, out cRing, out cFill);
            var cFx = close.gameObject.AddComponent<HoverGrow>();
            cFx.Bind(cRing, cFill, ColRow, Lighten(ColRow, 0.05f));
            cFx.Scale = 1.10f;
            var cb = close.gameObject.AddComponent<Button>();
            cb.targetGraphic = close;
            cb.onClick.AddListener(Close);
            var cx = Label("X", close.transform, "×", 26, TextAlignmentOptions.Center, ColText);
            Stretch(cx.rectTransform);

            // 工具栏：搜索 / 排序 / 顺序
            _search = InputFieldEx("Search", win.transform, 32, 88, 520, 44, "搜索标题…", "", 20);
            // 打字时不要每敲一个键就重排一次：等手停下来再切，避免动画被反复打断
            _search.onValueChanged.AddListener(v => { _searchText = v ?? ""; _searchDue = Time.unscaledTime + 0.16f; });
            _searchHint = Label("SearchHint", win.transform, "", 18, TextAlignmentOptions.Left, ColDim);
            Anchor(_searchHint.rectTransform, new Vector2(0f, 1f), new Vector2(300, 24), new Vector2(568, -94), new Vector2(0f, 1f));

            _sortLabel = Label("SortLabel", win.transform, "排序：编号", 18, TextAlignmentOptions.Center, ColText);
            var sortBtn = Btn("SortBtn", win.transform, W - 32 - 140 - 10 - 110 - 10 - 220, 88, 220, 44, "", ColPanel, ColText, CycleSort, 2);
            _sortLabel.transform.SetParent(sortBtn.transform, false);
            Stretch(_sortLabel.rectTransform, 8);

            _orderLabel = Label("OrderLabel", win.transform, "正序 ↓", 18, TextAlignmentOptions.Center, ColText);
            var orderBtn = Btn("OrderBtn", win.transform, W - 32 - 140 - 10 - 110, 88, 110, 44, "", ColPanel, ColText, ToggleOrder, 2);
            _orderLabel.transform.SetParent(orderBtn.transform, false);
            Stretch(_orderLabel.rectTransform, 4);

            // 回到顶部：视口不在最上时才淡入（右上角第三个按钮，和排序/顺序同一排让位）
            var topBtn = Btn("TopBtn", win.transform, W - 32 - 140, 88, 140, 44, "回到顶部", ColPanel, ColText, ScrollToTop, 2);
            _topBtnRt = topBtn.transform as RectTransform;
            _cgTopBtn = GroupOf(topBtn.gameObject);
            _cgTopBtn.alpha = 0f;
            _cgTopBtn.blocksRaycasts = false;
            _cgTopBtn.interactable = false;

            // 批量 + 全选（放在工具栏左侧，和搜索框同一行下方）
            _chipBatch = Box("BatchBtn", win.transform, ColPanel, true);
            Anchor(_chipBatch.rectTransform, new Vector2(0f, 1f), new Vector2(96, 36), new Vector2(32, -156), new Vector2(0f, 1f));
            Image bRing, bFill; AddRing(_chipBatch, out bRing, out bFill);
            var bFx = _chipBatch.gameObject.AddComponent<HoverGrow>();
            bFx.Bind(bRing, bFill, ColPanel, Lighten(ColPanel, 0.06f));
            bFx.Scale = 1.06f;
            var bbtn = _chipBatch.gameObject.AddComponent<Button>();
            bbtn.targetGraphic = _chipBatch;
            bbtn.onClick.AddListener(ToggleBatch);
            var blbl = Label("Label", _chipBatch.transform, "批量", 18, TextAlignmentOptions.Center, ColText);
            Stretch(blbl.rectTransform, 4);

            _chkAll = Box("ChkAll", win.transform, new Color(0.18f, 0.19f, 0.20f, 1f), true);
            _chkAll.sprite = RoundSmall();
            Anchor(_chkAll.rectTransform, new Vector2(0f, 1f), new Vector2(24, 24), new Vector2(144, -162), new Vector2(0f, 1f));
            var abtn = _chkAll.gameObject.AddComponent<Button>();
            abtn.targetGraphic = _chkAll;
            abtn.onClick.AddListener(ToggleAll);
            _allMark = Label("Mark", _chkAll.transform, "✓", 18, TextAlignmentOptions.Center, ColPrimaryText);
            Stretch(_allMark.rectTransform);
            var albl = Label("AllLabel", win.transform, "全选", 18, TextAlignmentOptions.Left, ColText);
            _allLabel = albl;
            Anchor(albl.rectTransform, new Vector2(0f, 1f), new Vector2(60, 26), new Vector2(174, -160), new Vector2(0f, 1f));

            // 只在搜索框有内容时出现的"过滤后全选"
            _chkFilterAll = Box("ChkFilterAll", win.transform, new Color(0.18f, 0.19f, 0.20f, 1f), true);
            _chkFilterAll.sprite = RoundSmall();
            Anchor(_chkFilterAll.rectTransform, new Vector2(0f, 1f), new Vector2(24, 24), new Vector2(248, -162), new Vector2(0f, 1f));
            var fbtn = _chkFilterAll.gameObject.AddComponent<Button>();
            fbtn.targetGraphic = _chkFilterAll;
            fbtn.onClick.AddListener(ToggleFilteredAll);
            _filterMark = Label("Mark", _chkFilterAll.transform, "✓", 18, TextAlignmentOptions.Center, ColPrimaryText);
            Stretch(_filterMark.rectTransform);
            var flbl = Label("FilterAllLabel", win.transform, "过滤后全选", 18, TextAlignmentOptions.Left, ColText);
            Anchor(flbl.rectTransform, new Vector2(0f, 1f), new Vector2(120, 26), new Vector2(278, -160), new Vector2(0f, 1f));
            _filterAllLabel = flbl;

            // 列表管理组的最右：删除（离"进入存档"远一点，避免手滑）
            _btnDelete = Btn("DeleteBtn", win.transform, W - 32 - 110, 156, 110, 36, "删除", ColPanel, ColText, DeleteClicked, 0);

            // 列表
            var listBg = Box("ListBg", win.transform, ColPanelAlt, true);
            Anchor(listBg.rectTransform, new Vector2(0f, 1f), new Vector2(820, 456), new Vector2(32, -200), new Vector2(0f, 1f));

            var viewport = new GameObject("Viewport", typeof(RectTransform));
            viewport.transform.SetParent(listBg.transform, false);
            var vp = viewport.GetComponent<RectTransform>();
            Stretch(vp, 10);
            viewport.AddComponent<RectMask2D>();

            var content = new GameObject("Content", typeof(RectTransform));
            content.transform.SetParent(viewport.transform, false);
            _listContent = content.GetComponent<RectTransform>();
            _listContent.anchorMin = new Vector2(0f, 1f);
            _listContent.anchorMax = new Vector2(1f, 1f);
            _listContent.pivot = new Vector2(0.5f, 1f);
            _listContent.anchoredPosition = Vector2.zero;
            _listContent.sizeDelta = new Vector2(0, 0);

            _scroll = listBg.gameObject.AddComponent<ScrollRect>();
            _scroll.viewport = vp;
            _scroll.content = _listContent;
            _scroll.horizontal = false;
            _scroll.vertical = true;
            // 用 Unrestricted：Clamped 会在 ScrollRect.LateUpdate 里按它自己算的 bounds 把位置夹回去，
            // 我们自己的 EnsureSelectionVisible 每帧再夹一次，两边打架会表现为"滚动位置被吞掉"
            _scroll.movementType = ScrollRect.MovementType.Unrestricted;
            _scroll.scrollSensitivity = 40f;

            // 右侧详情
            var detailBg = Box("DetailBg", win.transform, ColPanelAlt, true);
            Anchor(detailBg.rectTransform, new Vector2(0f, 1f), new Vector2(460, 456), new Vector2(868, -200), new Vector2(0f, 1f));

            var thumbBg = Box("Thumb", detailBg.transform, ColPanel, true);
            Anchor(thumbBg.rectTransform, new Vector2(0.5f, 1f), new Vector2(420, 186), new Vector2(0, -16), new Vector2(0.5f, 1f));
            var pv = new GameObject("Preview", typeof(RectTransform), typeof(Image));
            pv.transform.SetParent(thumbBg.transform, false);
            _preview = pv.GetComponent<Image>();
            _preview.preserveAspect = true;
            _preview.raycastTarget = false;
            _preview.enabled = false;   // 没图的时候 Image 会画成一整块白，先关掉
            Stretch(_preview.rectTransform, 4);

            // 预览图不可用（没有图 / 空旷黑幕）时，这块位置改显示完整名字
            _thumbText = Label("ThumbText", thumbBg.transform, "", 20, TextAlignmentOptions.Center, ColText);
            _thumbText.enableWordWrapping = true;
            _thumbText.overflowMode = TextOverflowModes.Overflow;
            _thumbText.alignment = TextAlignmentOptions.Center;
            Stretch(_thumbText.rectTransform, 18);
            _thumbText.gameObject.SetActive(false);

            // 批量模式：预览区改成"已选中 N 个存档"
            _batchText = Label("BatchText", detailBg.transform, "", 30, TextAlignmentOptions.Center, ColText);
            _batchText.enableWordWrapping = true;
            Anchor(_batchText.rectTransform, new Vector2(0.5f, 1f), new Vector2(420, 120), new Vector2(0, -170), new Vector2(0.5f, 1f));
            _batchText.gameObject.SetActive(false);

            _detail = Label("Detail", detailBg.transform, "", 18, TextAlignmentOptions.TopLeft, ColText);
            var drt = _detail.rectTransform;
            drt.anchorMin = new Vector2(0f, 0f);
            drt.anchorMax = new Vector2(1f, 1f);
            drt.offsetMin = new Vector2(22, 104);
            drt.offsetMax = new Vector2(-22, -214);
            _detail.lineSpacing = 6f;
            _detail.enableWordWrapping = true;
            _detail.overflowMode = TextOverflowModes.Truncate;

            // 写入组：只跟"往磁盘写"有关（新建槽位 / 覆盖当前槽位），放在详情面板底部，
            // 和"读取"（进入存档）分开放，避免一条横排里塞五六种不同功能的按钮。
            var writeCap = Label("WriteCap", detailBg.transform, "写入存档", 15, TextAlignmentOptions.Left, ColDim);
            Anchor(writeCap.rectTransform, new Vector2(0f, 0f), new Vector2(200, 20), new Vector2(22, 78), new Vector2(0f, 0f));
            _btnNew = Btn("NewBtn", detailBg.transform, 20, 392, 200, 44, "复制存档", ColPanel, ColText, NewSlotClicked, 3);
            _newBg = _btnNew.targetGraphic as Image;
            _btnNewLabel = _btnNew.transform.Find("Label") != null ? _btnNew.transform.Find("Label").GetComponent<TextMeshProUGUI>() : null;
            _btnSave = Btn("SaveBtn", detailBg.transform, 240, 392, 200, 44, "存档到此位", ColPanel, ColText, SaveToSelected, 3);

            // 底部：命名 + 两个勾选框 + 按钮
            var nameLabel = Label("NameLabel", win.transform, "名称", 18, TextAlignmentOptions.Left, ColDim);
            Anchor(nameLabel.rectTransform, new Vector2(0f, 1f), new Vector2(60, 26), new Vector2(32, -686), new Vector2(0f, 1f));
            _nameField = InputFieldEx("NameField", win.transform, 92, 676, 340, 44, "（选中存档后可改显示名）", "", 19);
            _nameField.onValueChanged.AddListener(v => { _nameDirty = true; });
            _nameField.onEndEdit.AddListener(v => { ApplyRename(v); });

            // 「读取方式」整组是一个容器，贴在「进入存档」左边，横向位置每帧跟着它走
            // （按钮悬停放大或以后增减底部按钮，这一组都不会被压到或错开）
            var readOpts = new GameObject("ReadOpts", typeof(RectTransform));
            readOpts.transform.SetParent(win.transform, false);
            _readOpts = readOpts.GetComponent<RectTransform>();
            // 容器高 52 = 两行 24 的勾选框（行距 4），顶边对齐「进入存档」顶边(672)，
            // 于是这一块的中线正好落在「进入存档」的中线(698)上；组名也按这条中线垂直居中。
            Anchor(_readOpts, new Vector2(0f, 1f), new Vector2(ReadOptsW, 52), new Vector2(W - 32 - 236 - ReadOptsW - 18, -672), new Vector2(0f, 1f));

            var readCap = Label("ReadCap", _readOpts, "读取方式", 16, TextAlignmentOptions.Left, ColDim);
            Anchor(readCap.rectTransform, new Vector2(0f, 1f), new Vector2(96, 26), new Vector2(0, -13), new Vector2(0f, 1f));

            _pauseBox = Box("ChkPause", _readOpts, new Color(0.18f, 0.19f, 0.20f, 1f), true);
            _pauseBox.sprite = RoundSmall();
            Anchor(_pauseBox.rectTransform, new Vector2(0f, 1f), new Vector2(24, 24), new Vector2(104, 0), new Vector2(0f, 1f));
            var pbtn = _pauseBox.gameObject.AddComponent<Button>();
            pbtn.targetGraphic = _pauseBox;
            pbtn.onClick.AddListener(() => { _chkPause = !_chkPause; _chkPrepare = false; UpdateChecks(); });
            _pauseMark = Label("Mark", _pauseBox.transform, "✓", 18, TextAlignmentOptions.Center, ColPrimaryText);
            Stretch(_pauseMark.rectTransform);
            var pl = Label("PauseLabel", _readOpts, "暂停启动", 18, TextAlignmentOptions.Left, ColText);
            Anchor(pl.rectTransform, new Vector2(0f, 1f), new Vector2(104, 26), new Vector2(130, -1), new Vector2(0f, 1f));

            _prepareBox = Box("ChkPrepare", _readOpts, new Color(0.18f, 0.19f, 0.20f, 1f), true);
            _prepareBox.sprite = RoundSmall();
            Anchor(_prepareBox.rectTransform, new Vector2(0f, 1f), new Vector2(24, 24), new Vector2(104, -28), new Vector2(0f, 1f));
            var qbtn = _prepareBox.gameObject.AddComponent<Button>();
            qbtn.targetGraphic = _prepareBox;
            qbtn.onClick.AddListener(() => { _chkPrepare = !_chkPrepare; _chkPause = false; UpdateChecks(); });
            _prepareMark = Label("Mark", _prepareBox.transform, "✓", 18, TextAlignmentOptions.Center, ColPrimaryText);
            Stretch(_prepareMark.rectTransform);
            var ql = Label("PrepareLabel", _readOpts, "预备启动", 18, TextAlignmentOptions.Left, ColText);
            Anchor(ql.rectTransform, new Vector2(0f, 1f), new Vector2(104, 26), new Vector2(130, -29), new Vector2(0f, 1f));

            // 底部只留"读取"这一件事：名称（元数据）+ 启动方式勾选 + 进入存档。
            // 删除归列表管理（工具栏那排的最右），新建/覆盖归详情面板的写入组，不再混在一条横排里。
            _btnEnter = Btn("EnterBtn", win.transform, W - 32 - 236, 672, 236, 52, "进入存档", ColPrimary, ColPrimaryText, EnterSelected, 1);

            // 缺地图 mod 的红字：和「批量」「删除」同一条横排，空开左边那组勾选框（全选 144..234、过滤后全选 248..398），
            // 落在实测空着的 412..1192 这一段。单行、超宽就省略号 —— 完整内容看悬停浮窗/详情弹窗。
            BuildMissingTip(win.transform);

            _hint = Label("Hint", win.transform, "点一行选中 · 滚轮滚动 · ↑↓ 移动/按住连移 · Enter 进入 · Esc 关闭", 17, TextAlignmentOptions.Left, ColDim);
            Anchor(_hint.rectTransform, new Vector2(0f, 0f), new Vector2(900, 24), new Vector2(32, 26), new Vector2(0f, 0f));

            BuildConfirm(win.transform);
            UpdateChecks();
            _root.SetActive(false);
        }

        void UpdateChecks()
        {
            ConfigureBox(_pauseBox, _pauseMark, _chkPause);
            ConfigureBox(_prepareBox, _prepareMark, _chkPrepare);
        }

        /// <summary>
        /// 勾选框的悬停效果：白边淡入 + 轻微放大（勾选框不算按钮，之前去掉过，这里按新要求加回来）。
        /// 勾选会整体换色，所以底色要一起同步给高光层，否则勾上之后高光还是旧色。
        /// </summary>
        void ConfigureBox(Image box, TextMeshProUGUI mark, bool on)
        {
            if (box == null) return;
            var hover = box.GetComponent<HoverGrow>();
            if (hover == null)
            {
                Image ring, fill;
                AddRing(box, out ring, out fill, true);      // 小圆角描边：24px 的框不会变成圆
                hover = box.gameObject.AddComponent<HoverGrow>();
                hover.Bind(ring, fill, OffBoxCol, Lighten(OffBoxCol, 0.12f));
                hover.Scale = 1.12f;
                foreach (Transform child in box.transform)
                {
                    if (child.name == "Ring" || child.name == "Fill") continue;
                    child.SetAsLastSibling();
                }
            }
            var fx = box.GetComponent<CheckFx>();
            if (fx == null)
            {
                fx = box.gameObject.AddComponent<CheckFx>();
                fx.Hover = hover;
            }
            fx.Box = box;
            fx.Mark = mark;
            fx.On = on;
        }

        void Hint(string text, bool warn)
        {
            if (_hint != null) { _hint.text = text; _hint.color = warn ? new Color(0.95f, 0.75f, 0.45f) : ColDim; }
        }

        // ---------------- 列表 ----------------
        void Refresh()
        {
            if (_root == null) return;
            _sw.Restart();
            if (_scanCache != null) ApplyScan(_scanCache);   // 上次扫到的直接用，后台再更新
            // 第一次开窗（还没有缓存）也不在这里读盘：让后台线程去读，界面先出来
            TScan = 0;
            TScan = _sw.ElapsedMilliseconds;
            _sw.Restart(); RefreshList(); TRows = _sw.ElapsedMilliseconds;
        }

        void Scan()
        {
            var all = ScanNow();
            _scanCache = all;
            ApplyScan(all);
        }

        /// <summary>纯读盘：只碰文件和 POCO，不碰任何 Unity 对象（所以可以放后台线程跑）。</summary>
        static List<(int slot, SlotMeta meta)> ScanNow()
        {
            var all = new List<(int slot, SlotMeta meta)>();
            try
            {
                if (Directory.Exists(SaveSlot.SlotsDir))
                    foreach (var d in Directory.GetDirectories(SaveSlot.SlotsDir, "slot_*"))
                    {
                        var nm = Path.GetFileName(d);
                        int n;
                        if (!int.TryParse(nm.Substring(5), out n)) continue;
                        // 一个坏档不能带走整张列表：逐槽位兜住异常
                        try
                        {
                            var m = SaveSlot.ReadMeta(n);
                            if (m == null) continue;
                            all.Add((n, m));
                        }
                        catch (Exception e) { ModLog.W("[存档位] 读 slot " + n + " 的 meta 失败: " + e.Message); }
                    }
            }
            catch (Exception e) { ModLog.W("[存档位] 扫描存档失败: " + e.Message); }
            return all;
        }

        /// <summary>把扫到的结果套到界面数据上（主线程）。</summary>
        void ApplyScan(List<(int slot, SlotMeta meta)> all)
        {
            _metas.Clear(); _slotOfRow.Clear();
            if (all != null) foreach (var e in all) { _metas.Add(e.meta); _slotOfRow.Add(e.slot); }
            _orderCache.Clear();   // 存档集合变了，六份顺序重算
            // 缺地图 mod 的档重算一次：先把缓存清掉（玩家可能刚好把 mod 装回来了）
            _groupOkCache.Clear();
            // 注意：这里不能抓关卡目录（预建窗口时抓过一次，进游戏就崩 —— ApplyScan 会在预建/扫描回填里
            // 被调用，那时候 Unity 资源还没稳定）。抓目录只放在 Plugin.Update 的 8 秒节拍里和 Open() 里。
            _unavailableSlots.Clear();
            for (int i = 0; i < _metas.Count; i++)
                if (!RowAvailable(i) && i < _slotOfRow.Count) _unavailableSlots.Add(_slotOfRow[i]);
            if (_unavailableSlots.Count > 0)
                ModLog.I("[存档位] 有 " + _unavailableSlots.Count + " 张档需要的地图 mod 当前缺失（已灰掉，不可进入）");
            PrebuildOrders();
        }

        void KickScan()
        {
            if (_scanBusy) return;
            _scanBusy = true;
            try
            {
                System.Threading.Tasks.Task.Run(() =>
                {
                    List<(int slot, SlotMeta meta)> list = null;
                    try { list = ScanNow(); } catch { }
                    _scanPending = list;
                    _scanBusy = false;
                });
            }
            catch { _scanBusy = false; }
        }

        /// <summary>后台扫描回来了就换上（内容没变就什么都不做，免得白闪一轮）。</summary>
        void TickScan()
        {
            var pend = _scanPending;
            if (pend == null) return;
            _scanPending = null;
            if (_metas.Count == pend.Count)
            {
                bool same = true;
                for (int i = 0; i < pend.Count && same; i++) same = Key(_metas[i]) == Key(pend[i].meta);
                if (same) { _scanCache = pend; return; }
            }
            _scanCache = pend;
            ApplyScan(pend);
            Hint("", false);
            RefreshList(IsOpen);   // 没开窗就直接（不带动画）把行建好，等会儿 F7 立刻就是完整的
        }

        static string Key(SlotMeta m)
        {
            var no = string.IsNullOrEmpty(m.LevelNo) ? (m.ChapterName ?? "") : m.LevelNo;
            return no + "|" + (m.Day.ToString("D3")) + "|" + (m.SavedAtUtc ?? "");
        }

        bool Match(SlotMeta m)
        {
            if (string.IsNullOrEmpty(_searchText)) return true;
            var name = SaveNaming.FallbackFor(m);
            return name != null && name.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void RefreshList(bool animate = false, bool quick = false)
        {
            if (_root == null) return;
            // 上一次的分帧建行还没建完就又要刷新（连续打字/连点排序）：直接把剩下的补齐，
            // 否则半成品行数会让后面的"行数是否一致"判断走错分支
            if (_buildQueue != null)
            {
                BuildRowsChunk(_buildQueue.Count);
                _buildQueue = null;
                _finishPending = null;
            }
            var visible = FilteredOrder();

            if (animate && _views.Count > 0)
            {
                // 行数变化也照样动画：多出来的先销毁，少了的补出来（补的直接绑好，等下一轮再动画）
                while (_rows.Count > visible.Count)
                {
                    int last = _rows.Count - 1;
                    if (_rows[last] != null) Destroy(_rows[last]);
                    _rows.RemoveAt(last);
                    _views.RemoveAt(last);
                }
                float ny = TopPad;
                for (int k = 0; k < visible.Count; k++) ny += RowH + RowGap;
                _listContent.sizeDelta = new Vector2(0, Mathf.Max(ny + RowH * (HoverScale - 1f) + TopPad, 1f));
                _hoverRow = -1;
                ApplyRowTargets();

                _pendingOrder = visible;
                _switchT0 = Time.unscaledTime;
                _switchDone = 0;
                // 排序切换按行慢慢走（能看清一行行换过去）；搜索筛选走快档，扫一眼就到位
                _switchStagger = quick
                    ? Mathf.Clamp(0.45f / Mathf.Max(1, visible.Count), 0.012f, 0.05f)
                    : Mathf.Clamp(1.2f / Mathf.Max(1, visible.Count), 0.03f, 0.12f);
                _switchDelay = new float[visible.Count];
                _switchBound = new bool[visible.Count];
                for (int i = 0; i < visible.Count; i++)
                {
                    if (i < _views.Count)
                    {
                        // 这一行本来就显示着同一个存档 ⇒ 不重绑、不闪，只有真的变了才动
                        if (_views[i] != null && _views[i].Meta == visible[i]) { _switchBound[i] = true; _switchDone++; continue; }
                        _switchDelay[i] = i * _switchStagger;
                        continue;
                    }
                    // 新补出来的行：先建好、直接绑到位，不参与这一轮动画
                    var nr = MakeRow(visible[i], TopPad + i * (RowH + RowGap));
                    _rows.Add(nr);
                    BindRowAt(i, visible[i], false);
                    _switchBound[i] = true;
                    _switchDone++;
                }
            }
            else if (_views.Count != visible.Count)
            {
                foreach (var r in _rows) if (r != null) Destroy(r);
                _rows.Clear();
                _views.Clear();
                _pendingOrder = null;
                _buildQueue = visible;
                _buildCursor = 0;

                float y = TopPad + visible.Count * (RowH + RowGap);
                _listContent.sizeDelta = new Vector2(0, Mathf.Max(y + RowH * (HoverScale - 1f) + TopPad, 1f));
                _listContent.anchoredPosition = Vector2.zero;
                _hoverRow = -1;

                // 开窗时一次只建够填满视口的行（不卡帧）；没开窗（预建阶段）就一次建完，反正玩家看不见
                BuildRowsChunk(IsOpen ? _buildChunk : visible.Count);
                if (_buildCursor >= _buildQueue.Count)
                {
                    _buildQueue = null;
                    ApplyRowTargets();
                }
                else
                {
                    // 剩下的行分帧建；建完再做收尾（选中/详情/计数）
                    FinishRefreshDeferred(visible);
                    return;
                }
            }
            else if (animate && visible.Count > 0)
            {
                // 行数和目标一致：不重建，逐行自上而下把这一行换成新存档（还没换到的行仍然指向旧存档，
                // 所以手快点进去，进的是屏幕上这一行原本那个存档）
                _pendingOrder = visible;
                _switchT0 = Time.unscaledTime;
                _switchDone = 0;
                // 每行固定间隔，自上而下像波浪一样一行一行换（不看总步长；行数多就慢慢走完）
                _switchStagger = 0.15f;   // 每行间隔，固定值；行数多就走得久一点，不再压缩
                _switchDelay = new float[visible.Count];
                _switchBound = new bool[visible.Count];
                for (int i = 0; i < visible.Count; i++) _switchDelay[i] = i * _switchStagger;
            }
            else
            {
                _pendingOrder = null;
                _switchDelay = null;
                _switchBound = null;
                for (int i = 0; i < visible.Count; i++) BindRowAt(i, visible[i], false);
            }

            if (quick)
            {
                // 筛选后结果集变了：回到列表顶部，别停在中段
                _scrollWant = 0f;
                _scrollAnim = true;
            }

            FinishRefresh(visible);
        }

        void FinishRefresh(List<int> visible)
        {
            if (_countHint == null)
            {
                // 计数放在窗口标题栏里（原来挂在 _root 上，跑到游戏画面右上角去了）
                _countHint = Label("Count", _title != null ? _title.transform.parent : _root.transform, "", 17,
                    TextAlignmentOptions.Right, ColDim);
                Anchor(_countHint.rectTransform, new Vector2(1f, 0.5f), new Vector2(380, 24), new Vector2(-76, 0), new Vector2(1f, 0.5f));
            }
            _countHint.text = "共 " + visible.Count + " / " + _metas.Count + " 个存档";

            if (_views.Count == 0) _sel = -1;                       // 完全没有：不显示选中
            else if (_sel >= _views.Count) _sel = _views.Count - 1; // 这个位置不存在了：往上找最近的一个
            else if (_sel < 0) _sel = 0;

            // 新建槽位 / 存档后：把选中挪到刚写的那一行，闪一下，并滚到看得见的位置
            if (_selSlotWant >= 0)
            {
                for (int i = 0; i < _views.Count; i++)
                {
                    var v = _views[i];
                    if (v == null || v.Meta < 0 || v.Meta >= _slotOfRow.Count) continue;
                    if (_slotOfRow[v.Meta] != _selSlotWant) continue;
                    _sel = i;
                    if (v.Fx != null) v.Fx.Flash(0.3f);
                    ScrollTo(v.Meta);
                    break;
                }
                _selSlotWant = -1;
            }

            Highlight();
            if (_views.Count == 0)
            {
                _detail.text = "没有匹配的存档。";
                _preview.enabled = false;
                if (_thumbText != null) _thumbText.gameObject.SetActive(false);
                _detailPhase = 0; _detailShown = -1;
                SetDetailAlpha(1f);   // 空结果也要看得见这行提示，别停在淡出中途
            }
            else if (!_batch) RequestDetail(SelectedMeta);
            UpdateBatchText();
            UpdateAllMark();
        }

        void BuildRowsChunk(int n)
        {
            if (_buildQueue == null) return;
            int end = Mathf.Min(_buildQueue.Count, _buildCursor + n);
            for (; _buildCursor < end; _buildCursor++)
            {
                int k = _buildCursor;
                var row = MakeRow(_buildQueue[k], TopPad + k * (RowH + RowGap));
                _rows.Add(row);
            }
        }

        /// <summary>行还在分批建的时候先把"收尾"也排上，等行建齐再执行。</summary>
        List<int> _finishPending;
        int _finishSel = -1;
        void FinishRefreshDeferred(List<int> visible) { _finishPending = visible; }

        void TickBuild()
        {
            if (_buildQueue == null) return;
            BuildRowsChunk(Mathf.Max(_buildChunk, 24));
            if (_buildCursor < _buildQueue.Count) return;
            _buildQueue = null;
            ApplyRowTargets();
            var vis = _finishPending;
            _finishPending = null;
            if (vis != null) FinishRefresh(vis);
        }

        GameObject MakeRow(int idx, float y)
        {
            var meta = _metas[idx];
            var bg = Box("Row" + idx, _listContent, ColRow, true);
            var rt = bg.rectTransform;
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.offsetMin = new Vector2(RowPad, 0);
            rt.offsetMax = new Vector2(-RowPad, 0);
            rt.sizeDelta = new Vector2(rt.sizeDelta.x, RowH);
            rt.anchoredPosition = new Vector2(0f, -y);

            Image rowRing, rowFill;
            AddRing(bg, out rowRing, out rowFill);
            var fx = bg.gameObject.AddComponent<RowFx>();
            fx.Window = this;
            fx.Row = _rows.Count;          // 可见行序号（= 已建好的行数）
            fx.Bind(rowRing, rowFill, ColRow, Lighten(ColRow, 0.035f));
            fx.Scale = HoverScale;
            fx.TargetY = -y;

            var drag = bg.gameObject.AddComponent<RowDrag>();
            drag.Window = this;
            drag.Meta = idx;
            drag.Row = _rows.Count;

            var id = Label("Id", bg.transform, "SLOT " + _slotOfRow[idx], 16, TextAlignmentOptions.Left, ColDim);
            Anchor(id.rectTransform, new Vector2(0f, 0.5f), new Vector2(110, 24), new Vector2(18, 0), new Vector2(0f, 0.5f));

            var name = Label("Name", bg.transform, SaveNaming.FallbackFor(meta), 20, TextAlignmentOptions.Left, ColText);
            var nrt = name.rectTransform;
            nrt.anchorMin = new Vector2(0f, 0.5f);
            nrt.anchorMax = new Vector2(1f, 0.5f);
            nrt.pivot = new Vector2(0f, 0.5f);
            nrt.offsetMin = new Vector2(132, -14);
            nrt.offsetMax = new Vector2(-150, 14);

            var sub = Label("Sub", bg.transform, SubLine(meta), 16, TextAlignmentOptions.Right, ColDim);
            var srt = sub.rectTransform;
            srt.anchorMin = new Vector2(1f, 0.5f);
            srt.anchorMax = new Vector2(1f, 0.5f);
            srt.pivot = new Vector2(1f, 0.5f);
            srt.sizeDelta = new Vector2(300, 24);
            srt.anchoredPosition = new Vector2(-18, 0);

            var view = bg.gameObject.AddComponent<RowView>();
            view.Window = this; view.Bg = bg;
            view.Id = id; view.Name = name; view.Sub = sub;
            view.Drag = drag; view.Fx = fx; view.Meta = idx;
            _views.Add(view);

            bg.gameObject.name = "Row" + idx;
            return bg.gameObject;
        }

        static string SubLine(SlotMeta m)
        {
            var day = "D" + (m.Day + 1);
            return day + " · 塔" + m.TowerCount + "/敌" + m.EnemyCount + " · " + (m.SavedAt ?? "");
        }

        /// <summary>悬停某行：这一行放大，它下面的行整体下移一个"放大量"，保持原间距。</summary>
        internal void SetHoverRow(int row)
        {
            int mi = MetaOfRow(row);
            if (mi >= 0 && !RowAvailable(mi)) row = -1;   // 缺 mod 的档不放大、不高亮
            _hoverRow = row;
            ApplyRowTargets();
        }

        const float ExpandPx = RowH * (HoverScale - 1f);   // 与放大倍数对应的高度增量

        void ApplyRowTargets()
        {
            // 基础位置 = 等间距排列；悬停行之后的所有行再整体下移 ExpandPx（= 放大后多出来的高度）
            for (int i = 0; i < _rows.Count; i++)
            {
                var fx = _rows[i] != null ? _rows[i].GetComponent<RowFx>() : null;
                if (fx == null) continue;
                float y = TopPad + i * (RowH + RowGap);
                if (_hoverRow >= 0 && i > _hoverRow) y += ExpandPx;
                fx.TargetY = -y;
            }
            if (_listContent != null)
                _listContent.sizeDelta = new Vector2(0, Mathf.Max(TopPad + _rows.Count * (RowH + RowGap) + ExpandPx, 1f));
        }

        /// <summary>缺地图 mod 时：显眼位置一行红字说清缺什么 + 「进入存档」按钮变灰、不可点、无悬停特效。</summary>
        void UpdateMissingUi()
        {
            int mi = SelectedMeta;
            var m = (mi >= 0 && mi < _metas.Count) ? _metas[mi] : null;
            string why = ModProblem(m);
            bool miss = why != null;
            SelectedMissing = miss;
            _missMeta = m;
            _missWhy = why;
            if (miss) _missLines = MissingLines(m);
            if (_missChip != null)
            {
                if (_missChip.activeSelf != miss) _missChip.SetActive(miss);
                if (miss) _missingTip.text = "缺少地图 mod：" + why;   // 单行，超宽走省略号；完整内容在浮窗/弹窗里
                if (!miss && _missHoverOn) HideMissingHover();
            }
            if (!miss && _missBox != null && _missBox.activeSelf) HideMissingDetail();
            if (_btnEnter != null)
            {
                bool can = !miss && !_batch;
                var img = _btnEnter.GetComponent<Image>();
                if (img != null) img.color = miss ? ColBtnOff : ColPrimary;
                var t = _btnEnter.GetComponentInChildren<TextMeshProUGUI>();
                if (t != null) t.color = miss ? new Color(0.55f, 0.56f, 0.57f, 1f) : ColPrimaryText;
                var fx = _btnEnter.GetComponent<HoverGrow>();
                if (fx != null) fx.enabled = !miss;      // 不再有悬停/放大特效
                _btnEnter.interactable = can;            // 点击无反应
            }
        }


        // ---------------- 缺地图 mod：单行红字（可悬停/可点）＋ 悬停浮窗 ＋ 详情弹窗 ----------------

        /// <summary>固定位置放不下不固定长度的文字 —— 所以：单行红字只放"一句话摘要"（超宽就省略号），
        /// 悬停出跟随鼠标的浮窗（多行、完整），点开出详情弹窗（窗口高度按内容长、模组名逐行列表，Esc/返回都能关）。</summary>
        void BuildMissingTip(Transform win)
        {
            _winRect = win as RectTransform;

            var host = Box("MissingTip", win, new Color(0f, 0f, 0f, 0f), true);
            Anchor(host.rectTransform, new Vector2(0f, 1f), new Vector2(780, 28), new Vector2(412, -160), new Vector2(0f, 1f));
            _missChip = host.gameObject;
            Image ring, fill; AddRing(host, out ring, out fill);
            _missChipFx = host.gameObject.AddComponent<HoverGrow>();
            // 底色透明，只在悬停时出红色描边；放大一点，像按钮那样"整句高亮"
            _missChipFx.Bind(ring, fill, new Color(0f, 0f, 0f, 0f), new Color(0f, 0f, 0f, 0f), ColRed);
            _missChipFx.Scale = 1.03f;
            var btn = host.gameObject.AddComponent<Button>();
            btn.transition = Selectable.Transition.None;
            btn.targetGraphic = host;
            btn.onClick.AddListener(OpenMissingDetail);

            _missingTip = Label("Label", host.transform, "", 16, TextAlignmentOptions.Left, ColRed);
            // 高度不能贴着 16px 字号给：TMP 行高约 19，框只有 16 高会把整行裁掉（整句字都不显示）
            Anchor(_missingTip.rectTransform, new Vector2(0f, 0.5f), new Vector2(768, 26), new Vector2(6, 0), new Vector2(0f, 0.5f));
            _missingTip.enableWordWrapping = false;
            _missingTip.overflowMode = TextOverflowModes.Ellipsis;
            _missChip.SetActive(false);

            // 悬停浮窗（跟着鼠标）
            var hb = Box("MissingHover", win, new Color(0.055f, 0.06f, 0.066f, 0.97f), true);
            _missHover = hb.gameObject;
            _missHoverPanel = hb.rectTransform;
            Anchor(_missHoverPanel, new Vector2(0.5f, 0.5f), new Vector2(520, 120), Vector2.zero, new Vector2(0f, 1f));
            hb.raycastTarget = false;
            _missHoverText = Label("Body", _missHover.transform, "", 17, TextAlignmentOptions.TopLeft, ColText);
            _missHoverText.enableWordWrapping = true;
            _missHoverText.lineSpacing = 6f;
            _missHoverText.raycastTarget = false;
            Anchor(_missHoverText.rectTransform, new Vector2(0f, 1f), new Vector2(490, 96), new Vector2(15, -12), new Vector2(0f, 1f));
            _missHover.SetActive(false);

            // 详情弹窗（内容多就长高）
            _missBox = new GameObject("MissingDetail", typeof(RectTransform));
            _missBox.transform.SetParent(win, false);
            var brt = _missBox.GetComponent<RectTransform>();
            brt.anchorMin = Vector2.zero; brt.anchorMax = Vector2.one; brt.offsetMin = Vector2.zero; brt.offsetMax = Vector2.zero;

            // 点窗外空白关掉弹窗（不铺全屏遮罩：游戏自己的场景被压暗不好看，弹窗本身做成不透明压住列表就够）
            var blank = Box("Blank", _missBox.transform, new Color(0f, 0f, 0f, 0.001f), false);
            Stretch(blank.rectTransform);
            var blankBtn = blank.gameObject.AddComponent<Button>();
            blankBtn.transition = Selectable.Transition.None;
            blankBtn.onClick.AddListener(HideMissingDetail);

            var panel = Box("Panel", _missBox.transform, new Color(0.086f, 0.092f, 0.099f, 1f), true);
            _missBoxPanel = panel.rectTransform;
            Anchor(_missBoxPanel, new Vector2(0.5f, 0.5f), new Vector2(760, 380));

            _missBoxTitle = Label("Title", panel.transform, "缺少地图 mod", 24, TextAlignmentOptions.Left, ColRed);
            Anchor(_missBoxTitle.rectTransform, new Vector2(0f, 1f), new Vector2(680, 34), new Vector2(30, -26), new Vector2(0f, 1f));

            _missBoxBody = Label("Body", panel.transform, "", 18, TextAlignmentOptions.TopLeft, ColText);
            _missBoxBody.enableWordWrapping = true;
            _missBoxBody.lineSpacing = 8f;
            Anchor(_missBoxBody.rectTransform, new Vector2(0f, 1f), new Vector2(700, 200), new Vector2(30, -74), new Vector2(0f, 1f));

            // 底部「返回」：通用按钮样式（描边环 + 悬停放大/高亮）
            var back = Box("Back", panel.transform, ColPanel, true);
            Anchor(back.rectTransform, new Vector2(0.5f, 0f), new Vector2(220, 48), new Vector2(0, 26), new Vector2(0.5f, 0f));
            Image bRing, bFill; AddRing(back, out bRing, out bFill);
            var bFx = back.gameObject.AddComponent<HoverGrow>();
            _missBackFx = bFx;
            bFx.Bind(bRing, bFill, ColPanel, Lighten(ColPanel, 0.07f), new Color(1f, 1f, 1f, 0.85f));
            bFx.Scale = 1.045f;
            var backBtn = back.gameObject.AddComponent<Button>();
            backBtn.targetGraphic = back;
            backBtn.onClick.AddListener(HideMissingDetail);
            var bl = Label("Label", back.transform, "返回", 20, TextAlignmentOptions.Center, ColText);
            Stretch(bl.rectTransform, 6);

            _missBox.SetActive(false);
        }

        /// <summary>详情弹窗/悬停浮窗里的完整内容：多行，模组名逐行列表。</summary>
        static List<string> MissingLines(SlotMeta m)
        {
            var lines = new List<string>();
            if (m == null) return lines;
            string what = !string.IsNullOrEmpty(m.LevelNo) ? m.LevelNo
                : (!string.IsNullOrEmpty(m.LevelName) ? m.LevelName : (m.LevelDataKey ?? "?"));
            lines.Add("存档：" + (string.IsNullOrEmpty(m.Name) ? "（未命名）" : m.Name));
            lines.Add("关卡：" + (string.IsNullOrEmpty(m.ChapterName) ? "?" : m.ChapterName) + " - " + what);
            string why = ModProblem(m);
            lines.Add("原因：" + (string.IsNullOrEmpty(why) ? "（无）" : why));
            List<string> gone = null;
            try { gone = PluginFiles.Removed(m.Plugins); } catch { }
            if (gone != null && gone.Count > 0)
            {
                lines.Add("");
                lines.Add("自这张档存下之后不见了的 mod 文件（" + gone.Count + " 个）：");
                foreach (var g in gone) lines.Add("· " + g);
                lines.Add("");
                lines.Add("装回对应的 mod 再读；不打算装就删掉这张档。");
            }
            else
            {
                lines.Add("");
                lines.Add("存档里没记下当时装了哪些 mod，只能确定这一关现在没有了。");
                lines.Add("装回对应的地图 mod 再读；不打算装就删掉这张档。");
            }
            return lines;
        }

        internal void OpenMissingDetail()
        {
            if (_missBox == null) return;
            var lines = _missLines != null && _missLines.Count > 0 ? _missLines : MissingLines(_missMeta);
            _missBoxBody.text = string.Join("\n", lines.ToArray());
            _missBoxBody.ForceMeshUpdate();
            float bodyH = Mathf.Ceil(_missBoxBody.preferredHeight) + 6f;
            float panelH = Mathf.Clamp(74f + bodyH + 96f, 260f, 700f);
            _missBoxPanel.sizeDelta = new Vector2(760, panelH);
            _missBoxBody.rectTransform.sizeDelta = new Vector2(700, Mathf.Min(bodyH, panelH - 170f));
            HideMissingHover();
            _missBox.transform.SetAsLastSibling();   // 盖在列表/详情/按钮之上，遮罩才真的压暗背景
            _missBox.SetActive(true);
        }

        internal void HideMissingDetail()
        {
            if (_missBox != null) _missBox.SetActive(false);
        }

        internal bool MissingDetailOpen => _missBox != null && _missBox.activeSelf;

        /// <summary>Esc 关详情弹窗（Update 里的 Esc 分支和驱动测试走同一段代码）。</summary>
        internal bool TryCloseMissingDetailByEsc()
        {
            if (!MissingDetailOpen) return false;
            HideMissingDetail();
            return true;
        }

        public static bool EscCloseForTest() { return _inst != null && _inst.TryCloseMissingDetailByEsc(); }

        void HideMissingHover()
        {
            _missHoverOn = false;
            if (_missHover != null) _missHover.SetActive(false);
        }

        /// <summary>悬停红字：显示跟随鼠标的多行浮窗（完整内容），位置每一帧跟着鼠标走。</summary>
        void TickMissingHover()
        {
            if (_missHover == null) return;
            bool on = _missChip != null && _missChip.activeSelf && _missChipFx != null && _missChipFx.IsHovered && !MissingDetailOpen;
            if (on != _missHoverOn)
            {
                _missHoverOn = on;
                _missHover.SetActive(on);
                if (on)
                {
                    var lines = _missLines != null && _missLines.Count > 0 ? _missLines : MissingLines(_missMeta);
                    _missHoverText.text = string.Join("\n", lines.ToArray());
                    _missHoverText.ForceMeshUpdate();
                    float h = Mathf.Ceil(_missHoverText.preferredHeight) + 24f;
                    float w = Mathf.Clamp(Mathf.Ceil(_missHoverText.preferredWidth) + 34f, 340f, 620f);
                    _missHoverPanel.sizeDelta = new Vector2(w, h);
                    _missHoverText.rectTransform.sizeDelta = new Vector2(w - 30f, h - 24f);
                    _missHover.transform.SetAsLastSibling();   // 列表行是后建的：不置顶就被行压在下面
                }
            }
            if (!on) return;
            try
            {
                var canvas = _missHover.GetComponentInParent<Canvas>();
                var cam = (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay) ? canvas.worldCamera : null;
                Vector2 local;
                var target = _winRect != null ? _winRect : _missHoverPanel.parent as RectTransform;
                if (target != null && RectTransformUtility.ScreenPointToLocalPointInRectangle(target, Input.mousePosition, cam, out local))
                {
                    // 贴鼠标右下；靠近窗口边缘就翻到左边/上边，绝不跑出窗口
                    float hw = target.rect.width * 0.5f, hh = target.rect.height * 0.5f;
                    float pw = _missHoverPanel.sizeDelta.x, ph = _missHoverPanel.sizeDelta.y;
                    Vector2 pos = local + new Vector2(20f, -16f);
                    if (pos.x + pw > hw - 8f) pos.x = local.x - 20f - pw;
                    if (pos.y - ph < -hh + 8f) pos.y = local.y + 16f + ph;
                    pos.x = Mathf.Clamp(pos.x, -hw + 8f, Mathf.Max(-hw + 8f, hw - 8f - pw));
                    pos.y = Mathf.Clamp(pos.y, -hh + 8f + ph, hh - 8f);
                    _missHoverPanel.anchoredPosition = pos;
                }
            }
            catch { }
        }

        /// <summary>测试用：把悬停浮窗强制显示出来（不用真的把鼠标移上去），顺便报尺寸。</summary>
        internal string HoverMissingForTest()
        {
            if (_missChip == null) return "没有红字控件";
            var lines = _missLines != null && _missLines.Count > 0 ? _missLines : MissingLines(_missMeta);
            _missHoverText.text = string.Join("\n", lines.ToArray());
            _missHoverText.ForceMeshUpdate();
            float h = Mathf.Ceil(_missHoverText.preferredHeight) + 24f;
            float w = Mathf.Clamp(Mathf.Ceil(_missHoverText.preferredWidth) + 34f, 340f, 620f);
            _missHoverPanel.sizeDelta = new Vector2(w, h);
            _missHoverText.rectTransform.sizeDelta = new Vector2(w - 30f, h - 24f);
            _missHover.SetActive(true);
            _missHoverOn = true;
            return "浮窗=" + w.ToString("0") + "x" + h.ToString("0") + " 行数=" + lines.Count;
        }

        /// <summary>测试用：把红字的悬停状态打进去/打出来（和鼠标进出走的是同一个 OnPointerEnter/Exit）。</summary>
        public static void HoverChipForTest(bool on)
        {
            if (_inst == null || _inst._missChipFx == null) return;
            if (on) _inst._missChipFx.OnPointerEnter(null);
            else _inst._missChipFx.OnPointerExit(null);
        }

        /// <summary>测试用：悬停状态 + 浮窗显隐 + 鼠标位置 + 浮窗位置（验证"跟着鼠标、离开就消失"）。</summary>
        public static string HoverStateForTest()
        {
            if (_inst == null) return "窗口没开";
            var i = _inst;
            bool vis = i._missHover != null && i._missHover.activeSelf;
            string pos = i._missHoverPanel != null ? i._missHoverPanel.anchoredPosition.ToString("F0") : "无";
            string size = i._missHoverPanel != null ? i._missHoverPanel.sizeDelta.ToString("F0") : "无";
            string label = "无";
            try
            {
                var t = i._missingTip;
                if (t != null)
                {
                    var rtt = t.rectTransform;
                    label = "字号=" + t.fontSize.ToString("0") + " 字色=" + t.color.ToString("F2")
                        + " 文本长度=" + (t.text == null ? 0 : t.text.Length)
                        + " 尺寸=" + rtt.rect.width.ToString("0") + "x" + rtt.rect.height.ToString("0")
                        + " 兄弟序=" + rtt.GetSiblingIndex() + "/" + (rtt.parent != null ? rtt.parent.childCount : 0)
                        + " 显示=" + (t.enabled ? "开" : "关");
                }
            }
            catch { }
            return "悬停=" + (i._missChipFx != null && i._missChipFx.IsHovered ? "是" : "否")
                + " 浮窗=" + (vis ? "显" : "隐")
                + " 鼠标屏幕位置=" + Input.mousePosition.ToString("F0")
                + " 浮窗局部位置=" + pos + " 浮窗尺寸=" + size
                + " | 红字:" + label;
        }

        /// <summary>测试用：把弹窗「返回」按钮按悬停状态画出来（验证预选放大+高亮）。</summary>
        public static string BackHoverForTest(bool on)
        {
            if (_inst == null || _inst._missBackFx == null) return "没有返回按钮";
            _inst._missBackFx.ForceHover(on);
            var rt = _inst._missBackFx.transform as RectTransform;
            return "返回键悬停=" + (on ? "是" : "否") + " 缩放=" + (rt != null ? rt.localScale.x.ToString("F3") : "?");
        }

        public static void OpenMissingDetailForTest() { if (_inst != null) _inst.OpenMissingDetail(); }
        public static void HideMissingDetailForTest() { if (_inst != null) _inst.HideMissingDetail(); }
        public static string HoverMissingUiForTest() { return _inst != null ? _inst.HoverMissingForTest() : "窗口没开"; }
        public static string MissingDetailUiForTest() { return _inst != null ? _inst.MissingDetailForTest() : "窗口没开"; }

        /// <summary>测试用：详情弹窗开/关与尺寸。</summary>
        internal string MissingDetailForTest()
        {
            return "弹窗=" + (MissingDetailOpen ? "显" : "隐")
                + (_missBoxPanel != null ? (" 面板=" + _missBoxPanel.sizeDelta.x.ToString("0") + "x" + _missBoxPanel.sizeDelta.y.ToString("0")) : "")
                + " 置顶=" + (_missBox != null && _missBox.transform.GetSiblingIndex() == _missBox.transform.parent.childCount - 1 ? "是" : "否")
                + " 行数=" + (_missLines != null ? _missLines.Count : 0)
                + " 首行=" + (_missLines != null && _missLines.Count > 0 ? _missLines[0] : "（空）");
        }

        void Highlight()
        {
            for (int i = 0; i < _rows.Count; i++) ApplyRowColors(i);
            UpdateMissingUi();
            // F5/F9 用的槽位跟着选中的那一行走
            int mi = (_sel >= 0 && _sel < _views.Count && _views[_sel] != null) ? _views[_sel].Meta : -1;
            if (mi >= 0 && mi < _slotOfRow.Count) Hotkey.SetSlot(_slotOfRow[mi]);
        }

        void ApplyRowColors(int i)
        {
            if (i < 0 || i >= _rows.Count) return;
            var row = _rows[i];
            if (row == null) return;
            int mi = (i < _views.Count && _views[i] != null) ? _views[i].Meta : -1;
            if (mi >= 0 && !RowAvailable(mi))
            {
                // 缺地图 mod：整行压暗、字变灰，不当选中也不算悬停（cris：不要预选和选择特效）
                var im0 = row.GetComponent<Image>();
                if (im0 != null) im0.color = ColRowMissing;
                var fx0 = row.GetComponent<RowFx>();
                if (fx0 != null) fx0.SetBase(ColRowMissing, ColRowMissing);
                foreach (var t0 in row.GetComponentsInChildren<TextMeshProUGUI>())
                    if (t0 != null) t0.color = new Color(0.45f, 0.46f, 0.47f, 1f);
                return;
            }
            bool picked = _batch && mi >= 0 && mi < _slotOfRow.Count && _selSlots.Contains(_slotOfRow[mi]);
            bool selected = _batch ? picked : i == _sel;
            bool cursor = _batch && i == _sel;
            var baseCol = selected ? ColRowSel : (cursor ? ColRowCursor : ColRow);
            var img = row.GetComponent<Image>();
            if (img != null) img.color = baseCol;
            var fx = row.GetComponent<RowFx>();
            if (fx != null) fx.SetBase(baseCol, Lighten(baseCol, 0.04f));
        }

        /// <summary>第 i 个可见行对应的 _metas 索引。</summary>
        int IndexOfRow(int i)
        {
            if (i < 0 || i >= _views.Count || _views[i] == null) return -1;
            return _views[i].Meta;
        }

        /// <summary>回到列表最顶上（平滑滑动）。</summary>
        void ScrollToTop() { _scrollWant = 0f; _scrollAnim = true; }

        void ScrollTo(int metaIndex)
        {
            if (_rows.Count == 0) return;
            int row = Mathf.Clamp(metaIndex, 0, _rows.Count - 1);
            float viewH = _scroll != null && _scroll.viewport != null ? _scroll.viewport.rect.height : 436f;
            float maxOffset = Mathf.Max(0f, _listContent.sizeDelta.y - viewH);
            float y = TopPad + row * (RowH + RowGap);
            float cur = _listContent.anchoredPosition.y;
            float want = cur;
            if (y < cur) want = y;
            else if (y + RowH > cur + viewH) want = y + RowH - viewH + 4f;
            want = Mathf.Clamp(want, 0f, maxOffset);
            if (Mathf.Abs(want - cur) < 0.5f) { _scrollAnim = false; return; }
            _scrollWant = want;
            _scrollAnim = true;
        }

        void ShowDetail(int idx)
        {
            if (idx < 0 || idx >= _metas.Count)
            {
                _detail.text = "<color=#8A8F94>选中一个存档查看详情</color>";
                _preview.enabled = false;
                if (_thumbText != null) { _thumbText.text = ""; _thumbText.gameObject.SetActive(false); }
                return;
            }
            var m = _metas[idx];
            LoadThumb(idx);
            // 没有可用图就别让 Image 画成一块白：宁可不显示
            if (_preview != null && _preview.sprite == null) _preview.enabled = false;
            _detail.text =
                "<b>" + SaveNaming.FallbackFor(m) + "</b>\n" +
                "存档位  SLOT " + _slotOfRow[idx] + "\n" +
                "关卡    " + (!string.IsNullOrEmpty(m.LevelNo) ? m.LevelNo : (!string.IsNullOrEmpty(m.ChapterName) ? m.ChapterName : "—")) + "\n" +
                "起始    第 " + (m.Day + 1) + " 天  " + TimeText(m.Second) + "\n" +
                "难度    " + SaveNaming.DifficultyText(m.Difficulty) + "\n" +
                "塔 / 敌  " + m.TowerCount + " / " + m.EnemyCount + "\n" +
                "资金    $" + m.Money + "   石 " + m.Rock + "\n" +
                "时间    " + (m.SavedAt ?? "") + "\n" +
                "版本    " + (m.GameVersion ?? "?") + "    " + ((m.Bytes / 1024) + " KB");
            if (_nameField != null && !_nameDirty) _nameField.SetTextWithoutNotify(SaveNaming.FallbackFor(m));
        }

        static string TimeText(float s)
        {
            int total = Mathf.Max(0, Mathf.FloorToInt(s));
            return (total / 60).ToString("00") + ":" + (total % 60).ToString("00");
        }

        void LoadThumb(int idx)
        {
            if (_preview == null) return;
            int slot = idx < _slotOfRow.Count ? _slotOfRow[idx] : -1;
            if (slot < 0) { ShowNameInsteadOfThumb(idx); return; }
            try
            {
                var path = SaveSlot.ThumbPath(slot);
                if (!File.Exists(path)) { ShowNameInsteadOfThumb(idx); return; }
                var bytes = File.ReadAllBytes(path);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!tex.LoadImage(bytes)) { ShowNameInsteadOfThumb(idx); return; }
                if (!ThumbHasContent(tex)) { ShowNameInsteadOfThumb(idx); return; }
                _preview.sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
                _preview.enabled = true;
                if (_thumbText != null) _thumbText.gameObject.SetActive(false);
            }
            catch { ShowNameInsteadOfThumb(idx); }
        }

        /// <summary>
        /// 简易视觉判定：缩略图是不是"空旷/黑幕"。
        /// 做法：缩样到 64x36 灰度，统计平均亮度与亮点占比 —— 黑幕平均极低、空旷（纯色）方差极小，
        /// 两种情况都当作"没有可用画面"，改显示名字。
        /// </summary>
        static bool ThumbHasContent(Texture2D tex)
        {
            try
            {
                int w = Mathf.Min(64, tex.width), h = Mathf.Min(36, tex.height);
                float sum = 0f, sum2 = 0f; int bright = 0, n = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var c = tex.GetPixelBilinear((x + 0.5f) / w, (y + 0.5f) / h);
                        float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                        sum += lum; sum2 += lum * lum;
                        if (lum > 0.45f) bright++;
                        n++;
                    }
                if (n == 0) return false;
                float mean = sum / n;
                float var = Mathf.Max(0f, sum2 / n - mean * mean);
                float brightRatio = (float)bright / n;
                // 实测存档缩略图：正常画面 mean≈0.20~0.45；黑幕 mean<0.05；空旷纯色 var<0.0015
                bool ok = mean > 0.06f && var > 0.0012f && brightRatio > 0.002f;
                ModLog.I("[存档位] 缩略图判定 mean=" + mean.ToString("0.000") + " var=" + var.ToString("0.0000")
                    + " 亮点=" + brightRatio.ToString("0.000") + " ⇒ " + (ok ? "有画面" : "无画面（显示名字）"));
                return ok;
            }
            catch { return true; }
        }

        /// <summary>预览位置改显示存档完整名字：自动换行，超出范围时把最后三个字符换成 ... </summary>
        void ShowNameInsteadOfThumb(int idx)
        {
            _preview.enabled = false;
            if (_thumbText == null) return;
            _thumbText.gameObject.SetActive(true);
            string full = idx >= 0 && idx < _metas.Count ? SaveNaming.FallbackFor(_metas[idx]) : "";
            _thumbText.text = FitWithDots(full, 384f, 150f, _thumbText);
        }

        static string FitWithDots(string text, float w, float h, TMP_Text probe)
        {
            if (string.IsNullOrEmpty(text)) return "";
            probe.text = text;
            if (probe.preferredWidth <= w && probe.preferredHeight <= h) return text;
            for (int keep = text.Length - 1; keep > 3; keep--)
            {
                var cand = text.Substring(0, keep - 3) + "...";
                probe.text = cand;
                if (probe.preferredWidth <= w && probe.preferredHeight <= h) return cand;
            }
            return text.Substring(0, Mathf.Min(3, text.Length)) + "...";
        }

        // ---------------- 排序 / 方向 ----------------
        void CycleSort()
        {
            _sort = (SortMode)(((int)_sort + 1) % 4);
            if (_sortLabel != null) _sortLabel.text = "排序：" + SortName(_sort);
            RefreshList(true);
        }

        static string SortName(SortMode m)
        {
            switch (m)
            {
                case SortMode.Slot: return "编号";
                case SortMode.Level: return "章节-关卡";
                case SortMode.Name: return "关卡名";
                default: return "时间";
            }
        }

        void ToggleOrder()
        {
            _asc = !_asc;
            if (_orderLabel != null) _orderLabel.text = _asc ? "正序 ↓" : "倒序 ↑";
            RefreshList(true);
        }

        // ---------------- 键盘 ----------------
        void Update()
        {
            // 关着也要走 TickWindowFade：它的「没开着」分支负责把透明度钉住并把挡射线关掉。
            if (!IsOpen) { TickWindowFade(); return; }
            if (_pendingSavedSlot >= 0)
            {
                // 新档已经落盘：重扫一遍把这一行加进来，并且选中它（玩家刚存的，就是要看到它）
                int want = _pendingSavedSlot;
                _pendingSavedSlot = -1;
                try
                {
                    Scan();
                    _selSlotWant = want;
                    RefreshList();
                }
                catch (System.Exception e) { ModLog.W("[存档位] 刷新列表失败: " + e.Message); }
            }
            TickSwitch();
            TickDetail();
            TickMissingHover();   // 红字悬停浮窗跟着鼠标
            if (_btnNew != null)
            {
                bool canSave = Hotkey.CanOperate();
                if (_btnNew.interactable != canSave)
                {
                    _btnNew.interactable = canSave;
                    var bg = canSave ? ColPanel : new Color(ColPanel.r * 0.6f, ColPanel.g * 0.6f, ColPanel.b * 0.6f, ColPanel.a);
                    if (_newBg != null) _newBg.color = bg;
                    var hover = _newBg != null ? _newBg.GetComponent<HoverGrow>() : null;
                    if (hover != null) hover.SetBase(bg, Lighten(bg, 0.06f));
                    if (_btnNewLabel != null) _btnNewLabel.color = canSave ? ColText : ColDim;
                }
            }
            try
            {
                // 缺 mod 详情弹窗开着：Esc/返回 关掉，底下的快捷键一律不生效
                if (MissingDetailOpen)
                {
                    if (Input.GetKeyDown(KeyCode.Escape)) { TryCloseMissingDetailByEsc(); return; }
                    return;
                }

                // 确认框优先吃键：N=取消，Y=删除，Esc=取消
                if (_confirm != null && _confirm.activeSelf)
                {
                    if (Input.GetKeyDown(KeyCode.N) || Input.GetKeyDown(KeyCode.Escape)) { HideConfirm(); return; }
                    if (Input.GetKeyDown(KeyCode.Y)) { var a = _confirmYes; HideConfirm(); if (a != null) a(); return; }
                    return;
                }

                // Ins：切换"插入/覆盖"两种输入模式（覆盖时光标变粗、变琥珀色，打字替换光标下的字）
                if (Input.GetKeyDown(KeyCode.Insert)) { SetOverwrite(!_overwrite); return; }

                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    if (_batch) { ToggleBatch(); return; }   // 批量模式里 Esc 先退批量
                    Close();
                    return;
                }

                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    if (_confirm != null && _confirm.activeSelf) return;
                    if (_batch) { int mEnter = MetaOfRow(_sel); if (mEnter >= 0) OnRowDown(mEnter, _sel); }   // 批量：Enter 切换该行选中
                    else EnterSelected();
                    return;
                }

                HandleArrows();

                if (_dragging && !Input.GetMouseButton(0)) _dragging = false;
            }
            catch { }
        }

        /// <summary>
        /// 方向键：按一下移动一格；按住时先等 0.35 秒，再以 60ms 的间隔连续移动。
        /// （原来只有 GetKeyDown，按着不动就只走一格。）
        /// </summary>
        void HandleArrows()
        {
            float now = Time.unscaledTime;
            int dir = 0;
            if (Input.GetKey(KeyCode.DownArrow)) dir = +1;
            else if (Input.GetKey(KeyCode.UpArrow)) dir = -1;

            if (dir == 0) { _heldDir = 0; return; }

            if (Input.GetKeyDown(KeyCode.DownArrow) || Input.GetKeyDown(KeyCode.UpArrow))
            {
                _heldDir = dir;
                Move(dir);
                _nextMoveAt = now + 0.35f;
                return;
            }
            if (_heldDir != dir) { _heldDir = dir; _nextMoveAt = now + 0.35f; return; }
            if (now >= _nextMoveAt) { Move(dir); _nextMoveAt = now + 0.06f; }
        }

        /// <summary>
        /// 每帧收尾再对一次"选中行必须可见"：滚动位置原来只在 Move 里设一次，
        /// 被任何一次重排/重建冲掉之后就再也不跟了（表现为移到边界视窗不动）。
        /// 放在 LateUpdate 里，谁先改了 position 都能被这一步纠正回来。
        /// </summary>
        void LateUpdate()
        {
            if (_shown) { float dtms = Time.unscaledDeltaTime * 1000f; if (dtms > _maxFrameMs) _maxFrameMs = dtms; }
            try { TickWindowFade(); } catch { }
            try { TickScan(); } catch { }        // 窗口没开也要收后台扫描结果，好让第一次 F7 就是完整列表
            if (!IsOpen) return;
            try { TickBuild(); } catch { }
            if (_searchDue > 0f && Time.unscaledTime >= _searchDue) { _searchDue = 0f; RefreshList(true, true); }
            try { ApplyOverwrite(); } catch { }
            for (int i = 0; i < _inputs.Count; i++) { try { TickInputScroll(_inputs[i]); } catch { } }
            try { UpdateFooterHover(); } catch { }
            try { TickFades(); } catch { }
            try { UpdateScrollAnim(); } catch { }
        }

        float _scrollDbgAt, _luAt;
        /// <summary>
        /// 滚动动画：方向键移动时把视图"滑"过去，而不是瞬间跳。
        /// 用户自己滚轮/拖动时立刻放弃动画目标，绝不跟用户抢。
        /// </summary>
        void UpdateScrollAnim()
        {
            if (_listContent == null) return;
            float viewH = _scroll != null && _scroll.viewport != null ? _scroll.viewport.rect.height : 436f;
            float maxOffset = Mathf.Max(0f, _listContent.sizeDelta.y - viewH);
            float cur = _listContent.anchoredPosition.y;

            if (Mathf.Abs(Input.mouseScrollDelta.y) > 0.01f || _dragging)
            {
                _scrollWant = cur;
                _scrollAnim = false;
            }

            if (_scrollAnim)
            {
                float next = Mathf.Lerp(cur, _scrollWant, 1f - Mathf.Exp(-15f * Time.unscaledDeltaTime));
                if (Mathf.Abs(next - _scrollWant) < 0.4f) { next = _scrollWant; _scrollAnim = false; }
                _listContent.anchoredPosition = new Vector2(0f, next);
                cur = next;
            }

            if (cur < 0f || cur > maxOffset)
                _listContent.anchoredPosition = new Vector2(0f, Mathf.Clamp(cur, 0f, maxOffset));
        }

        void EnsureSelectionVisible()
        {
            if (_sel < 0 || _rows.Count == 0 || _listContent == null) return;
            int row = Mathf.Clamp(_sel, 0, _rows.Count - 1);

            float viewH = _scroll != null && _scroll.viewport != null ? _scroll.viewport.rect.height : 436f;
            float contentH = _listContent.sizeDelta.y;
            float maxOffset = Mathf.Max(0f, contentH - viewH);

            // 滚轮是 Unrestricted，可能滚过头；统一夹回合法范围
            float p = _listContent.anchoredPosition.y;
            if (p < 0f || p > maxOffset) _listContent.anchoredPosition = new Vector2(0f, Mathf.Clamp(p, 0f, maxOffset));

            float top = TopPad + row * (RowH + RowGap);
            float bottom = top + RowH;
            float cur = _listContent.anchoredPosition.y;
            float want = cur;
            if (top < cur) want = top;
            else if (bottom > cur + viewH) want = bottom - viewH;
            want = Mathf.Clamp(want, 0f, maxOffset);
            if (Mathf.Abs(want - cur) > 0.5f)
            {
                _listContent.anchoredPosition = new Vector2(0f, want);
            }
        }

        void Move(int dir)
        {
            if (_views.Count == 0) return;
            int next = Mathf.Clamp(_sel + dir, 0, _views.Count - 1);
            if (next == _sel && _sel >= 0) return;
            _sel = next;
            Highlight();
            RequestDetail(SelectedMeta);
            ScrollTo(_sel);
        }

        // ---------------- 动作 ----------------
        void ApplyRename(string value)
        {
            if (!_nameDirty) return;
            _nameDirty = false;
            int mi = SelectedMeta;
            if (mi < 0) return;
            var m = _metas[mi];
            var name = (value ?? "").Trim();
            if (name.Length == 0) { Hint("名字不能为空；已恢复默认名", true); name = SaveNaming.BuildDefault(m); m.CustomName = false; }
            else m.CustomName = true;
            m.Name = name;
            SaveSlot.WriteMeta(_slotOfRow[mi], m);
            RefreshList();
            Hint("已改名：" + name, false);
        }

        void SaveToSelected()
        {
            int slot = SelectedMeta >= 0 ? _slotOfRow[SelectedMeta] : FirstFreeSlot();
            if (slot < 0) { Hint("没有空闲存档位了，先删掉几个再存", true); return; }
            if (!Hotkey.CanOperate()) { Hint("只能在关卡内存档（准备 / 战斗 / 清场）", true); return; }
            if (!Hotkey.SaveCore(slot)) { Hint("存档失败，看 BepInEx 日志", true); return; }
            Hint("已存到 SLOT " + slot, false);
            Scan(); RefreshList();
        }

        /// <summary>「复制存档」：把当前选中的槽位整份复制到一个新的空槽位（存档本体 + 缩略图 + meta）。
        /// 原来这里是"把当前局面另存成新槽位"——F5 现在自己就会进列表，这个键改成复制更顺手。</summary>
        void NewSlotClicked()
        {
            int mi = SelectedMeta;
            if (mi < 0 || mi >= _metas.Count) { Hint("先在左边选中一个存档，再按复制", true); return; }
            int fromSlot = _slotOfRow[mi];
            int slot = FirstFreeSlot();
            if (slot < 0) { Hint("没有空闲存档位了，先删掉几个再复制", true); return; }
            if (!SaveSlot.CopySlot(fromSlot, slot)) { Hint("复制失败，看 BepInEx 日志", true); return; }
            _selSlotWant = slot;
            Hint("已复制 SLOT " + fromSlot + " → SLOT " + slot, false);
            Scan();
            RefreshList();
        }

        static int FirstFreeSlot()
        {
            for (int i = 0; i < 999; i++) if (!SaveSlot.Exists(i)) return i;
            return -1;
        }

        void EnterSelected()
        {
            int mi = SelectedMeta;
            if (mi < 0) { Hint("先选一个存档", true); return; }
            if (!RowAvailable(mi))
            {
                // 缺地图 mod：点也当没点（按钮已置灰，这里再兜一层，避免键盘 Enter 绕过去）
                Hint("这张档需要的地图 mod 没装，读不了", true);
                return;
            }
            SlotLoader.OptForcePrepare = _chkPrepare;
            SlotLoader.OptForcePause = _chkPause || _chkPrepare;
            int slot = _slotOfRow[mi];
            Hint("进入 SLOT " + slot + (_chkPrepare ? "（预备启动）" : _chkPause ? "（暂停启动）" : "") + "…", false);
            Close();
            SlotLoader.Begin(slot);
        }

        // ---------------- 批量选择 ----------------
        void ToggleBatch()
        {
            _batch = !_batch;
            _selSlots.Clear();
            _dragAnchor = -1;
            var bcol = _batch ? ColChipOn : ColPanel;
            if (_chipBatch != null) _chipBatch.color = bcol;
            var bfx = _chipBatch != null ? _chipBatch.GetComponent<HoverGrow>() : null;
            if (bfx != null) bfx.SetBase(bcol, Lighten(bcol, 0.07f));
            var l = _chipBatch != null ? _chipBatch.transform.Find("Label") : null;
            var t = l != null ? l.GetComponent<TextMeshProUGUI>() : null;
            if (t != null) t.color = ColText;   // 激活只是底色亮起来，字不变黑
            if (_btnSave != null) _btnSave.gameObject.SetActive(!_batch);
            if (_btnEnter != null) _btnEnter.gameObject.SetActive(!_batch);
            if (_newBg != null) _newBg.gameObject.SetActive(!_batch);
            RefreshList();
            Hint(_batch ? "批量模式：拖动或 ↑↓+Enter 选择 · Esc 退出批量 · 点「删除」删除所选" : "已退出批量模式", false);
        }

        /// <summary>列出"参与判定"的行：全选用全部存档，过滤全选用当前搜索结果。</summary>
        // ---------------- 排序顺序（六份全部预建，切换时零等待） ----------------
        List<int> SortedOrder(SortMode mode, bool asc)
        {
            int key = (int)mode * 2 + (asc ? 1 : 0);
            List<int> cached;
            if (_orderCache.TryGetValue(key, out cached)) return cached;

            var idx = new List<int>();
            for (int i = 0; i < _metas.Count; i++) idx.Add(i);
            System.Comparison<int> cmp;
            switch (mode)
            {
                case SortMode.Slot: cmp = (a, b) => _slotOfRow[a].CompareTo(_slotOfRow[b]); break;
                case SortMode.Level: cmp = (a, b) => string.CompareOrdinal(Key(_metas[a]), Key(_metas[b])); break;
                case SortMode.Name: cmp = (a, b) => string.CompareOrdinal(SaveNaming.FallbackFor(_metas[a]), SaveNaming.FallbackFor(_metas[b])); break;
                default: cmp = (a, b) => string.CompareOrdinal(_metas[a].SavedAtUtc ?? "", _metas[b].SavedAtUtc ?? ""); break;
            }
            idx.Sort(cmp);
            if (!asc) idx.Reverse();
            _orderCache[key] = idx;
            return idx;
        }

        void PrebuildOrders()
        {
            for (int m = 0; m < 4; m++) { SortedOrder((SortMode)m, true); SortedOrder((SortMode)m, false); }
        }

        List<int> FilteredOrder()
        {
            var order = SortedOrder(_sort, _asc);
            if (string.IsNullOrEmpty(_searchText)) return order;
            var list = new List<int>();
            foreach (var i in order) if (Match(_metas[i])) list.Add(i);
            return list;
        }

        int MetaOfRow(int row) => (row >= 0 && row < _views.Count && _views[row] != null) ? _views[row].Meta : -1;

        /// <summary>这张档要的地图 mod 现在还在不在。
        /// 只看存档自己记下来的来源（.mapmod 文件名）：记了、文件没了 ⇒ 缺；没记（原版档 / 老档）⇒ 一律当可用。
        /// **不再按"关卡组解析不出来"猜**：选关界面里没进过的章节本来就没加载，猜就会把 SC-7 这种原版档标成缺 mod。</summary>
        internal bool RowAvailable(int metaIdx)
        {
            if (metaIdx < 0 || metaIdx >= _metas.Count) return true;
            return ModProblem(_metas[metaIdx]) == null;
        }

        /// <summary>缺地图 mod 的具体原因（带 mod 文件名）；不缺返回 null。</summary>
        internal static string ModProblem(SlotMeta m)
        {
            if (m == null) return null;
            try
            {
                // ① 精确：存档自己记了"这一关是哪张 .mapmod 造的"，那张文件现在不在了
                string why = MapModProbe.MissingReason(m.MapMod);
                if (why != null) return why;
                // ② 兜底（老存档没有来源字段也管用）：拿这台机器上抓到的关卡目录对一遍
                return 地图目录.MissingReason(m);
            }
            catch { return null; }
        }

        internal static bool IsSlotUnavailable(int slot) => _unavailableSlots.Contains(slot);
        internal int SelectedMeta => MetaOfRow(_sel);
        internal int RowOfMeta(int metaIndex)
        {
            for (int i = 0; i < _views.Count; i++) if (_views[i] != null && _views[i].Meta == metaIndex) return i;
            return -1;
        }
        internal void ClearThumbCache() { }

        /// <summary>
        /// 右侧详情平滑切换：先淡出（0.12s）再换内容，然后淡入（0.22s）。
        /// 连点时不会硬切，新的目标从当前透明度接着渐变。
        /// </summary>
        internal void RequestDetail(int metaIndex)
        {
            if (metaIndex < -1 || metaIndex >= _metas.Count) return;
            if (_detailPhase == 0 && metaIndex == _detailShown) return;
            _detailTo = metaIndex;
            if (_detailPhase == 0) { _detailPhase = 1; _detailT = 0f; }
        }

        void SetDetailAlpha(float a)
        {
            if (_detail != null) { var c = _detail.color; c.a = a; _detail.color = c; }
            if (_preview != null) { var c = _preview.color; c.a = a; _preview.color = c; }
            if (_thumbText != null) { var c = _thumbText.color; c.a = a; _thumbText.color = c; }
        }

        void TickDetail()
        {
            if (_detailPhase == 0) return;
            if (_detailPhase == 1)
            {
                _detailT += Time.unscaledDeltaTime / 0.12f;
                SetDetailAlpha(Mathf.Clamp01(1f - _detailT));
                if (_detailT >= 1f)
                {
                    ShowDetail(_detailTo);
                    _detailShown = _detailTo;
                    _detailPhase = 2;
                    _detailT = 0f;
                    SetDetailAlpha(0f);
                }
            }
            else
            {
                _detailT += Time.unscaledDeltaTime / 0.22f;
                SetDetailAlpha(Mathf.Clamp01(_detailT));
                if (_detailT >= 1f) { _detailPhase = 0; SetDetailAlpha(1f); }
            }
        }

        /// <summary>把第 row 行绑到第 metaIndex 个存档上（文字、点击目标一起换）。</summary>
        void BindRowAt(int row, int metaIndex, bool flash)
        {
            if (row < 0 || row >= _views.Count) return;
            var v = _views[row];
            if (v == null || metaIndex < 0 || metaIndex >= _metas.Count) return;
            v.Meta = metaIndex;
            v.Id.text = "SLOT " + _slotOfRow[metaIndex];
            v.Name.text = SaveNaming.FallbackFor(_metas[metaIndex]);
            v.Sub.text = SubLine(_metas[metaIndex]);
            if (v.Drag != null) v.Drag.Meta = metaIndex;
            ApplyRowColors(row);
            if (flash && v.Fx != null) v.Fx.Flash(_switchStagger * 2.1f);
        }

        /// <summary>逐帧推进排序切换动画。</summary>
        void TickSwitch()
        {
            if (_pendingOrder == null) return;
            int bound = 0;
            for (int i = 0; i < _pendingOrder.Count; i++)
            {
                if (_switchBound[i]) { bound++; continue; }
                if (Time.unscaledTime < _switchT0 + _switchDelay[i]) continue;
                BindRowAt(i, _pendingOrder[i], true);
                _switchBound[i] = true;
                bound++;
                if (i == _sel) RequestDetail(MetaOfRow(i));   // 选中那一行换了存档：右侧详情跟着丝滑切换
            }
            _switchDone = bound;
            if (bound >= _pendingOrder.Count)
            {
                _pendingOrder = null;
                _switchDelay = null;
                _switchBound = null;
                Highlight();
                RequestDetail(SelectedMeta);
            }
        }

        List<int> Rows(bool filtered)
        {
            var list = new List<int>();
            for (int i = 0; i < _metas.Count; i++)
            {
                if (filtered && !Match(_metas[i])) continue;
                list.Add(i);
            }
            return list;
        }

        bool AllOn(List<int> rows)
        {
            if (rows.Count == 0) return false;
            foreach (var i in rows) if (!_selSlots.Contains(_slotOfRow[i])) return false;
            return true;
        }

        void ToggleAll()
        {
            var rows = Rows(false);
            if (rows.Count == 0) { RefreshSelection(); return; }   // 过滤后无结果：一个都不勾
            bool on = AllOn(rows);
            foreach (var i in rows) { if (on) _selSlots.Remove(_slotOfRow[i]); else _selSlots.Add(_slotOfRow[i]); }
            if (!_batch) ToggleBatch();
            else RefreshList();
        }

        void ToggleFilteredAll()
        {
            var rows = Rows(true);
            if (rows.Count == 0) { RefreshSelection(); return; }   // 过滤后无结果：不允许勾上
            bool on = AllOn(rows);
            foreach (var i in rows) { if (on) _selSlots.Remove(_slotOfRow[i]); else _selSlots.Add(_slotOfRow[i]); }
            if (!_batch) ToggleBatch();
            else RefreshList();
        }

        /// <summary>把还没播完的逐行替换一次性收尾（点了行、或要按新内容执行时用）。</summary>
        void FlushSwitch()
        {
            if (_pendingOrder == null) return;
            for (int i = 0; i < _pendingOrder.Count; i++)
            {
                if (_switchBound[i]) continue;
                BindRowAt(i, _pendingOrder[i], false);
                _switchBound[i] = true;
            }
            _pendingOrder = null; _switchDelay = null; _switchBound = null;
            _switchDone = _views.Count;
            Highlight();
            RequestDetail(SelectedMeta);
        }

        internal void OnRowDown(int meta, int rowIndex = -1)
        {
            // 行还没换到新存档时被点：先把列表落到最终状态，避免"点的和进去的不是同一个"
            if (_pendingOrder != null)
            {
                FlushSwitch();
                if (rowIndex >= 0 && rowIndex < _views.Count) meta = _views[rowIndex].Meta;
            }
            if (!_batch)
            {
                int row = RowOfMeta(meta);
                if (row >= 0) _sel = row;
                Highlight();
                RequestDetail(meta);
                return;
            }
            int slot = _slotOfRow[meta];
            if (!_selSlots.Add(slot)) _selSlots.Remove(slot);
            _dragAnchor = meta;
            _dragging = true;
            RefreshSelection();
        }

        internal void OnRowEnter(int meta)
        {
            if (!_batch || !_dragging || _dragAnchor < 0) return;
            int a = Mathf.Min(_dragAnchor, meta), b = Mathf.Max(_dragAnchor, meta);
            for (int i = a; i <= b && i < _slotOfRow.Count; i++) _selSlots.Add(_slotOfRow[i]);
            RefreshSelection();
        }

        void RefreshSelection()
        {
            Highlight();
            UpdateBatchText();
            UpdateAllMark();
        }

        void UpdateBatchText()
        {
            if (_batchText == null) return;
            _batchText.gameObject.SetActive(_batch);
            if (_batch)
            {
                _batchText.text = "已选中\n<b>" + _selSlots.Count + "</b> 个存档";
                if (_detail != null) _detail.gameObject.SetActive(false);
                if (_thumbText != null) _thumbText.gameObject.SetActive(false);
                var thumbBg = _preview != null ? _preview.transform.parent.gameObject : null;
                if (thumbBg != null) thumbBg.SetActive(false);
            }
            else
            {
                if (_detail != null) _detail.gameObject.SetActive(true);
                var thumbBg = _preview != null ? _preview.transform.parent.gameObject : null;
                if (thumbBg != null) thumbBg.SetActive(true);
            }
        }

        void UpdateAllMark()
        {
            bool hasSearch = !string.IsNullOrEmpty(_searchText);
            var filtered = Rows(true);
            bool empty = filtered.Count == 0;

            // 过滤后没有结果：两个勾选框都不许亮（勾选状态与颜色都清掉）
            bool allOn = !empty && AllOn(Rows(false));
            bool filterOn = !empty && hasSearch && AllOn(filtered);
            if (empty) { allOn = false; filterOn = false; }

            SetBox(_chkAll, _allMark, allOn);
            SetBox(_chkFilterAll, _filterMark, filterOn);

            // 两个勾选框只在批量模式出现，出现/消失都是淡入淡出（由 TickFades 推进）
        }

        void SetBox(Image box, TextMeshProUGUI mark, bool on)
        {
            ConfigureBox(box, mark, on);
        }

        // ---------------- 删除 ----------------
        void DeleteClicked()
        {
            int count = _batch ? _selSlots.Count : (SelectedMeta >= 0 ? 1 : 0);
            if (count <= 0) { Hint(_batch ? "还没选中任何存档" : "先选一个存档", true); return; }
            string firstName = "";
            try
            {
                if (_batch && _selSlots.Count > 0)
                {
                    foreach (var pair in new List<int>(_selSlots))
                    {
                        int mi = _slotOfRow.IndexOf(pair);
                        if (mi >= 0) { firstName = SaveNaming.FallbackFor(_metas[mi]); break; }
                    }
                }
                else if (SelectedMeta >= 0) firstName = SaveNaming.FallbackFor(_metas[SelectedMeta]);
            }
            catch { }
            ShowConfirm(count, firstName, () =>
            {
                int ok = 0, fail = 0;
                if (_batch)
                {
                    foreach (var slot in new List<int>(_selSlots))
                    {
                        if (SaveSlot.Delete(slot)) ok++; else fail++;
                    }
                    _selSlots.Clear();
                }
                else
                {
                    if (SaveSlot.Delete(_slotOfRow[SelectedMeta < 0 ? 0 : SelectedMeta])) ok++; else fail++;
                }
                _sel = -1;
                // 删完必须重新扫一遍盘：Refresh() 会先用上次扫描的缓存重画，
                // 缓存里还留着刚删掉的那一项，所以列表要等到下次开窗才更新（试玩反馈）。
                _scanCache = null;
                _scanPending = null;
                try { Scan(); } catch (System.Exception e) { ModLog.W("[存档窗口] 删除后重扫失败: " + e.Message); }
                Refresh();
                Hint("已删除 " + ok + " 个存档" + (fail > 0 ? "，" + fail + " 个失败（看日志）" : ""), fail > 0);
            });
        }

        void BuildConfirm(Transform parent)
        {
            _confirm = new GameObject("Confirm", typeof(RectTransform));
            _confirm.transform.SetParent(parent, false);
            var crt = _confirm.GetComponent<RectTransform>();
            crt.anchorMin = Vector2.zero;
            crt.anchorMax = Vector2.one;
            crt.offsetMin = Vector2.zero;
            crt.offsetMax = Vector2.zero;

            var dim = Box("Dim", _confirm.transform, new Color(0f, 0f, 0f, 0.55f), false);
            Stretch(dim.rectTransform);
            var hit = dim.gameObject.AddComponent<Button>();
            hit.transition = Selectable.Transition.None;
            hit.onClick.AddListener(HideConfirm);

            var panel = Box("Panel", _confirm.transform, new Color(0.088f, 0.094f, 0.101f, 0.985f), true);
            Anchor(panel.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(560, 240));

            _confirmText = Label("Text", panel.transform, "", 20, TextAlignmentOptions.Center, ColText);
            _confirmText.enableWordWrapping = true;
            _confirmText.lineSpacing = 10f;
            Anchor(_confirmText.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(500, 110), new Vector2(0, 12), new Vector2(0.5f, 0.5f));

            var cancel = Box("Cancel", panel.transform, ColPanelAlt, true);
            // 两个按钮以面板中心为准左右各占一半：pivot 分别贴右/贴左，间距 20px，整体居中
            Anchor(cancel.rectTransform, new Vector2(0.5f, 0f), new Vector2(200, 48), new Vector2(-10, 28), new Vector2(1f, 0f));
            Image ccRing, ccFill; AddRing(cancel, out ccRing, out ccFill);
            _confirmCancelFx = cancel.gameObject.AddComponent<HoverGrow>();
            _confirmCancelFx.Bind(ccRing, ccFill, ColPanelAlt, Lighten(ColPanelAlt, 0.07f));
            _confirmCancelFx.Scale = 1.045f;

            var cbtn = cancel.gameObject.AddComponent<Button>();
            cbtn.targetGraphic = cancel;
            cbtn.onClick.AddListener(HideConfirm);
            var cl = Label("Label", cancel.transform, "取消", 20, TextAlignmentOptions.Center, ColText);
            Stretch(cl.rectTransform, 6);

            var okBtn = Box("Ok", panel.transform, ColPrimary, true);
            Anchor(okBtn.rectTransform, new Vector2(0.5f, 0f), new Vector2(200, 48), new Vector2(10, 28), new Vector2(0f, 0f));
            Image ooRing, ooFill; AddRing(okBtn, out ooRing, out ooFill);
            _confirmOkFx = okBtn.gameObject.AddComponent<HoverGrow>();
            _confirmOkFx.Bind(ooRing, ooFill, ColPrimary, new Color(1f, 1f, 1f, 1f), new Color(0.10f, 0.11f, 0.12f, 1f));
            if (ooFill != null) ooFill.color = ColPrimary;
            _confirmOkFx.Scale = 1.045f;

            var obtn = okBtn.gameObject.AddComponent<Button>();
            obtn.targetGraphic = okBtn;
            obtn.onClick.AddListener(() => { var a = _confirmYes; HideConfirm(); if (a != null) a(); });
            var ol = Label("Label", okBtn.transform, "删除", 20, TextAlignmentOptions.Center, ColPrimaryText);
            Stretch(ol.rectTransform, 6);

            _confirm.SetActive(false);
        }

        /// <summary>
        /// 确认框文案照搬 Minecraft（Java）删世界那两句：
        ///   你确定要删除这个世界吗？
        ///   '世界名' 将会永久失去!(真的很久!)
        /// 批量时把世界名换成一个概括（'第一个名字' 等 N 个世界）。
        /// </summary>
        static string MinecraftDeleteText(int count, string firstName)
        {
            bool cn = I2.Loc.LocalizationManager.CurrentLanguage != null &&
                      I2.Loc.LocalizationManager.CurrentLanguage.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0;
            string who = string.IsNullOrEmpty(firstName) ? (cn ? "这个世界" : "this world") : firstName;
            if (cn)
            {
                string line1 = count <= 1 ? "你确定要删除这个世界吗？" : "你确定要删除这 " + count + " 个世界吗？";
                string line2 = count <= 1
                    ? "'" + who + "' 将会永久失去!(真的很久!)"
                    : "'" + who + "' 等 " + count + " 个世界将会永久失去!(真的很久!)";
                return line1 + "\n" + line2;
            }
            string l1 = count <= 1 ? "Are you sure you want to delete this world?" : "Are you sure you want to delete these " + count + " worlds?";
            string l2 = count <= 1
                ? "'" + who + "' will be lost forever! (A long time!)"
                : "'" + who + "' and " + (count - 1) + " more will be lost forever! (A long time!)";
            return l1 + "\n" + l2;
        }

        void ShowConfirm(int count, string firstName, Action yes)
        {
            if (_confirm == null) return;
            _confirmYes = yes;
            if (_confirmText != null) _confirmText.text = MinecraftDeleteText(count, firstName);
            _confirm.SetActive(true);
        }

        void HideConfirm()
        {
            if (_confirm != null) _confirm.SetActive(false);
            _confirmYes = null;
        }

        // ---------------- 对外（保持旧接口） ----------------
        public static bool SelectSlot(int slot)
        {
            if (_inst == null) Toggle();
            if (_inst == null) return false;
            _inst.Open();
            _inst.Scan();
            _inst.RefreshList();
            int idx = _inst._slotOfRow.IndexOf(slot);
            if (idx < 0) return false;
            _inst._sel = Mathf.Max(0, _inst.RowOfMeta(idx));
            _inst.Highlight();
            _inst.ShowDetail(idx);
            _inst.ScrollTo(idx);
            return true;
        }

        /// <summary>测试用：直接摆出批量/选中/确认框状态，便于截图审核（不影响正常交互）。</summary>
        public static void SetBatchForTest(bool on)
        {
            if (_inst == null) { Toggle(); }
            if (_inst == null) return;
            _inst.Open();
            if (_inst._batch != on) _inst.ToggleBatch();
        }

        public static void SelectForTest(params int[] slots)
        {
            if (_inst == null) return;
            _inst._selSlots.Clear();
            foreach (var s in slots) _inst._selSlots.Add(s);
            _inst.RefreshSelection();
        }

        /// <summary>测试用：删掉指定槽位（和点「删除」→「是」完全同一条路径），返回删后列表状态。</summary>
        public static string DeleteSlotForTest(int slot)
        {
            if (_inst == null) Toggle();
            if (_inst == null) return "窗口没开";
            _inst.Open();
            _inst._batch = false;
            // 先把列表刷到最新（刚存的档可能还没进缓存），否则找不到行
            _scanCache = null; _inst._scanPending = null;
            try { _inst.Scan(); } catch { }
            _inst.Refresh();
            // 不碰界面选中（_sel 是排序后的行号，反查容易错位，真机上误删过真实存档），
            // 直接做「删除 + 删除回调里那两行重扫重画」，验证列表会不会立刻更新。
            if (!_inst._slotOfRow.Contains(slot)) return "列表里没有 slot " + slot + "（现有行 " + _inst._metas.Count + "）";
            bool del = LevelSaveMod.Core.SaveSlot.Delete(slot);
            _scanCache = null; _inst._scanPending = null;
            try { _inst.Scan(); } catch (System.Exception e) { return "重扫失败 " + e.GetType().Name; }
            _inst.Refresh();
            bool still = _inst._slotOfRow.Contains(slot);
            return "删除=" + del + " 删后行数=" + _inst._metas.Count + " 列表里还有 slot " + slot + "=" + (still ? "是(没刷新)" : "否(已刷新)");
        }

        /// <summary>测试用：点工具栏「删除」（和鼠标点完全同一条路径：单删选中的一行 / 批量删勾选的），会弹确认框。</summary>
        public static void DeleteClickedForTest()
        {
            if (_inst == null) Toggle();
            if (_inst == null) return;
            _inst.Open();
            _inst.DeleteClicked();
        }

        /// <summary>测试用：确认框里按「是」（Update 里 Y 键那条分支），真的执行删除。</summary>
        public static void ConfirmYesForTest()
        {
            if (_inst == null) return;
            var act = _inst._confirmYes;
            _inst.HideConfirm();
            if (act != null) act();
        }

        public static void ConfirmForTest(int count)
        {
            if (_inst == null) return;
            string first = _inst.SelectedMeta >= 0 ? SaveNaming.FallbackFor(_inst._metas[_inst.SelectedMeta]) : "";
            _inst.ShowConfirm(count, first, () => { });
        }

        /// <summary>测试用：强制某个勾选框的悬停态（0=全选 1=过滤后全选 2=暂停启动 3=预备启动）。</summary>
        public static void HoverBoxForTest(int which)
        {
            if (_inst == null) return;
            Image[] boxes = { _inst._chkAll, _inst._chkFilterAll, _inst._pauseBox, _inst._prepareBox };
            for (int i = 0; i < boxes.Length; i++)
            {
                if (boxes[i] == null) continue;
                var fx = boxes[i].GetComponent<HoverGrow>();
                if (fx != null) fx.ForceHover(i == which);
            }
        }

        /// <summary>测试用：切排序（走动画），返回当时的切换进度。</summary>
        public static string SortForTest()
        {
            if (_inst == null) return "窗口没开";
            _inst.CycleSort();
            return _inst.SwitchProgressForTest();
        }

        public static string ProgressForTest()
        {
            if (_inst == null) return "窗口没开";
            return _inst.SwitchProgressForTest();
        }

        public string SwitchProgressForTest()
        {
            string ord = "";
            for (int i = 0; i < Math.Min(_rows.Count, 6); i++)
            {
                var v = _views[i];
                ord += (i == 0 ? "" : " ") + (v != null ? v.Id.text.Replace("SLOT ", "") : "?");
            }
            int unbound = 0;
            if (_pendingOrder != null && _switchBound != null)
                for (int i = 0; i < _switchBound.Length; i++) if (!_switchBound[i]) unbound++;
            return "排序=" + _sort + " 正序=" + _asc + " 进度=" + _switchDone + "/" + (_pendingOrder != null ? _pendingOrder.Count : _views.Count)
                + " 间隔=" + _switchStagger.ToString("0.000") + " 未绑=" + unbound
                + " 选中行=" + _sel + " 选中存档=" + (SelectedMeta >= 0 ? _slotOfRow[SelectedMeta] : -1)
                + " 详情=" + (_detailShown >= 0 && _detailShown < _slotOfRow.Count ? _slotOfRow[_detailShown] : -1)
                + " 阶段=" + _detailPhase + " 前几行=" + ord;
        }

        static string DbgCheck(Image box)
        {
            if (box == null) return "无框";
            var fx = box.GetComponent<CheckFx>();
            if (fx == null) return "无CheckFx";
            var h = fx.Hover;
            return "On=" + fx.On + " k=" + fx._k.ToString("F2")
                + " hoverNull=" + (h == null)
                + " hostNull=" + (h != null && h.Host == null)
                + " base=" + (h != null ? h.Base.ToString("F2") : "-")
                + " settled=" + (h != null ? h.IsSettledForTest.ToString() : "-");
        }

        /// <summary>测试用：打印上一次开窗的分段耗时。</summary>
        public static string TimingForTest()
        {
            return "建界面 " + TBuild + "ms  扫描 " + TScan + "ms  建行 " + TRows + "ms  (刷新合计 " + TRefresh + "ms)  显示 " + TShow + "ms";
        }

        /// <summary>测试用：按一下"回到顶部"。</summary>
        public static void ScrollTopForTest() { if (_inst != null) _inst.ScrollToTop(); }

        /// <summary>测试用：Ins 插入/覆盖模式的模拟打字。返回替换前后的文本与光标。</summary>
        public static string OverwriteForTest(int which, bool on, string text, int caret, string typeChar)
        {
            if (_inst == null) return "窗口没开";
            var f = which == 0 ? _inst._search : _inst._nameField;
            if (f == null) return "没有这个输入框";
            if (text != null) f.SetTextWithoutNotify(text);
            _inst.SetOverwrite(on);
            f.caretPosition = Mathf.Clamp(caret, 0, f.text.Length);
            string before = f.text;
            int cp = f.caretPosition;
            char c = string.IsNullOrEmpty(typeChar) ? 'X' : typeChar[0];
            char res = _inst.ValidateInput(f, f.text, cp, c);
            _inst.ApplyOverwrite();
            return "模式=" + (on ? "覆盖" : "插入") + " 光标宽=" + f.caretWidth
                + " 原文本=" + before + " 打" + c + "后=" + f.text
                + " 光标=" + f.caretPosition + " 校验返回=" + (res == '\0' ? "拒绝(改走替换)" : res.ToString());
        }

        /// <summary>测试用：往输入框里写字并把光标放到末尾，返回文字宽度/可视宽/文字框偏移。</summary>
        public static string InputForTest(int which, string text)
        {
            if (_inst == null) return "窗口没开";
            var f = which == 0 ? _inst._search : _inst._nameField;
            if (f == null) return "没有这个输入框";
            if (text != null) f.text = text;
            f.ActivateInputField();
            f.caretPosition = f.text.Length;
            f.ForceLabelUpdate();
            var txt = f.textComponent;
            return "字长=" + f.text.Length
                + " 文字宽=" + txt.preferredWidth.ToString("0")
                + " 可视宽=" + (f.textViewport != null ? f.textViewport.rect.width.ToString("0") : "无")
                + " 文字框x=" + txt.rectTransform.anchoredPosition.x.ToString("0.0")
                + " 光标位=" + f.caretPosition
                + " 光标x=" + _inst.InputCaretX(f).ToString("0.0")
                + " 目标x=" + _inst.InputScrollTarget(f, txt.rectTransform.anchoredPosition.x).ToString("0.0")
                + " 聚焦=" + f.isFocused;
        }

        /// <summary>测试用：强制顶排第 i 个按钮悬停（0=排序 1=顺序 2=回到顶部），返回三个按钮的 x 坐标。</summary>
        public static string TopHoverForTest(int which)
        {
            if (_inst == null) return "窗口没开";
            var items = _inst._grpTop.Items;
            for (int i = 0; i < items.Count; i++) if (items[i] != null) items[i].ForceHover(i == which);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (var f in items)
            {
                var rt = f != null ? f.transform as RectTransform : null;
                if (rt != null) sb.Append(f.Index + ":x=" + rt.anchoredPosition.x.ToString("0.0") + "→" + f.TargetX.ToString("0.0") + "  ");
            }
            return sb.ToString();
        }

        /// <summary>测试用：点一下"全选"（看勾选态视觉）。</summary>
        public static void ToggleAllForTest() { if (_inst != null) _inst.ToggleAll(); }

        /// <summary>测试用：按「进入存档」。</summary>
        public static void EnterForTest() { if (_inst != null) _inst.EnterSelected(); }

        /// <summary>测试用：缺地图 mod 那一整套 UI 到底生效了没（红字提示 / 进入存档按钮变灰不可点 / 悬停特效关掉 / 该槽被判不可读）。</summary>
        public static string MissingUiForTest()
        {
            if (_inst == null) return "窗口没开";
            var i = _inst;
            int mi = i.SelectedMeta;
            int slot = (mi >= 0 && mi < i._slotOfRow.Count) ? i._slotOfRow[mi] : -1;
            bool avail = i.RowAvailable(mi);
            string tip = "无控件";
            if (i._missChip != null)
                tip = i._missChip.activeSelf ? "显「" + (i._missingTip != null ? i._missingTip.text : "") + "」" : "隐";
            string overlap = "没检查";
            if (i._missChip != null && i._missChip.activeSelf && i._missingTip != null)
            {
                // 压字检查：红字矩形和同层其它可见元素有没有相交（cris 报过两次排版叠字，这里直接量）
                try
                {
                    var trt = i._missingTip.rectTransform;
                    var tcs = new Vector3[4]; trt.GetWorldCorners(tcs);
                    float x0 = tcs[0].x, y0 = tcs[0].y, x1 = tcs[2].x, y1 = tcs[2].y;
                    var hits = new List<string>();
                    var parent = trt.parent;
                    for (int k = 0; k < parent.childCount; k++)
                    {
                        var ch = parent.GetChild(k);
                        if (ch == trt || !ch.gameObject.activeInHierarchy) continue;
                        if (ch.name == "Ring" || ch.name == "Fill") continue;   // 红字自己的描边/底板，本来就会重叠
                        var rt2 = ch as RectTransform;
                        if (rt2 == null) continue;
                        var c2 = new Vector3[4]; rt2.GetWorldCorners(c2);
                        if (c2[2].x <= x0 || c2[0].x >= x1 || c2[2].y <= y0 || c2[0].y >= y1) continue;
                        hits.Add(ch.name);
                    }
                    overlap = hits.Count == 0 ? "无重叠" : ("压到 " + string.Join(",", hits.ToArray()));
                }
                catch (System.Exception e2) { overlap = "检查失败 " + e2.Message; }
            }
            string btn = "无按钮";
            if (i._btnEnter != null)
            {
                var img = i._btnEnter.GetComponent<Image>();
                var t = i._btnEnter.GetComponentInChildren<TextMeshProUGUI>();
                var fx = i._btnEnter.GetComponent<HoverGrow>();
                btn = "可点=" + (i._btnEnter.interactable ? "是" : "否")
                    + " 底色=" + (img != null ? img.color.ToString("F2") : "无")
                    + " 字色=" + (t != null ? t.color.ToString("F2") : "无")
                    + " 悬停特效=" + (fx == null ? "无" : (fx.enabled ? "开" : "关"));
            }
            return "选中行=" + i._sel + " meta=" + mi + " 槽位=" + slot
                + " 可读=" + (avail ? "是" : "否（缺地图mod）")
                + " 全局缺档数=" + _unavailableSlots.Count
                + " 悬停行=" + i._hoverRow
                + " | 红字=" + tip
                + " 压字=" + overlap
                + " | 进入存档键:" + btn
                + " | F9槽位=" + Hotkey.Slot
                + " 该槽不可读=" + (slot >= 0 && IsSlotUnavailable(slot) ? "是" : "否")
                + " LoadCore会放行=" + (Hotkey.Slot >= 0 && IsSlotUnavailable(Hotkey.Slot) ? "否" : "是");
        }

        /// <summary>测试用：强制「写入存档」组第 which 个按钮悬停（-1 全部取消），返回两按钮的 x 与目标 x。</summary>
        public static string WriteHoverForTest(int which)
        {
            if (_inst == null) return "窗口没开";
            var items = _inst._grpWrite.Items;
            for (int i = 0; i < items.Count; i++) if (items[i] != null) items[i].ForceHover(i == which);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (var f in items)
            {
                var rt = f != null ? f.transform as RectTransform : null;
                if (rt != null) sb.Append(f.Index + ":x=" + rt.anchoredPosition.x.ToString("0.0") + "→" + f.TargetX.ToString("0.0") + "  ");
            }
            if (_inst._readOpts != null) sb.Append("| 读取方式x=" + _inst._readOpts.anchoredPosition.x.ToString("0.0"));
            return sb.ToString();
        }

        /// <summary>测试用：把列表当前的行（槽位号 + 名字）串出来，验证"存完自己出现在列表里"。</summary>
        public static string RowsForTest()
        {
            if (_inst == null) return "窗口没开";
            var i = _inst;
            var sb = new System.Text.StringBuilder();
            int selSlot = (i._sel >= 0 && i._sel < i._views.Count && i._views[i._sel] != null
                && i._views[i._sel].Meta >= 0 && i._views[i._sel].Meta < i._slotOfRow.Count) ? i._slotOfRow[i._views[i._sel].Meta] : -1;
            sb.Append("行数=" + i._metas.Count + " 选中=" + i._sel + " 选中槽位=" + selSlot + " 视图=" + i._views.Count);
            int startAt = System.Math.Max(0, i._views.Count - 6);
            for (int k = startAt; k < i._views.Count && k < 400; k++)
            {
                var v = i._views[k];
                if (v == null || v.Meta < 0 || v.Meta >= i._metas.Count) continue;
                sb.Append(" | #" + k + " slot" + i._slotOfRow[v.Meta] + ":" + i._metas[v.Meta].DisplayName);
            }
            return sb.ToString();
        }

        /// <summary>测试用：按标题栏「复制存档」，顺便把按钮的屏幕框报出来（不走鼠标）。</summary>
        public static string NewSlotForTest()
        {
            if (_inst == null) return "窗口没开";
            _inst.NewSlotClicked();
            var b = _inst._btnNew;
            var rt = b != null ? b.transform as RectTransform : null;
            string box = "无";
            if (rt != null)
            {
                var c = new Vector3[4];
                rt.GetWorldCorners(c);
                box = "框(" + c[0].x.ToString("0") + "," + c[0].y.ToString("0") + ")-(" + c[2].x.ToString("0") + "," + c[2].y.ToString("0") + ") 可点=" + b.interactable;
            }
            return "复制存档按钮 " + box + " 选中行=" + _inst._sel;
        }

        /// <summary>测试用：把窗口内部状态串出来（批量/勾选框淡入淡出/滚动动画）。</summary>
        public static string UiStateForTest()
        {
            if (_inst == null) return "窗口没开";
            var i = _inst;
            return "显隐=" + (i._shown ? "显" : "隐")
                + " 透明度=" + (i._cgRoot != null ? i._cgRoot.alpha.ToString("0.00") : "无")
                + " 开窗后最大帧=" + i._maxFrameMs.ToString("0.0") + "ms 行建到=" + i._views.Count
                + " 批量=" + i._batch
                + " 全选CG=" + (i._cgAllBox != null ? i._cgAllBox.alpha.ToString("0.00") + (i._cgAllBox.gameObject.activeSelf ? "/显" : "/隐") : "无")
                + " 过滤CG=" + (i._cgFilterBox != null ? i._cgFilterBox.alpha.ToString("0.00") + (i._cgFilterBox.gameObject.activeSelf ? "/显" : "/隐") : "无")
                + " 存档键=" + (i._btnSave != null ? (i._btnSave.gameObject.activeSelf ? "显" : "隐") : "无")
                + " 顶部键CG=" + (i._cgTopBtn != null ? i._cgTopBtn.alpha.ToString("0.00") : "无")
                + " 滚动=" + i._listContent.anchoredPosition.y.ToString("0.0") + "→" + i._scrollWant.ToString("0.0") + (i._scrollAnim ? " 动画中" : " 停")
                + " 选中行=" + i._sel
                + " | 全选框色=" + (i._chkAll != null ? i._chkAll.color.ToString("F2") : "无")
                + " 勾alpha=" + (i._allMark != null ? i._allMark.color.a.ToString("F2") + (i._allMark.gameObject.activeSelf ? "/显" : "/隐") : "无")
                + " CheckFx=" + (i._chkAll != null && i._chkAll.GetComponent<CheckFx>() != null ? "有" : "无")
                + " Hover=" + (i._chkAll != null && i._chkAll.GetComponent<HoverGrow>() != null ? "有" : "无")
                + " | fx:" + DbgCheck(i._chkAll);
        }

        /// <summary>测试用：强制底部第 i 个按钮悬停（0=删除 1=存档到此位 2=进入存档），返回三个按钮的 x 坐标。</summary>
        public static string FooterHoverForTest(int which)
        {
            if (_inst == null) return "窗口没开";
            var items = _inst._grpBottom.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var f = items[i];
                if (f != null) f.ForceHover(i == which);
            }
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (var f in items)
            {
                var rt = f != null ? f.transform as RectTransform : null;
                if (rt != null) sb.Append(f.Index + ":x=" + rt.anchoredPosition.x.ToString("0.0") + "→" + f.TargetX.ToString("0.0") + "  ");
            }
            return sb.ToString();
        }

        /// <summary>测试用：模拟鼠标悬停在搜索框上（看预选描边）。</summary>
        public static void HoverSearchForTest(bool on)
        {
            if (_inst == null || _inst._search == null) return;
            var ff = _inst._search.GetComponent<FieldFocus>();
            if (ff != null) ff.ForceHoverForTest(on);
        }

        /// <summary>测试用：模拟按方向键（dir=+1 下 / -1 上），返回状态串。</summary>
        public static string ArrowForTest(int dir, int times)
        {
            if (_inst == null) return "窗口没开";
            for (int i = 0; i < Mathf.Max(0, times); i++) _inst.Move(dir);
            return _inst.ScrollStateForTest();
        }

        public string ScrollStateForTest()
        {
            string mask = "";
            for (int i = 0; i < _rows.Count; i++) { var fx = _rows[i] != null ? _rows[i].GetComponent<RowFx>() : null; if (fx != null) mask += (i == 0 ? "" : " ") + (i == _sel ? "[" + i + "]" : i.ToString()); }
            return "sel=" + _sel + " contentY=" + _listContent.anchoredPosition.y.ToString("0.0")
                + " contentH=" + _listContent.sizeDelta.y.ToString("0.0")
                + " 行数=" + _rows.Count + " 首行worldY=" + (_rows.Count > 0 && _rows[0] != null ? _rows[0].transform.position.y.ToString("0.0") : "无")
                + " 光标行=" + mask;
        }

        /// <summary>测试用：强制确认框按钮的悬停态（which: 0=取消 1=删除 其它=都取消）。</summary>
        public static void HoverConfirmForTest(int which)
        {
            if (_inst == null) return;
            if (_inst._confirmCancelFx != null) _inst._confirmCancelFx.ForceHover(which == 0);
            if (_inst._confirmOkFx != null) _inst._confirmOkFx.ForceHover(which == 1);
        }

        /// <summary>测试用：把第 i 个可见行置为悬停态，看放大/高光/让位效果。</summary>
        public static void HoverRowForTest(int row)
        {
            if (_inst == null) return;
            for (int i = 0; i < _inst._rows.Count; i++)
            {
                var fx = _inst._rows[i] != null ? _inst._rows[i].GetComponent<RowFx>() : null;
                if (fx != null) fx.ForceHover(i == row);
            }
            _inst.SetHoverRow(row >= 0 && row < _inst._rows.Count ? row : -1);
        }

        /// <summary>测试用：把搜索框设成指定文本（看"过滤后全选"的显隐与勾选判定）。</summary>
        public static void SetSearchForTest(string text)
        {
            if (_inst == null) Toggle();
            if (_inst == null) return;
            _inst.Open();
            _inst._searchText = text ?? "";
            // 和真实打字走同一条路：文本变化 → 防抖 → 刷新
            if (_inst._search != null) _inst._search.text = _inst._searchText;
            else _inst._searchDue = Time.unscaledTime;
        }

        /// <summary>测试用：单选某个存档位（正常模式）。</summary>
        public static bool SelectSingleForTest(int slot)
        {
            if (_inst == null) Toggle();
            if (_inst == null) return false;
            _inst.Open();
            _inst.Scan();
            _inst.RefreshList();
            int idx = _inst._slotOfRow.IndexOf(slot);
            if (idx < 0) return false;
            _inst._sel = Mathf.Max(0, _inst.RowOfMeta(idx));
            _inst.Highlight();
            _inst.ShowDetail(idx);
            return true;
        }

        public static bool SaveSelected() => _inst != null && SaveSlotExists();
        static bool SaveSlotExists() { return true; }

        public static ReadResult ReadSelected()
        {
            if (_inst == null || !IsOpen) return ReadResult.None;
            if (_inst.SelectedMeta < 0) return ReadResult.Failed;
            SlotLoader.OptForcePrepare = _inst._chkPrepare;
            SlotLoader.OptForcePause = _inst._chkPause || _inst._chkPrepare;
            int slot = _inst._slotOfRow[_inst.SelectedMeta];
            _inst.Close();
            return SlotLoader.Begin(slot) ? ReadResult.Started : ReadResult.Failed;
        }

        public static List<string> RowWidthReport()
        {
            var list = new List<string>();
            if (_inst == null) return list;
            for (int i = 0; i < _inst._rows.Count; i++)
            {
                var nm = _inst._rows[i] != null ? _inst._rows[i].transform.Find("Name") : null;
                var t = nm != null ? nm.GetComponent<TextMeshProUGUI>() : null;
                list.Add("row" + i + " 文字宽=" + (t != null ? t.preferredWidth.ToString("0.0") : "?") + " 框宽=" + (_inst._rows[i] != null ? _inst._rows[i].GetComponent<RectTransform>().rect.width.ToString("0.0") : "?"));
            }
            return list;
        }

    /// <summary>
    /// 悬停动画：整体等比放大 + 内部浮现白色描边环 + 底色略微提亮，移开时全部按指数插值褪回。
    /// 描边环的实现：一张白色圆角图铺满，再用一张底色圆角图向内收 2px 盖住中间，
    /// 于是白边只会出现在原始尺寸的内侧 2px，形状仍是原来的圆角矩形。
    /// </summary>
    internal class HoverGrow : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Image Ring;
        public Image Fill;
        public Color Base = Color.gray;
        public Color BaseHover = Color.gray;
        public Image Host;   // 描边所属的宿主（没有盖板时，底色由它来渐变）
        public Color RingColor = Color.white;
        public Color FlashColor = new Color(0.30f, 0.32f, 0.345f, 1f);   // 排序切换时那一行闪的底色   // 浅底按钮要传深色环，否则白环在白底上完全看不见
        public float Scale = 1.05f;
        RectTransform _rt;
        float _t;
        protected bool Hovered;

        void Awake() { _rt = transform as RectTransform; }

        public void Bind(Image ring, Image fill, Color baseCol, Color hoverCol, Color? ringColor = null)
        {
            Ring = ring; Fill = fill; Base = baseCol; BaseHover = hoverCol; _settled = false;
            Host = ring != null && ring.transform.parent != null ? ring.transform.parent.GetComponent<Image>() : null;
            if (ringColor.HasValue) RingColor = ringColor.Value;
            if (Fill != null) Fill.color = baseCol;
            if (Ring != null) { var c = Ring.color; c.a = 0f; Ring.color = c; }
        }

        /// <summary>状态（选中/光标）变化时更新底色；悬停中的亮度由动画自己插值。</summary>
        public void SetBase(Color baseCol, Color hoverCol)
        {
            if (baseCol == Base && hoverCol == BaseHover) return;
            Base = baseCol; BaseHover = hoverCol;
            _settled = false;   // 底色变了要重新画一帧，否则"静置跳过"会让颜色停在旧值
        }

        public virtual void OnPointerEnter(PointerEventData e) { Hovered = true; }
        public virtual void OnPointerExit(PointerEventData e) { Hovered = false; }
        public bool IsHovered => Hovered;

        float _flashStart, _flashDur = -1f;
        /// <summary>让这一格短暂亮一下（排序切换时用来表示"这一行刚换成新存档"）。</summary>
        public void Flash(float seconds) { _flashStart = Time.unscaledTime; _flashDur = Mathf.Max(0.01f, seconds); }

        /// <summary>闪光强度：正弦包络，0→1→0，所以亮起和暗下去都是缓动的。</summary>
        float FlashLevel()
        {
            if (_flashDur <= 0f) return 0f;
            float e = (Time.unscaledTime - _flashStart) / _flashDur;
            if (e >= 1f) return 0f;
            return Mathf.Sin(Mathf.Clamp01(e) * Mathf.PI);
        }
        public void ForceHover(bool on) { Hovered = on; }

        protected bool _settled;   // 已经停在终态：不再每帧写颜色/缩放（168 行的列表靠这个保帧率）
        internal bool IsSettledForTest => _settled;

        protected virtual void Update()
        {
            float dt = Time.unscaledDeltaTime;
            float target = Hovered ? 1f : 0f;
            if (_settled && Mathf.Approximately(_t, target) && FlashLevel() <= 0f) return;
            _t = Mathf.Lerp(_t, target, 1f - Mathf.Exp(-13f * dt));
            if (Mathf.Abs(_t - target) < 0.004f) _t = target;
            float fl = FlashLevel();
            if (Ring != null) { var c = RingColor; c.a = Mathf.Max(_t * 0.92f, fl * 0.85f); Ring.color = c; }
            var fillColor = Color.Lerp(Base, BaseHover, _t);
            if (fl > 0f) fillColor = Color.Lerp(fillColor, FlashColor, fl * 0.95f);
            if (Fill != null) Fill.color = fillColor;
            else if (Host != null) Host.color = fillColor;
            if (_rt != null) { float sc = Mathf.Lerp(1f, Scale, _t); _rt.localScale = new Vector3(sc, sc, 1f); }
            _settled = Mathf.Approximately(_t, target) && fl <= 0f;
        }
    }

    /// <summary>勾选框：勾选/取消的底色与勾号做透明度缓动，而不是瞬间切换。</summary>
    internal class CheckFx : MonoBehaviour
    {
        public Image Box;
        public TextMeshProUGUI Mark;
        public HoverGrow Hover;
        public bool On;
        internal float _k;

        void Update()
        {
            _k = Mathf.Lerp(_k, On ? 1f : 0f, 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime));
            if (Mathf.Abs(_k - (On ? 1f : 0f)) < 0.005f) _k = On ? 1f : 0f;
            var baseCol = Color.Lerp(new Color(0.18f, 0.19f, 0.20f, 1f), new Color(0.90f, 0.91f, 0.92f, 1f), _k);
            if (Hover != null)
            {
                bool light = baseCol.r > 0.7f;
                Hover.SetBase(baseCol, SlotWindow.Lighten(baseCol, 0.12f));
                Hover.RingColor = light ? new Color(0.10f, 0.11f, 0.12f, 1f) : Color.white;
            }
            else if (Box != null) Box.color = baseCol;
            if (Mark != null)
            {
                // 勾号颜色跟着底色走：深底上是浅勾、浅底上是深勾，过渡中途也始终看得见
                var mc = Color.Lerp(new Color(0.92f, 0.93f, 0.94f, 1f), new Color(0.07f, 0.075f, 0.08f, 1f), _k);
                mc.a = _k;
                Mark.color = mc;
                bool act = _k > 0.01f;
                if (Mark.gameObject.activeSelf != act) Mark.gameObject.SetActive(act);
            }
        }
    }

    /// <summary>一排按钮的悬停让位：被悬停的放大，左右邻居各让开"多出来的半宽"，间距保持不变。</summary>
    internal class BtnGroup
    {
        public readonly List<BtnFx> Items = new List<BtnFx>();
        int _hover = -1;

        public void UpdateHover()
        {
            int hv = -1;
            for (int i = 0; i < Items.Count; i++)
                if (Items[i] != null && Items[i].IsHovered) hv = i;
            if (hv == _hover) return;
            _hover = hv;
            Apply();
        }

        public void Apply()
        {
            float half = 0f;
            if (_hover >= 0 && _hover < Items.Count)
            {
                var h = Items[_hover];
                var hrt = h != null ? h.transform as RectTransform : null;
                if (hrt != null) half = hrt.sizeDelta.x * (h.Scale - 1f) * 0.5f;
            }
            for (int i = 0; i < Items.Count; i++)
            {
                var f = Items[i];
                if (f == null) continue;
                float dx = 0f;
                if (_hover >= 0)
                {
                    if (i < _hover) dx = -half;
                    else if (i > _hover) dx = half;
                }
                f.TargetX = f.BaseX + dx;
            }
        }
    }

    /// <summary>一排按钮里的一个按钮：悬停放大 + 左右让位，位移用缓动。</summary>
    internal class BtnFx : HoverGrow
    {
        public SlotWindow Window;
        public BtnGroup Group;
        public int Index;
        public float BaseX, TargetX;

        protected override void Update()
        {
            base.Update();
            var rt = transform as RectTransform;
            if (rt == null) return;
            var p = rt.anchoredPosition;
            if (Mathf.Abs(p.x - TargetX) > 0.05f)
            {
                p.x = Mathf.Lerp(p.x, TargetX, 1f - Mathf.Exp(-18f * Time.unscaledDeltaTime));
                rt.anchoredPosition = p;
            }
        }
    }

    /// <summary>输入框聚焦效果：描边淡入淡出，占位文字在聚焦时也亮一点。</summary>
    internal class FieldFocus : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Image Ring;
        public TMP_InputField Field;
        public TextMeshProUGUI Placeholder;
        float _t;
        bool _hover;

        // 预选特效跟"鼠标悬停"走（之前错挂到聚焦上了）
        public void OnPointerEnter(PointerEventData e) { _hover = true; }
        public void OnPointerExit(PointerEventData e) { _hover = false; }
        public void ForceHoverForTest(bool on) { _hover = on; }

        void Update()
        {
            if (Ring == null) return;
            bool on = _hover;
            _t = Mathf.Lerp(_t, on ? 1f : 0f, 1f - Mathf.Exp(-14f * Time.unscaledDeltaTime));
            var c = Ring.color;
            c.a = _t * 0.95f;
            Ring.color = c;
            if (Placeholder != null) Placeholder.color = Color.Lerp(new Color(0.56f, 0.59f, 0.62f), new Color(0.80f, 0.83f, 0.86f), _t * 0.8f);
        }
    }

    /// <summary>一行存档卡的数据绑定：换排序时不重建行，只把这一行重新绑到另一个存档上。</summary>
    internal class RowView : MonoBehaviour
    {
        public SlotWindow Window;
        public Image Bg;
        public TextMeshProUGUI Id, Name, Sub;
        public RowDrag Drag;
        public RowFx Fx;
        public int Meta = -1;
    }

    /// <summary>存档卡：悬停放大 + 高光，并且推动其它卡让出位置（保持原间距）。</summary>
    internal class RowFx : HoverGrow
    {
        public SlotWindow Window;
        public int Row;
        public float TargetY;
        public float TargetScale = 1f;
        float _y;

        public override void OnPointerEnter(PointerEventData e)
        {
            base.OnPointerEnter(e);
            if (Window != null) Window.SetHoverRow(Row);
        }

        public override void OnPointerExit(PointerEventData e)
        {
            base.OnPointerExit(e);
            if (Window != null) Window.SetHoverRow(-1);
        }

        protected override void Update()
        {
            base.Update();
            var rt = transform as RectTransform;
            if (rt == null) return;
            float dt = Time.unscaledDeltaTime;
            _y = Mathf.Lerp(_y, TargetY, 1f - Mathf.Exp(-16f * dt));
            var p = rt.anchoredPosition;
            rt.anchoredPosition = new Vector2(p.x, _y);
            float baseH = rt.sizeDelta.y;
            float wantH = baseH;
            // 挂在窗口上的行高由窗口给，缩放靠 localScale，这里不动 sizeDelta
            if (Mathf.Abs(wantH - baseH) > 0.01f) rt.sizeDelta = new Vector2(rt.sizeDelta.x, wantH);
        }
    }

    /// <summary>行上的指针事件：按下选中/切换，拖过其它行时连续选中（批量模式）。</summary>
    internal class RowDrag : MonoBehaviour, IPointerDownHandler, IPointerEnterHandler
    {
        public SlotWindow Window;
        public int Meta;
        public int Row = -1;
        public void OnPointerDown(PointerEventData e) { if (Window != null) Window.OnRowDown(Meta, Row); }
        public void OnPointerEnter(PointerEventData e) { if (Window != null) Window.OnRowEnter(Meta); }
    }
    }
}
