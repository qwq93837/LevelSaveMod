using System;
using System.Collections.Generic;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 单个界面元素的状态。用"层级路径"定位，而不是引用 —— 重新读档后对象换了，
    /// 路径还能把同名同位置的那个找回来。
    /// </summary>
    [Serializable]
    public class UISnap
    {
        public string Path;
        public string Kind;          // TMP / Text / CG / Image
        public bool GoActive;
        public bool Enabled;
        public string Text;
        public float R, G, B, A;
        public float ScaleX, ScaleY, ScaleZ;
        public float AnchX, AnchY;
        public float CgAlpha = 1f;
        public bool CgInteractable = true;
        public bool CgBlocks = true;

        /// <summary>
        /// 图形元素的精灵（塔图标 / 边框图标 / 血条填充都在这里）。
        /// 旧档没有这两个字段 ⇒ null，恢复时跳过，行为与以前一致。
        /// </summary>
        public string SpriteName;
        public string SpriteTex;
        /// <summary>-1 = 旧档没记（不覆盖 Image.type / fillAmount）。</summary>
        public int ImgType = -1;
        public float Fill = 1f;
    }

    /// <summary>
    /// 关卡内界面状态的通用快照：文本（字幕/横幅/数字）、图形（图标/边框/血条）、
    /// 可见性、颜色透明度、缩放位置、CanvasGroup。
    /// 不针对某个具体 UI 类硬编码 —— 战斗场景里所有文本、图形与 CanvasGroup 都拍，
    /// 这样"字幕播到一半存档"也能近似还原。
    /// </summary>
    public static class UISnapshot
    {
        internal static int MaxItems = 1200;
        static bool _loggedItems;
        /// <summary>本次采集有没有撞到 MaxItems/MaxNodes 被截断。截断的存档不许拿它去关别人显隐。</summary>
        internal static bool LastTruncated;

        /// <summary>精确路径：名字 + 兄弟序号。同一父节点下的增删会让序号漂移，所以还要有宽松匹配。</summary>
        static string PathOf(Transform t)
        {
            var parts = new List<string>(8);
            while (t != null)
            {
                parts.Add(t.name + "#" + t.GetSiblingIndex());
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        /// <summary>宽松路径：只用名字。读档时层级被重建/重排后，靠它把元素认回来。</summary>
        static string LooseOf(Transform t)
        {
            var parts = new List<string>(8);
            while (t != null)
            {
                parts.Add(t.name);
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        /// <summary>把存档里的精确路径剥成宽松路径（去掉 #序号）。</summary>
        static string StripIndex(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                int h = parts[i].LastIndexOf('#');
                if (h > 0) parts[i] = parts[i].Substring(0, h);
            }
            return string.Join("/", parts);
        }

        /// <summary>
        /// 只排除"没有所属场景"的对象（那是磁盘上的 prefab/SO 资源）。
        /// 不能只认当前活动场景 —— 战斗 UI 通常挂在另一个附加场景里，
        /// 按活动场景过滤会把整屏 UI 全部漏掉（实测捕获到 0 个）。
        /// </summary>
        /// <summary>
        /// 判断某个节点是否属于"标题字幕 / 描述字幕"那两棵常驻树。
        ///
        /// DamageNumberManager 的 CreateTitleText 不是每次都新建对象，它是给常驻的
        /// titleFadeText（FadeText 组件）调 AddFade —— 也就是说天气播报"阴天 / 资源枯竭"
        /// 一直是场景里那几个 TMP 在换字。
        ///
        /// 于是 UI 快照会把正在播的那行字（含 GoActive）一并存下来，读档时再把它写回去、
        /// 重新 SetActive(true) —— 看起来就像"读档后又播了一次天气"。
        /// 拦 CreateTitleText 是没用的，因为这次压根没人调它，是我们自己把它还原出来的。
        /// 所以这两棵树既不进快照，也不参与还原。
        /// </summary>
        static bool InBroadcastTree(Transform t)
        {
            if (t == null) return false;
            var dnm = Singleton<DamageNumberManager>.Instance;
            if (dnm == null) return false;
            var a = dnm.titleFadeText != null ? dnm.titleFadeText.transform : null;
            var b = dnm.describeFadeText != null ? dnm.describeFadeText.transform : null;
            for (var p = t; p != null; p = p.parent)
                if (p == a || p == b) return true;
            return false;
        }

        static bool InActiveScene(GameObject go)
        {
            if (go == null) return false;
            return go.scene.IsValid();
        }

        /// <summary>
        /// 面板级可见性：只记"有没有图形组件"会漏掉纯容器（灰白里程的图鉴就是
        /// DescribePanel 这个容器本身，没有任何 Image/TMP），于是存档时它是开着的，
        /// 读档后却回不来。这里把所有 Canvas 下的 RectTransform 的 activeSelf 全记一遍。
        /// </summary>
        [Serializable]
        public class UiNode
        {
            public string Path;
            public bool Active;
            /// <summary>
            /// 位置与缩放。建造栏这类面板不是 SetActive 开关的，而是被
            /// PreparePanelController.MoveOutButtons() 滑到屏幕外 —— 只还原激活状态它永远回不来。
            /// </summary>
            public bool HasTf;
            public float PosX, PosY, ScaleX = 1f, ScaleY = 1f;
        }

        internal static int MaxNodes = 3000;
        static bool _loggedNodes;

        /// <summary>
        /// 悬停提示（DescribePanel）是"鼠标此刻指着谁"的瞬时状态，不是存档状态。
        /// 存档时它开着，读档后 useDescribePanel 是 false ⇒ Update 里"还指不指着"那段根本不跑，
        /// 于是它一直僵在屏幕中间（cris 遇到一次：中间挂着「水晶矿 / 以一倍速进行游戏」）。
        /// 所以这棵子树既不记也不还原，并在读档末尾强制收起来。
        /// </summary>
        internal static Transform DescribeRoot()
        {
            try
            {
                var ui = Singleton<UIManager>.Instance;
                var dpc = ui != null ? ui.describePanelController : null;
                if (dpc == null) return null;
                var go = dpc.describePanel;
                return go != null ? go.transform : null;
            }
            catch { return null; }
        }

        static bool UnderDescribe(Transform t)
        {
            var root = DescribeRoot();
            if (root == null) return false;
            for (var p = t; p != null; p = p.parent) if (p == root) return true;
            return false;
        }

        internal static void HideDescribe(string why)
        {
            try
            {
                var ui = Singleton<UIManager>.Instance;
                var dpc = ui != null ? ui.describePanelController : null;
                if (dpc == null) return;
                bool wasVisible = dpc.describePanel != null && dpc.describePanel.activeSelf;
                if (dpc.describePanel != null) dpc.describePanel.SetActive(false);
                try
                {
                    var f = HarmonyLib.AccessTools.Field(typeof(DescribePanelController), "useDescribePanel");
                    if (f != null) f.SetValue(dpc, false);
                }
                catch { }
                if (wasVisible) ModLog.I("[读档] 收起悬停提示（" + why + "）");
            }
            catch { }
        }

        public static List<UiNode> CaptureNodes()
        {
            var list = new List<UiNode>();
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                CollectNodes(c.transform, list);
                if (list.Count >= MaxNodes)
                {
                    if (!_loggedNodes) { _loggedNodes = true; ModLog.I("[界面快照] 节点数到达上限 " + MaxNodes + "（配置 Advanced/UiMaxNodes 可调大）"); }
                    break;
                }
            }
            return list;
        }

        static void CollectNodes(Transform t, List<UiNode> list)
        {
            if (t == null || list.Count >= MaxNodes) return;
            if (UnderDescribe(t)) return;   // 悬停提示不记（瞬时状态）
            var node = new UiNode { Path = LooseOf(t), Active = t.gameObject.activeSelf };
            var rt = t as RectTransform;
            if (rt != null)
            {
                var lp = rt.localPosition;
                var ls = rt.localScale;
                node.HasTf = true;
                node.PosX = lp.x; node.PosY = lp.y;
                node.ScaleX = ls.x; node.ScaleY = ls.y;
            }
            list.Add(node);
            for (int i = 0; i < t.childCount && list.Count < MaxNodes; i++)
                CollectNodes(t.GetChild(i), list);
        }

        public static void RestoreNodes(List<UiNode> nodes)
        {
            if (nodes == null || nodes.Count == 0) return;
            var index = new Dictionary<string, GameObject>(nodes.Count);
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                Index(c.transform, index);
            }
            var activeByPath = new Dictionary<string, bool>(nodes.Count);
            foreach (var n in nodes)
            {
                if (n == null || string.IsNullOrEmpty(n.Path)) continue;
                if (!activeByPath.ContainsKey(n.Path)) activeByPath[n.Path] = n.Active;
            }

            int ok = 0, miss = 0;
            var missSample = new List<string>(6);
            foreach (var n in nodes)
            {
                if (n == null || string.IsNullOrEmpty(n.Path)) continue;
                if (!index.TryGetValue(n.Path, out var go) || go == null)
                {
                    miss++;
                    if (missSample.Count < 6) missSample.Add((n.Active ? "活" : "隐") + ":" + n.Path);
                    continue;
                }
                if (UnderDescribe(go.transform)) { continue; }   // 老存档带出来的悬停提示节点一律不还原
                if (go.activeSelf != n.Active) { try { go.SetActive(n.Active); } catch { } }
                if (n.HasTf && n.Active && !UnderLayoutGroup(go.transform))
                {
                    var rt = go.transform as RectTransform;
                    if (rt != null)
                    {
                        // 还原摆位（含被滑出屏幕的建造栏）
                        var lp = rt.localPosition;
                        if (!Mathf.Approximately(lp.x, n.PosX) || !Mathf.Approximately(lp.y, n.PosY))
                            rt.localPosition = new Vector3(n.PosX, n.PosY, lp.z);
                        if (!Mathf.Approximately(rt.localScale.x, n.ScaleX) || !Mathf.Approximately(rt.localScale.y, n.ScaleY))
                            rt.localScale = new Vector3(n.ScaleX, n.ScaleY, rt.localScale.z);
                    }
                }
                // 只把子物体点亮没用：父节点要是关着，整支都看不见
                // （实测"开始游戏/防御塔"那条建造栏就是这么消失的）。
                if (n.Active)
                {
                    for (var p = go.transform.parent; p != null; p = p.parent)
                    {
                        // 父节点只在"存档里它也是开着的"或"存档里没记"时才点亮。
                        // 否则会把本应关着的祖先一起撬开（实测把制作组名单/设置面板整个掀出来了）。
                        string pk = LooseOf(p);
                        if (activeByPath.TryGetValue(pk, out bool pa) && !pa) break;
                        if (!p.gameObject.activeSelf) { try { p.gameObject.SetActive(true); } catch { } }
                    }
                }
                ok++;
            }
            ModLog.I("[UI] 面板可见性 还原 " + ok + " / 缺 " + miss + "（共 " + nodes.Count + " 个节点）"
                + (missSample.Count > 0 ? " 缺失样例: " + string.Join(" ; ", missSample.ToArray()) : ""));
        }

        /// <summary>
        /// 被布局组件（LayoutGroup / ContentSizeFitter）管着的节点不能强写坐标：
        /// 摆回去会和布局打架，实测把左侧塔卡列、顶部资源条整体挪位。
        /// 这类节点只还原激活状态，位置交给布局自己算。
        /// </summary>
        static bool UnderLayoutGroup(Transform t)
        {
            for (var p = t; p != null; p = p.parent)
            {
                if (p.GetComponent<UnityEngine.UI.LayoutGroup>() != null) return true;
                if (p.GetComponent<UnityEngine.UI.ContentSizeFitter>() != null) return true;
                var c = p.GetComponent<Canvas>();
                if (c != null) break;
            }
            return false;
        }

        static void Index(Transform t, Dictionary<string, GameObject> map)
        {
            if (t == null) return;
            var k = LooseOf(t);
            if (!map.ContainsKey(k)) map[k] = t.gameObject;
            for (int i = 0; i < t.childCount; i++) Index(t.GetChild(i), map);
        }

        /// <summary>
        /// 一条字播（标题/天气播报、描述字幕）的状态。
        /// 以前的做法是"读档期间禁止生成字幕"——干净，但存档那一刻正在播的字就没了。
        /// 现在改成记下这一刻：文字、透明度、是否在播、以及排在后面的队列，
        /// 读档后按这个状态摆回去，而不是禁掉。
        /// </summary>
        [Serializable]
        public class BroadcastState
        {
            public string Key;          // title / describe
            public string Text;
            public float Alpha = 1f;
            public bool IsFading;
            public bool Active;
            /// <summary>存档那一刻这行字真的看得见（透明度 > 2%）。看不见的绝不复活。</summary>
            public bool Visible;
            public float FadeIn, Duration, FadeOut, Delay;
            public List<string> Queue = new List<string>();
        }

        public static List<BroadcastState> CaptureBroadcasts()
        {
            var list = new List<BroadcastState>();
            var dnm = Singleton<DamageNumberManager>.Instance;
            if (dnm == null) return list;
            AddBroadcast(list, "title", dnm.titleFadeText);
            AddBroadcast(list, "describe", dnm.describeFadeText);
            return list;
        }

        static TMPro.TextMeshProUGUI GetTmp(FadeText ft)
        {
            var f = typeof(FadeText).GetField("textMeshProUGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var v = f?.GetValue(ft) as TMPro.TextMeshProUGUI;
            if (v != null) return v;
            return ft.GetComponentInChildren<TMPro.TextMeshProUGUI>(true);
        }

        static float FieldF(System.Type t, object obj, string name)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f == null) return 0f;
            try { return System.Convert.ToSingle(f.GetValue(obj)); } catch { return 0f; }
        }

        static void AddBroadcast(List<BroadcastState> list, string key, FadeText ft)
        {
            if (ft == null) return;
            var st = new BroadcastState { Key = key, Active = ft.gameObject.activeInHierarchy };
            try
            {
                var tmp = GetTmp(ft);
                if (tmp != null) st.Text = tmp.text;
                var cgF = typeof(FadeText).GetField("canvasGroup", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var cg = cgF?.GetValue(ft) as CanvasGroup;
                if (cg != null) st.Alpha = cg.alpha;
                var fadingF = typeof(FadeText).GetField("isFading", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (fadingF != null) st.IsFading = (bool)fadingF.GetValue(ft);
                var qF = typeof(FadeText).GetField("fadeInfos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var q = qF?.GetValue(ft) as System.Collections.IEnumerable;
                if (q != null)
                {
                    bool first = true;
                    foreach (var info in q)
                    {
                        if (info == null) continue;
                        var it = info.GetType();
                        var tf = it.GetField("text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var txt = tf?.GetValue(info) as string;
                        if (first)
                        {
                            st.FadeIn = FieldF(it, info, "fadeInTime");
                            st.Duration = FieldF(it, info, "duration");
                            st.FadeOut = FieldF(it, info, "fadeOutTime");
                            st.Delay = FieldF(it, info, "delay");
                            if (string.IsNullOrEmpty(st.Text)) st.Text = txt;
                            first = false;
                        }
                        else if (st.Queue.Count < 8 && !string.IsNullOrEmpty(txt))
                            st.Queue.Add(txt);
                    }
                }
            }
            catch { }
            st.Visible = st.Active && st.Alpha > 0.02f && !string.IsNullOrEmpty(st.Text);
            list.Add(st);
            ModLog.I("[UI] 字幕采集 " + key + " 文本=\"" + (st.Text ?? "") + "\" 可见=" + st.Visible
                + " 激活=" + st.Active + " alpha=" + st.Alpha.ToString("0.00") + " 播放中=" + st.IsFading
                + " 队列=" + st.Queue.Count
                + " 时序(" + st.FadeIn.ToString("0.0") + "/" + st.Duration.ToString("0.0") + "/" + st.FadeOut.ToString("0.0") + ")");
        }

        /// <summary>
        /// 把字幕摆回存档那一刻：文字、透明度照抄；正在播的按剩余时间续播，
        /// 队列里没播的按原时序接上（而不是从头发一遍）。
        /// </summary>
        public static void ApplyBroadcasts(List<BroadcastState> list)
        {
            if (list == null || list.Count == 0) return;
            var dnm = Singleton<DamageNumberManager>.Instance;
            if (dnm == null) return;
            int resumed = 0, staticSet = 0, cleared = 0;
            foreach (var st in list)
            {
                if (st == null) continue;
                var ft = st.Key == "title" ? dnm.titleFadeText : dnm.describeFadeText;
                if (ft == null) continue;
                try
                {
                    ft.ClearFade();
                    var tmp2 = GetTmp(ft);
                    var cgF2 = typeof(FadeText).GetField("canvasGroup", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var cg2 = cgF2?.GetValue(ft) as CanvasGroup;

                    // 存档时这行字已经放完 / 根本看不见 ⇒ 读档后也不许它出现。
                    // （队列里没轮到的条目同样不补播：那是"当时没播"，不是"当时在播"。）
                    if (!st.Visible)
                    {
                        if (tmp2 != null) tmp2.text = st.Text ?? "";
                        if (cg2 != null) cg2.alpha = 0f;
                        cleared++;
                        continue;
                    }

                    if (!ft.gameObject.activeSelf) ft.gameObject.SetActive(true);
                    if (tmp2 != null) tmp2.text = st.Text ?? "";
                    if (cg2 != null) cg2.alpha = st.Alpha;

                    if (st.IsFading)
                    {
                        // 透明度就是播放进度：淡入到一半 ⇒ 剩余淡入时间按比例算；
                        // 已经全亮（处于停留段）就只补一小段尾巴，再按原时长淡出，不会永远挂着。
                        float remainIn = st.Alpha < 0.999f ? Mathf.Max(0.01f, st.FadeIn * (1f - st.Alpha)) : 0f;
                        // 停留段用完整时长：截断成 0.6 秒会让"存档时明明在播"的字幕
                        // 在读档后 1 秒内就消失，看起来像没还原。
                        float hold = st.Duration > 0f ? st.Duration : 0.5f;
                        float outT = st.FadeOut > 0f ? st.FadeOut : 0.3f;
                        ft.AddFade(st.Text, remainIn, hold, outT, 0f);
                        resumed++;
                    }
                    else
                    {
                        // 存档那一刻字已经全亮、没在淡入淡出：直接把文字和透明度摆回去，续播时间用剩余停留时长
                        float hold2 = st.Duration > 0f ? st.Duration : 0.5f;
                        ft.AddFade(st.Text, 0.01f, hold2, st.FadeOut > 0f ? st.FadeOut : 0.3f, 0f);
                        staticSet++;
                    }
                }
                catch (System.Exception e) { ModLog.W("[UI] 字幕还原失败: " + e.Message); }
            }
            ModLog.I("[UI] 字幕还原 续播=" + resumed + " 静态=" + staticSet + " 清空=" + cleared + "（存档里有 " + list.Count + " 条）");
        }

        public static List<UISnap> Capture()
        {
            LastTruncated = false;
            var result = new List<UISnap>();

            foreach (var c in Resources.FindObjectsOfTypeAll<TextMeshProUGUI>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                if (InBroadcastTree(c.transform)) continue;
                if (result.Count >= MaxItems)
            {
                LastTruncated = true;
                if (!_loggedItems) { _loggedItems = true; ModLog.I("[界面快照] 条目数到达上限 " + MaxItems + "，已截断（配置 Advanced/UiMaxItems 可调大）"); }
                break;
            }
                var rt = c.rectTransform;
                result.Add(new UISnap
                {
                    Path = PathOf(c.transform),
                    Kind = "TMP",
                    GoActive = c.gameObject.activeSelf,
                    Enabled = c.enabled,
                    Text = c.text,
                    R = c.color.r, G = c.color.g, B = c.color.b, A = c.color.a,
                    ScaleX = c.transform.localScale.x, ScaleY = c.transform.localScale.y, ScaleZ = c.transform.localScale.z,
                    AnchX = rt != null ? rt.anchoredPosition.x : 0f,
                    AnchY = rt != null ? rt.anchoredPosition.y : 0f,
                });
            }

            foreach (var c in Resources.FindObjectsOfTypeAll<Text>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                if (InBroadcastTree(c.transform)) continue;
                if (result.Count >= MaxItems)
            {
                LastTruncated = true;
                if (!_loggedItems) { _loggedItems = true; ModLog.I("[界面快照] 条目数到达上限 " + MaxItems + "，已截断（配置 Advanced/UiMaxItems 可调大）"); }
                break;
            }
                var rt = c.rectTransform;
                result.Add(new UISnap
                {
                    Path = PathOf(c.transform),
                    Kind = "Text",
                    GoActive = c.gameObject.activeSelf,
                    Enabled = c.enabled,
                    Text = c.text,
                    R = c.color.r, G = c.color.g, B = c.color.b, A = c.color.a,
                    ScaleX = c.transform.localScale.x, ScaleY = c.transform.localScale.y, ScaleZ = c.transform.localScale.z,
                    AnchX = rt != null ? rt.anchoredPosition.x : 0f,
                    AnchY = rt != null ? rt.anchoredPosition.y : 0f,
                });
            }

            foreach (var c in Resources.FindObjectsOfTypeAll<CanvasGroup>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                if (InBroadcastTree(c.transform)) continue;
                if (result.Count >= MaxItems)
            {
                LastTruncated = true;
                if (!_loggedItems) { _loggedItems = true; ModLog.I("[界面快照] 条目数到达上限 " + MaxItems + "，已截断（配置 Advanced/UiMaxItems 可调大）"); }
                break;
            }
                result.Add(new UISnap
                {
                    Path = PathOf(c.transform),
                    Kind = "CG",
                    GoActive = c.gameObject.activeSelf,
                    Enabled = c.enabled,
                    CgAlpha = c.alpha,
                    CgInteractable = c.interactable,
                    CgBlocks = c.blocksRaycasts,
                });
            }

            int img = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<Image>())
            {
                if (c == null || !InActiveScene(c.gameObject)) continue;
                if (InBroadcastTree(c.transform)) continue;
                if (result.Count >= MaxItems)
            {
                LastTruncated = true;
                if (!_loggedItems) { _loggedItems = true; ModLog.I("[界面快照] 条目数到达上限 " + MaxItems + "，已截断（配置 Advanced/UiMaxItems 可调大）"); }
                break;
            }
                var rt = c.rectTransform;
                var sp = c.sprite;
                result.Add(new UISnap
                {
                    Path = PathOf(c.transform),
                    Kind = "Image",
                    GoActive = c.gameObject.activeSelf,
                    Enabled = c.enabled,
                    R = c.color.r, G = c.color.g, B = c.color.b, A = c.color.a,
                    ScaleX = c.transform.localScale.x, ScaleY = c.transform.localScale.y, ScaleZ = c.transform.localScale.z,
                    AnchX = rt != null ? rt.anchoredPosition.x : 0f,
                    AnchY = rt != null ? rt.anchoredPosition.y : 0f,
                    SpriteName = sp != null ? sp.name : null,
                    ImgType = (int)c.type,
                    Fill = c.fillAmount,
                });
                img++;
            }

            ModLog.I($"[Capture] 界面元素 {result.Count}（图形 {img}）" + (LastTruncated ? "  ⚠ 撞到上限已截断 ⇒ 本次存档不还原界面显隐" : ""));
            return result;
        }

        /// <param name="allowDeactivate">
        /// false = 只还原外观（文字/颜色/透明度/缩放），**绝不动 activeSelf**。
        /// 采集被上限截断时必须这样：拿一份不完整的清单去关显隐，会把没记进去的 HUD 整条关掉。
        /// </param>
        public static void Restore(List<UISnap> snaps, bool allowDeactivate = true)
        {
            if (snaps == null || snaps.Count == 0) return;

            var exact = new Dictionary<string, Component>(StringComparer.Ordinal);
            var loose = new Dictionary<string, Component>(StringComparer.Ordinal);

            void Put(Component c, string kind)
            {
                if (c == null) return;
                if (InBroadcastTree(c.transform)) return;
                var ep = PathOf(c.transform) + "|" + kind;
                if (!exact.ContainsKey(ep)) exact[ep] = c;
                var lp = LooseOf(c.transform) + "|" + kind;
                if (!loose.ContainsKey(lp)) loose[lp] = c;
            }

            foreach (var c in Resources.FindObjectsOfTypeAll<TextMeshProUGUI>())
                if (c != null && InActiveScene(c.gameObject)) Put(c, "TMP");
            foreach (var c in Resources.FindObjectsOfTypeAll<Text>())
                if (c != null && InActiveScene(c.gameObject)) Put(c, "Text");
            foreach (var c in Resources.FindObjectsOfTypeAll<CanvasGroup>())
                if (c != null && InActiveScene(c.gameObject)) Put(c, "CG");
            foreach (var c in Resources.FindObjectsOfTypeAll<Image>())
                if (c != null && InActiveScene(c.gameObject)) Put(c, "Image");

            int ok = 0, miss = 0, exactHit = 0, looseHit = 0, alphaSkipped = 0;
            var toggles = new List<(GameObject go, bool active)>();
            var missSample = new List<string>(4);

            foreach (var s in snaps)
            {
                if (s == null) continue;

                Component comp;
                bool isExact = false;
                if (exact.TryGetValue(s.Path + "|" + s.Kind, out comp) && comp != null)
                {
                    isExact = true;
                }
                else
                {
                    comp = null;
                    if (!loose.TryGetValue(StripIndex(s.Path) + "|" + s.Kind, out comp) || comp == null)
                    {
                        miss++;
                        if (missSample.Count < 4) missSample.Add(s.Kind + ":" + s.Path);
                        continue;
                    }
                }

                bool noToggle = false;
                try
                {
                    if (comp is TextMeshProUGUI tmp)
                    {
                        if (!string.IsNullOrEmpty(s.Text)) tmp.text = s.Text;
                        tmp.color = new Color(s.R, s.G, s.B, s.A);
                        tmp.enabled = s.Enabled;
                        comp.transform.localScale = new Vector3(s.ScaleX, s.ScaleY, s.ScaleZ);
                        if (tmp.rectTransform != null) tmp.rectTransform.anchoredPosition = new Vector2(s.AnchX, s.AnchY);
                    }
                    else if (comp is Text txt)
                    {
                        if (!string.IsNullOrEmpty(s.Text)) txt.text = s.Text;
                        txt.color = new Color(s.R, s.G, s.B, s.A);
                        txt.enabled = s.Enabled;
                        comp.transform.localScale = new Vector3(s.ScaleX, s.ScaleY, s.ScaleZ);
                        if (txt.rectTransform != null) txt.rectTransform.anchoredPosition = new Vector2(s.AnchX, s.AnchY);
                    }
                    else if (comp is CanvasGroup cg)
                    {
                        // alpha 太低不盖：存档那一刻可能正处在淡出/载入动画里，盖上去就是"界面整个看不见"
                        if (s.CgAlpha > 0.05f) cg.alpha = s.CgAlpha; else alphaSkipped++;
                        cg.interactable = s.CgInteractable;
                        cg.blocksRaycasts = s.CgBlocks;
                    }
                    else if (comp is Image img)
                    {
                        // 图形只还原"看得见的样子"：颜色 / 类型 / 填充量。
                        // 不动 enabled、不动 transform、不动锚点，也不进 toggles ——
                        // 这几样一旦被存档那一刻的快照盖回去，按钮就会变成「看不见」或者
                        // 「看见但点不到」（GameObject 被 SetActive(false) / 锚点被挪走），
                        // 表现就是用户报的「升级键没了」。
                        img.color = new Color(s.R, s.G, s.B, s.A);
                        if (s.ImgType >= 0)
                        {
                            img.type = (Image.Type)s.ImgType;
                            img.fillAmount = s.Fill;
                        }
                        noToggle = true;
                    }

                    if (!noToggle && allowDeactivate) toggles.Add((comp.gameObject, s.GoActive));
                    ok++;
                    if (isExact) exactHit++; else looseHit++;
                }
                catch { miss++; }
            }

            // 可见性统一到最后做：前面若先把对象关掉，后面的查找会失效
            foreach (var (go, active) in toggles)
            {
                try { if (go != null && go.activeSelf != active) go.SetActive(active); } catch { }
            }

            ModLog.I($"[Restore] 界面元素 {ok}/{snaps.Count} 精确{exactHit} 宽松{looseHit} 失配{miss}"
                + (allowDeactivate ? "" : "（存档被截断：本轮不还原显隐）")
                + (alphaSkipped > 0 ? " alpha跳过" + alphaSkipped : ""));
            if (missSample.Count > 0)
                ModLog.I("[Restore] 失配样例 " + string.Join(" ; ", missSample.ToArray()));
        }

    }
}
