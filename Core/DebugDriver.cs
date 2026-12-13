using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 调试驱动 · 存读档专用（形状照开发组A/B 的「调试驱动」那套）：
    ///   开关 = &lt;配置目录&gt;\_存读档驱动.json 存在才跑；记录 = _存读档驱动记录.txt（UTF-8 无 BOM，每行带实时秒）；
    ///   跑完把脚本改名 .done_HHmmss 并 Application.Quit() 自退 ⇒ 不需要人按任何键，也不需要猜窗口坐标点鼠标。
    ///
    /// 为什么这么做（抄自开发组B 的实测坑）：
    ///   ① 进关卡必须走游戏自己的 GameManager.LoadLevel(组, index)；
    ///      SceneManager.LoadSceneAsync 只会加载 BattleScene，不调 MapTowerManager.Init，放塔/塔表恒为空。
    ///   ② 预部署面板的「开始游戏」= PreparePanelController.ClickStartButton() → GameManager.ContinueGame(first)，
    ///      它把 CurrentLevelState 置 Fight 并发 CallEndSelectTowerEvent —— 这才是"真的开战"，不是硬改状态字段。
    ///   ③ 每个未就绪的步骤按 0.5 秒重试，最多 80 次（约 40 秒）后记一条并跳过 —— 不许死等。
    /// </summary>
    public static class DebugDriver
    {
        static bool _checked, _disabled, _finished;
        static JArray _steps;
        static JObject _root;
        static int _step, _retry;
        static float _now, _waitUntil, _stepStart, _hardLimit = -1f;
        static string _finishWhy = "";
        static readonly StringBuilder _rec = new StringBuilder();
        static int _pass, _fail;
        static readonly Dictionary<string, float> _baseline = new Dictionary<string, float>();
        static readonly Dictionary<string, float> _last = new Dictionary<string, float>();

        public static string FlagPath { get { return Path.Combine(BepInEx.Paths.ConfigPath, "_存读档驱动.json"); } }
        public static string RecordPath { get { return Path.Combine(BepInEx.Paths.ConfigPath, "_存读档驱动记录.txt"); } }

        static void 记(string s)
        {
            var line = "[" + Time.realtimeSinceStartup.ToString("0.00") + "s] " + s;
            _rec.AppendLine(line);
            ModLog.I("[驱动] " + line);
        }

        /// <summary>总开关。只给自动化测试用，默认关。</summary>
        public static bool Enable = false;

        /// <summary>
        /// 每帧"把时间跑起来"的开关。**默认关**：以前它无条件跑，于是玩家选的 x2/x3
        /// 每帧都被按回 x1（表现为"倍速被锁死"）。只有脚本里写 "允许推进时间": true
        /// 才允许在关卡停表（timeScale&lt;=0）时把它推起来，而且只推不降速。
        /// </summary>
        static bool _allowTimePush;

        public static void Tick()
        {
            if (_finished || _disabled) return;
            _now = Time.realtimeSinceStartup;

            // 【2026-10-31】时间推进放在**每个 Tick 的最前面**：这里每帧必到，
            //   而 Pump 只在还有步骤时走到 —— 保活模式下步骤一结束就不再进 Pump，
            //   之前把"设 timeScale"放在 Pump 里 ⇒ 步骤跑完就停了，看着像"设了没生效"。
            推进时间();

            if (!_checked)
            {
                _checked = true;
                if (!File.Exists(FlagPath)) { _disabled = true; return; }   // 没有脚本 ⇒ 之后永久返回
                // 跑测试要截图，而 Unity 默认"窗口不在前台就停止渲染"，截出来是全黑。
                // 只在调试驱动开着的实例里打开（玩家正常游戏不受影响）。
                try { Application.runInBackground = true; ModLog.I("[驱动] runInBackground=true（截图需要）"); } catch { }
                try
                {
                    _root = JObject.Parse(File.ReadAllText(FlagPath));
                    _steps = _root["步骤"] as JArray;
                    if (_steps == null || _steps.Count == 0) { _disabled = true; return; }
                    if (_root["上限秒"] != null) _hardLimit = _now + (float)_root["上限秒"];
                    if (_root["跑完保活"] != null) _holdAfterDone = (bool)_root["跑完保活"];
                    if (_root["允许推进时间"] != null) _allowTimePush = (bool)_root["允许推进时间"];
                    记("== 开始 · 步骤 " + _steps.Count + " 个 · 脚本=" + FlagPath + " ==");
                }
                catch (Exception e)
                {
                    记("!! 脚本解析失败: " + e.Message);
                    _disabled = true;
                    return;
                }
            }

            if (_mouseProbeAt > 0f && _now >= _mouseProbeAt)
            {
                _mouseProbeAt = 0f;
                记("  [移鼠标核对] Unity mousePosition=" + Input.mousePosition.ToString("0") + "（目标见上一条 移鼠标）");
            }
            if (_watchFrames > 0) WatchEnemiesTick();
            if (_shotFrames > 0) FrameShotTick();
            BurstTick();
            if (_monEnd > 0f && _now < _monEnd) MonitorSample();

            if (_hardLimit > 0f && _now > _hardLimit) { Finish("超时"); return; }
            try { Pump(); }
            catch (Exception e) { 记("!! 驱动异常 " + e); Finish("异常"); }
        }

        static int _watchFrames;
        /// <summary>
        /// 把关卡自己的刷怪表按"第几天几点"排出来：知道真理圆形这类敌人到底什么时候出现，
        /// 就能精准快进到那一刻再存档，而不是瞎等。
        /// </summary>
        static bool DumpSpawnTimes(JObject st)
        {
            string kw = S(st, "关键词");
            var gm = Singleton<GameManager>.Instance;
            var cur = gm != null && gm.currentLevelDataGroup != null && gm.currentLevelDataGroup.levelDatas != null
                ? gm.currentLevelDataGroup.levelDatas.FirstOrDefault(x => x != null) : null;
            var lds = new List<LevelData_SO>();
            if (cur != null) lds.Add(cur);
            else
            {
                foreach (var ld in Resources.FindObjectsOfTypeAll<LevelData_SO>())
                {
                    if (ld == null || ld.enemySpawnDataList == null || ld.enemySpawnDataList.Count == 0) continue;
                    if (!string.IsNullOrEmpty(kw))
                    {
                        bool hit = false;
                        foreach (var sdd in ld.enemySpawnDataList) if (sdd != null && sdd.enemyPrefab != null && sdd.enemyPrefab.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) { hit = true; break; }
                        if (!hit) continue;
                    }
                    lds.Add(ld);
                }
            }
            // 场景里的出生点才是真正刷怪的东西：把它们的 pushDay/pushTime/敌人 也列出来
            var sps = UnityEngine.Object.FindObjectsOfType<EnemySpawnpoint>();
            记("  [出生点表] 共 " + sps.Length + " 个");
            var spRows = new List<(int day, float time, string name, string prefab)>();
            foreach (var sp in sps)
            {
                if (sp == null) continue;
                var t2 = sp.GetType();
                int d2 = 0; float tm2 = 0f;
                foreach (var fn in new[] { "pushDay", "pushTime", "day", "time" })
                {
                    var f2 = t2.GetField(fn, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (f2 == null) continue;
                    try
                    {
                        if (fn.IndexOf("ay", StringComparison.OrdinalIgnoreCase) >= 0) d2 = Convert.ToInt32(f2.GetValue(sp));
                        else tm2 = Convert.ToSingle(f2.GetValue(sp));
                    }
                    catch { }
                }
                string pf = "";
                foreach (var f2 in t2.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (f2.FieldType == typeof(GameObject) || f2.FieldType.Name.Contains("Enemy"))
                    {
                        var v = f2.GetValue(sp) as GameObject;
                        if (v != null) { pf = v.name; break; }
                    }
                }
                spRows.Add((d2, tm2, sp.name, pf));
            }
            spRows.Sort((a, b) => a.day != b.day ? a.day.CompareTo(b.day) : a.time.CompareTo(b.time));
            foreach (var r2 in spRows) 记("    SP D" + r2.day + " t=" + r2.time.ToString("0.#") + " " + r2.name + " 敌人=" + (r2.prefab == "" ? "?" : r2.prefab));

            if (lds.Count == 0) { 记("  !! 刷怪表：没有可读的关卡数据（要先在关卡里）"); return true; }
            foreach (var ld in lds)
            {
                记("  [刷怪表] 关卡=" + (ld.name ?? "?") + " 预制体=" + (ld.levelPrefab == null ? "null" : ld.levelPrefab.name)
                    + " 天数=" + ld.TotalDay + " 条目=" + (ld.enemySpawnDataList == null ? 0 : ld.enemySpawnDataList.Count));
                if (ld.enemySpawnDataList == null) continue;
                var rows = new List<(int day, float time, string name, string extra)>();
                foreach (var sdd in ld.enemySpawnDataList)
                {
                    if (sdd == null) continue;
                    var t = sdd.GetType();

                    int day = 0; float tm = 0f;
                    var fd = t.GetField("pushDay", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    var ft = t.GetField("pushTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (fd != null) { try { day = Convert.ToInt32(fd.GetValue(sdd)); } catch { } }
                    if (ft != null) { try { tm = Convert.ToSingle(ft.GetValue(sdd)); } catch { } }
                    var nm = sdd.enemyPrefab == null ? "(无预制体)" : sdd.enemyPrefab.name;
                    if (!string.IsNullOrEmpty(kw) && nm.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var sb2 = new StringBuilder();
                    foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    {
                        if (f.Name == "pushDay" || f.Name == "pushTime") continue;
                        if (f.FieldType.IsClass && f.FieldType != typeof(string)) continue;
                        try { var v = f.GetValue(sdd); if (v != null && v.ToString() != "0") sb2.Append(f.Name).Append('=').Append(v).Append(' '); } catch { }
                    }
                    rows.Add((day, tm, nm, sb2.ToString()));
                }
                rows.Sort((a, b) => a.day != b.day ? a.day.CompareTo(b.day) : a.time.CompareTo(b.time));
                int shown = 0;
                foreach (var r in rows)
                {
                    if (shown++ >= 40) { 记("    …共 " + rows.Count + " 条"); break; }
                    记("    D" + r.day + " t=" + r.time.ToString("0.#") + " " + r.name + "  " + r.extra);
                }
                if (rows.Count == 0) 记("    （没有匹配 " + (kw ?? "") + " 的条目）");
            }
            return true;
        }

        /// <summary>
        /// 按名字片段查所有东西：场景里的物体（含未激活）、Resources 里的资源、已加载的 bundle 里有哪些资源、
        /// 以及池子容器的名字。用来回答"这玩意儿到底有没有预制体/资源"。
        /// </summary>
        static bool SearchByName(JObject st)
        {
            string kw = S(st, "关键词");
            if (string.IsNullOrEmpty(kw)) { 记("  !! 查名：要给 关键词"); return true; }
            int limit = I(st, "上限", 40);
            记("  [查名] 关键词=" + kw);

            int n = 0;
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go == null) continue;
                if (go.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (n++ >= limit) break;
                var sc = go.scene;
                var par = go.transform.parent == null ? "(根)" : go.transform.parent.name;
                var comps = new StringBuilder();
                int cc = 0;
                foreach (var c in go.GetComponents<Component>())
                {
                    if (c == null) continue;
                    if (cc++ >= 8) { comps.Append("…"); break; }
                    comps.Append(c.GetType().Name).Append(' ');
                }
                var e0 = go.GetComponentInChildren<Enemy>(true);
                记("    物体 " + go.name + "  激活=" + go.activeSelf + " 场景=" + (sc.IsValid() ? sc.name : "无(资源)") + " 父=" + par
                   + " 敌=" + (e0 == null ? "无" : e0.GetType().Name + "/" + (e0.enemyData == null ? "无数据" : e0.enemyData.name))
                   + " 组件=[" + comps.ToString().Trim() + "]");
            }
            记("    —— 物体命中 " + n + " 个");

            int bn = 0;
            foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (b == null) continue;
                string[] names = null;
                try { names = b.GetAllAssetNames(); } catch { }
                if (names == null) continue;
                foreach (var an in names)
                {
                    if (an.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (bn++ >= limit) break;
                    记("    资源 [" + b.name + "] " + an);
                }
            }
            记("    —— 已加载 bundle 里资源命中 " + bn + " 个");

            int pn = 0;
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t == null || t.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                bool isPool = t.name.Contains("Pool") || t.GetComponent<Component>() == null;
                if (!t.name.Contains("Pool")) continue;
                if (pn++ >= 10) break;
                记("    池容器 " + t.name + " 子物体=" + t.childCount);
            }
            return true;
        }

        /// <summary>调本体 InfoPanelController.ClosePanel() 把剧情面板关掉（不用坐标，走游戏自己的接口）。</summary>
        static bool CloseStoryPanel(JObject st)
        {
            int n = 0;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null || mb.GetType().Name != "InfoPanelController") continue;
                var t = mb.GetType();
                var f = t.GetField("panelExsit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                bool before = f != null && (bool)f.GetValue(mb);
                var m = t.GetMethod("ClosePanel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (m != null) { try { m.Invoke(mb, null); } catch (System.Exception e) { 记("  !! 关剧情失败 " + e.GetType().Name + " " + e.Message); } }
                bool after = f != null && (bool)f.GetValue(mb);
                记("  → 关剧情 面板 前=" + before + " 后=" + after);
                n++;
            }
            if (n == 0) 记("  !! 关剧情：没找到 InfoPanelController");
            return true;
        }

        static bool ListPopups(JObject st)
        {
            int n = 0;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null || mb.gameObject == null) continue;
                var t = mb.GetType().Name ?? "";
                if (t.IndexOf("InfoPanel", StringComparison.OrdinalIgnoreCase) < 0 && t.IndexOf("Popup", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (n++ >= 20) break;
                string open = "";
                var mi = mb.GetType().GetMethod("IsPanelOpen", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (mi != null) { try { open = " 面板开着=" + mi.Invoke(mb, null); } catch { } }
                记("    弹窗 " + t + " 物体=" + mb.gameObject.name + " 激活=" + mb.gameObject.activeSelf + open);
            }
            if (n == 0) 记("    弹窗 （无）");
            return true;
        }

        /// <summary>
        /// 轮询 "mod 包系统就绪了没"：试一次 MapMod.CustomLevelLoader.SelectMapMod，False 就让驱动下一帧再试
        /// （驱动自带"返回 false = 未就绪，0.5 秒后重试"）。用它替代"盲等 55 秒"。
        /// </summary>
        static bool WaitMapModReady(JObject st)
        {
            string path = S(st, "包路径");
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                System.Type t = null;
                try { t = asm.GetType("MapMod.CustomLevelLoader", false); } catch { }
                if (t == null) continue;
                var m = t.GetMethod("SelectMapMod", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (m == null) continue;
                object r = null;
                try { r = m.Invoke(null, new object[] { path }); }
                catch (System.Exception e) { { var inner = e is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e; if (inner is NullReferenceException) return false; } return false; }
                if (r is bool b && b) { 记("  → 包系统就绪：" + path); return true; }
                return false;
            }
            return false;
        }

        static int _shotFrames;
        static string _shotPrefix = "帧";

        /// <summary>
        /// 边打帧边截图：每帧 ScreenCapture 一张 + 一行同帧的敌人清单写进 jsonl。
        /// 图片和文字是同一帧的，脚本可以拿"图上数出来的个数"去核对"日志里说的个数"。
        /// </summary>
        static void FrameShotTick()
        {
            int idx = _shotTotal - _shotFrames;
            _shotFrames--;
            var list = UnityEngine.Object.FindObjectsOfType<Enemy>();
            var sb = new StringBuilder();
            sb.Append("{\"帧\":").Append(Time.frameCount).Append(",\"序号\":").Append(idx)
              .Append(",\"timeScale\":").Append(Time.timeScale.ToString("0.##")).Append(",\"敌人\":[");
            bool first = true;
            foreach (var e in list)
            {
                if (e == null) continue;
                int id = e.gameObject.GetInstanceID();
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":").Append(id)
                  .Append(",\"类型\":\"").Append(e.GetType().Name).Append("\"")
                  .Append(",\"还原\":").Append(LevelSaveMod.Core.SnapshotRestore.RestoredEnemyIds.Contains(id) ? "true" : "false")
                  .Append(",\"hp\":").Append(e.Health)
                  .Append(",\"x\":").Append(e.transform.position.x.ToString("0.###"))
                  .Append(",\"y\":").Append(e.transform.position.y.ToString("0.###"))
                  .Append('}');
            }
            sb.Append("]}");
            try { File.AppendAllText(_shotJsonl, sb.ToString() + "\n"); } catch { }
            try { ScreenCapture.CaptureScreenshot(_shotPath + idx.ToString("D4") + ".png"); } catch { }
        }

        // ---------------- 连拍（做演示视频用：定时抽帧存 PNG） ----------------
        static bool _burstOn;
        static string _burstDir = "", _burstPrefix = "v";
        static int _burstIdx;
        static float _burstNext, _burstUntil, _burstInterval = 0.1f;
        static float _burstT0;
        static bool _burstJpg = true;      // JPEG 编码比 PNG 快一个数量级，帧率才上得去
        static int _burstQuality = 90;
        static RenderTexture _burstRT;      // 缩小分辨率直接抓进 RT：1080p 每帧要 39ms，缩到 720p 才够 50fps
        static int _burstW, _burstH;
        // 这个 Unity 版本没有 CaptureIntoRenderTexture，同步抓一帧要 ~39ms（≈25fps）。
        // 异步模式改用 ScreenCapture.CaptureScreenshot(路径)：读回和编码在渲染线程做，主线程不被卡住。
        static bool _burstAsync;

        /// <summary>按固定间隔抽帧存 PNG，给视频拼接用。不阻塞驱动步骤：后面照样可以改界面、等、停。</summary>
        static bool BurstStart(JObject st)
        {
            _burstDir = S(st, "目录");
            if (string.IsNullOrEmpty(_burstDir)) _burstDir = Path.Combine(Application.persistentDataPath, "_连拍");
            try { Directory.CreateDirectory(_burstDir); } catch { }
            _burstPrefix = S(st, "前缀");
            if (string.IsNullOrEmpty(_burstPrefix)) _burstPrefix = "v";
            int ms = st != null && st["间隔毫秒"] != null ? (int)st["间隔毫秒"] : 120;
            _burstInterval = Mathf.Max(0.03f, ms / 1000f);
            float secs = st != null && st["秒数"] != null ? (float)(double)st["秒数"] : 4f;
            _burstUntil = Time.unscaledTime + secs;
            _burstNext = Time.unscaledTime;
            _burstIdx = 0;
            string fmt = S(st, "格式");
            _burstJpg = string.IsNullOrEmpty(fmt) || fmt.ToLowerInvariant() != "png";
            if (st != null && st["质量"] != null) _burstQuality = Mathf.Clamp((int)st["质量"], 40, 100);
            string mode = S(st, "模式");
            _burstAsync = !string.IsNullOrEmpty(mode) && mode == "异步";
            _burstT0 = Time.unscaledTime;
            _burstOn = true;
            记("  ● 连拍开始 → " + _burstDir + "\\" + _burstPrefix + "_XXXX." + (_burstJpg ? "jpg" : "png")
                + " 模式=" + (_burstAsync ? "异步" : "同步")
                + "  间隔=" + ms + "ms 时长=" + secs.ToString("0.#") + "s 质量=" + (_burstJpg ? _burstQuality.ToString() : "无损"));
            return true;
        }

        static bool BurstStop()
        {
            _burstOn = false;
            float el = Mathf.Max(0.01f, Time.unscaledTime - _burstT0);
            记("  ● 连拍结束 共 " + _burstIdx + " 张 / " + el.ToString("0.0") + "s = " + (_burstIdx / el).ToString("0.0") + " fps");
            return true;
        }

        static void BurstTick()
        {
            if (!_burstOn) return;
            if (Time.unscaledTime >= _burstUntil) { _burstOn = false; 记("  ● 连拍到点自停 共 " + _burstIdx + " 张"); return; }
            if (Time.unscaledTime < _burstNext) return;
            _burstNext = Time.unscaledTime + _burstInterval;
            Texture2D tex = null;
            try
            {
                if (_burstAsync)
                {
                    // 异步：Unity 自己排队抓 + 编码 PNG，主线程只丢一个任务
                    ScreenCapture.CaptureScreenshot(Path.Combine(_burstDir, _burstPrefix + "_" + _burstIdx.ToString("D4") + ".png"));
                    _burstIdx++;
                    return;
                }
                tex = ScreenCapture.CaptureScreenshotAsTexture();
                if (tex == null) return;
                string ext = _burstJpg ? ".jpg" : ".png";
                byte[] bytes = _burstJpg ? tex.EncodeToJPG(_burstQuality) : tex.EncodeToPNG();
                File.WriteAllBytes(Path.Combine(_burstDir, _burstPrefix + "_" + _burstIdx.ToString("D4") + ext), bytes);
                _burstIdx++;
            }
            catch (System.Exception e) { 记("  !! 连拍失败: " + e.Message); _burstOn = false; }
            finally { if (tex != null) UnityEngine.Object.Destroy(tex); }
        }

        static int _shotTotal;
        static string _shotPath = "";
        static string _shotJsonl = "";
        static readonly Dictionary<int, string> _watchSeen = new Dictionary<int, string>();

        /// <summary>
        /// 逐帧把场上每只敌人的"实例ID / 类型 / 是否我还原的"打出来。
        /// 用途：读档后数量变了，到底是关卡自己刷出来的，还是还原时重复建了一只 —— 看 ID 就知道。
        /// </summary>
        static void WatchEnemiesTick()
        {
            _watchFrames--;
            var list = UnityEngine.Object.FindObjectsOfType<Enemy>();
            var sb = new StringBuilder();
            sb.Append("[逐帧 帧=").Append(Time.frameCount).Append(" timeScale=").Append(Time.timeScale.ToString("0.##"))
              .Append(" 敌=").Append(list.Length);
            foreach (var e in list)
            {
                if (e == null) continue;
                int id = e.gameObject.GetInstanceID();
                bool mine = LevelSaveMod.Core.SnapshotRestore.RestoredEnemyIds.Contains(id);
                string prev;
                bool isNew = !_watchSeen.TryGetValue(id, out prev);
                _watchSeen[id] = e.GetType().Name;
                sb.Append(" [").Append(id).Append(' ').Append(e.GetType().Name)
                  .Append(mine ? " 还原" : " 非还原")
                  .Append(isNew && !mine ? " 新出现" : "")
                  .Append(']');
            }
            记(sb.ToString());
        }

        static bool _holdAfterDone;
        static bool _holdSaved;

        static void Pump()
        {
            // 【实测踩过 · 2026-10-31】本关卡一进就是 Time.timeScale = 0：Unity 仍在跑 Update，
            // 但 Time.deltaTime 恒为 0 ⇒ Tower.Update 里依赖帧间隔的行为（每帧/每秒）拿到的全是 0，
            // 表现就是"配了、跑了、计数恒为 0"。
            // ⚠ 这里必须放在**每帧都会走到的位置**：原先是放在 while 循环之前，
            //   一旦驱动步进结束（保活模式直接 return）就再也不跑，于是"设了没生效"。
            推进时间();
            while (_step < _steps.Count)
            {
                if (_now < _waitUntil) return;
                var st = _steps[_step] as JObject;
                var act = st != null && st["动作"] != null ? (string)st["动作"] : "";
                bool done;
                try { done = Run(act, st); }
                catch (Exception e)
                {
                    var full = e.ToString();
                    if (full.Length > 1800) full = full.Substring(0, 1800);
                    记("  !! 步骤「" + act + "」抛异常 " + full);
                    _fail++;
                    done = true;
                }

                if (!done)
                {
                    _retry++;
                    int cap = st != null && st["重试上限"] != null ? (int)st["重试上限"] : 80;
                    if (_retry > cap)
                    {
                        记("  !! 步骤「" + act + "」重试 " + _retry + " 次仍未就绪（约 " + (cap / 2) + " 秒），跳过");
                        _fail++;
                        _retry = 0; _stepStart = 0f; _step++;
                        continue;
                    }
                    _waitUntil = _now + 0.5f;
                    return;
                }

                _retry = 0; _stepStart = 0f; _step++;
                if (_now < _waitUntil) return;
            }
            记("== 全部步骤执行完 ==");
            // 【实测踩过】Finish 会 Application.Quit()，把"读数/计数文件"这一侧的证据一起关掉。
            // 需要留现场时脚本里写 {"动作":"退出"}，别靠跑完自然结束。
            if (_holdAfterDone) { if (!_holdSaved) { _holdSaved = true; 记("  → 保活：不退出，现场保留"); } return; }
            Finish("完成");
        }

        // ---------------- 动作 ----------------

        static bool Run(string act, JObject st)
        {
            switch (act)
            {
                case "进关卡": return EnterLevel(st);
                case "进关卡序": return EnterByPrefab(st);
                case "开战":   return StartFight();
                case "等":     return WaitSeconds(st);
                case "等敌人": return WaitEnemies(st);
                case "等有弹": return WaitBullets(st);
                case "伤敌":   return HurtEnemies(st);
                case "记位":   return MarkPositions(st);
                case "比位":   return ComparePositions(st);
                case "敌人诊断": return DiagnoseEnemies(st);
                case "造塔":   return BuildTowers(st);
                case "塔诊断": return DiagnoseTowers(st);
                case "坏目标": return BreakTowerLock(st);
                case "等秒": {
                    // 按"游戏秒"等待：定步长下同一帧数=同一游戏秒，用它对齐两次读档的采样点。
                    float want0 = st != null && st["秒"] != null ? (float)st["秒"] : 0f;
                    var tm0 = Singleton<LevelTimeManager>.Instance;
                    float now0 = tm0 != null ? tm0.CurrentSecond : 0f;
                    if (now0 < want0) return false;      // 没到就下一帧再来
                    记("  → 已到游戏秒 " + now0.ToString("0.00") + "（目标 " + want0.ToString("0.00") + "）");
                    return true;
                }
                case "定步长": {
                    int mode = I(st, "模式", I(st, "开", 1) != 0 ? 1 : 0);
                    LevelSaveMod.Core.DeterministicReplay.Mode = mode;
                    记("  → 定步长模式=" + mode + " 当前 " + LevelSaveMod.Core.DeterministicReplay.State());
                    return true;
                }
                case "子调查": return SurveyChildren(st);
                case "塔预设": return SurveyTowerPrefabs(st);
                case "改子":   return MutateChild(st);
                case "弹诊断": return DiagnoseBullets(st);
                case "观测子弹": return WatchBullets(st);
                case "加天气": return AddWeather(st);
                case "天气计数": return WeatherCount(st);
                case "存档":   return DoSave(st);
                case "读档":   return DoLoad(st);
                case "关卡标识": return ReportLevelIdentity();
                case "模板自检": return TemplateSelfCheck();
                case "删塔":   return DeleteAllTowers();
                case "列位":   return ListSlots();
                case "删位":   return DeleteSlot(st);
                case "输入状态": {
                    var kbm = Singleton<KeyBoardManager>.Instance;
                    记("  [输入] IgnoreInput=" + (kbm != null ? kbm.IgnoreInput.ToString() : "?")
                        + " IgnoreESC=" + (kbm != null ? kbm.IgnoreESC.ToString() : "?")
                        + " 剧情面板=" + PanelFlag("InfoPanelController", "panelExsit")
                        + " 暂停菜单=" + PanelFlag("LevelMenuController", "menuExsit")
                        + " 选塔面板=" + PanelFlag("PreparePanelController", "panelExsit")
                        + " 关卡状态=" + (Singleton<LevelStateManager>.Instance != null ? ((int)Singleton<LevelStateManager>.Instance.CurrentLevelState).ToString() : "?"));
                    return true;
                }
                case "暂停":   return PauseNow(st);
                case "倍速":   return SetSpeed(st);
                case "时间状态": {
                    var sm2 = Singleton<LevelStateManager>.Instance;
                    记("  [时间状态] timeScale=" + Time.timeScale.ToString("0.###")
                        + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##")
                        + " 关卡状态=" + (sm2 != null ? ((int)sm2.CurrentLevelState).ToString() : "?")
                        + " 相机=" + (Camera.main != null ? Camera.main.transform.position.ToString("0.0") : "无"));
                    return true;
                }
                case "DLC旗子": return SetDlcFlags(st);
                case "冻结": return Freeze(st);
                case "子弹位置": return DumpBulletPositions(st);
                case "敌清单": return DumpEnemies(st);
                case "视觉基线": return VisualBaseline(st);
                case "视觉比对": return VisualCompare(st);
                case "区域探测": RegionProbe.Dump(); 记("  → 区域探测已写入日志"); return true;
                case "自定义扫描": CustomProbe.Dump(st != null && st["过滤"] != null ? st["过滤"].ToString() : null); 记("  → 自定义扫描已写入日志"); return true;
                case "调用": return ReflectCall.Run(st, 记);
                case "造怪": return SpawnEnemiesNow(st);
                case "快进找敌": return FastFindEnemies(st);
                case "等粒子":  return WaitParticles(st);
                case "截图":    return DoScreenshot(st);
                case "UI元素":  return DumpUI(st);
                case "UI文字":  return DumpUIText(st);
                case "UI树":    return DumpUITree(st);
                case "移鼠标":  return MoveMouseTo(st);
                case "真实按键": return RealKey(st);
                case "滚轮":    return ScrollWheel(st);
                case "设字段":  return SetFieldByReflection(st);
                case "读字段":  return ReadFieldByName(st);
                case "UI隐藏":  return HideUI(st);
                case "倍速自定义": {
                    // 直接写 Time.timeScale，模拟"游戏之外"的倍速（Hakuran 的 F1/F2/F3 = 5/10/40 倍）。
                    // 走游戏按钮的倍速用「倍速」，这条是另一条路，用来验存读档会不会把它写回去。
                    float want2 = st != null && st["值"] != null ? (float)st["值"] : 40f;
                    UnityEngine.Time.timeScale = want2;
                    记("  → 倍速自定义 timeScale=" + UnityEngine.Time.timeScale.ToString("0.##")
                        + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##"));
                    return true;
                }
                case "挪塔": {
                    // 把某类塔搬到指定位置（省略就到最近的刷怪点上）。纯测试用：
                    // 有些塔只在特定层上能索敌（法术塔 attackLayer=Enemy|EnemyWall），
                    // 站远了永远 目标=null，靠它才测得出来。
                    string ty = S(st, "类型");
                    float tx = st != null && st["x"] != null ? (float)st["x"] : float.NaN;
                    float tyy = st != null && st["y"] != null ? (float)st["y"] : float.NaN;
                    Tower pick = null;
                    foreach (var t4 in UnityEngine.Object.FindObjectsOfType<Tower>())
                    {
                        if (t4 == null) continue;
                        if (t4.GetType().Name == ty || t4.name.Replace("(Clone)", "").Trim() == ty) { pick = t4; break; }
                    }
                    if (pick == null) { 记("  !! 挪塔：找不到 " + ty); return true; }
                    if (float.IsNaN(tx) || float.IsNaN(tyy))
                    {
                        float best = float.MaxValue; Vector3 bestPos = pick.transform.position;
                        foreach (var sp2 in UnityEngine.Object.FindObjectsOfType<EnemySpawnpoint>())
                        {
                            if (sp2 == null) continue;
                            float d = ((Vector2)sp2.transform.position - (Vector2)pick.transform.position).sqrMagnitude;
                            if (d < best) { best = d; bestPos = sp2.transform.position; }
                        }
                        tx = bestPos.x; tyy = bestPos.y;
                    }
                    var from = pick.transform.position;
                    pick.transform.position = new Vector3(tx, tyy, from.z);
                    记("  → 挪塔 " + ty + " (" + from.x.ToString("0.0") + "," + from.y.ToString("0.0") + ") → (" + tx.ToString("0.0") + "," + tyy.ToString("0.0") + ")");
                    return true;
                }
                case "塔目录": {
                    // 列出这个关卡「能建哪些塔」：CurrentTowerList 里的 prefab 名 + TowerData 显示名。
                    // 查自定义塔 mod 有没有真的注册进来、以及该用哪个名字去 造塔。
                    var gd = Singleton<GameDataManager>.Instance;
                    if (gd == null) { 记("  !! 塔目录：没有 GameDataManager"); return true; }
                    var list2 = gd.CurrentTowerList;
                    var sb4 = new System.Text.StringBuilder();
                    int n2 = 0;
                    if (list2 != null)
                        foreach (var pf in list2)
                        {
                            if (pf == null) continue;
                            n2++;
                            var tw2 = pf.GetComponent<Tower>();
                            string nm = tw2 != null && tw2.TowerData != null ? tw2.TowerData.towerName : "?";
                            if (n2 <= 80) sb4.Append(" | " + pf.name + "(" + (tw2 != null ? tw2.GetType().Name : "-") + "," + nm + ")");
                        }
                    记("  [塔目录] 本关可建 共" + n2 + "个" + sb4.ToString());
                    // 玩家全局解锁表（playerTowers）：自定义塔 mod 多半往这里注册，
                    // 关卡有 lockMode 时 CurrentTowerList 会把它们过滤掉，看这里才知道有没有注册进来。
                    var owns = gd.playerTowers;
                    var sb6 = new System.Text.StringBuilder();
                    int n6 = 0;
                    if (owns != null)
                        foreach (var pf2 in owns)
                        {
                            if (pf2 == null) continue;
                            n6++;
                            if (n6 <= 80) sb6.Append(" | " + pf2.name + "(" + (pf2.GetComponent<Tower>() != null ? pf2.GetComponent<Tower>().GetType().Name : "-") + ")");
                        }
                    记("  [塔目录] 全局解锁 共" + n6 + "个" + sb6.ToString());
                    return true;
                }
                case "时刻":    return DumpClock(st);
            case "按键":    return SendKey(st);
                case "模拟F9":  return SimulateF9(st);
            case "卡槽":    return DumpBuildCooldowns(st);
            case "音频核对": return DumpAudioAll();
            case "悬停提示": return FakeHoverTip(st);
            case "试音效": return TryPlayOneSfx();
            case "主音量修复": return RepairMaster();
            case "卡槽冷却": return SeedBuildCooldown(st);
                case "放开看护": LevelSaveMod.Patches.HoldReleaseApi.ReleaseForTest(); 记("  → 已放开停表看护"); return true;
                case "塔清单": return ListTowersNow(st);
                case "卡槽清单": return DumpCardSlots(st);
                case "卡槽设": return SetCardSlots(st);
                case "选中塔": return SelectTower(st);
                case "清选中": return ClearSelection();
                case "选中清单": return DumpSelection(st);
                case "拖尾试": return TrailProbe(st);
                case "弹结构": return DumpBulletTree(st);
                case "弹时钟": return DumpBulletClocks(st);
                case "敌诊断": return DumpEnemyMotion(st);
                case "导出诊断": 记("  → 诊断包: " + LevelSaveMod.Core.DiagExport.Run(I(st, "槽位", LevelSaveMod.Core.Hotkey.Slot))); return true;
                case "强制结算": {
                    var ls0 = Singleton<LevelStateManager>.Instance;
                    if (ls0 == null) { 记("  !! 没有 LevelStateManager"); return true; }
                    string w0 = S(st, "状态");
                    var before0 = ls0.CurrentLevelState;
                    ls0.CurrentLevelState = (w0 == "Win") ? LevelState.Win : LevelState.Lose;
                    记("  → 强制结算：" + before0 + " → " + ls0.CurrentLevelState);
                    return true;
                }
                case "弹字段": return DumpBulletFloats(st);
                case "弹龄": return DumpBulletAge(st);
                case "协程嵌套": return StartNestedRoutine(st);
                case "协程局部": return StartLocalProbe(st);
                case "委托自检": return DelegateSelfCheck(st);
                case "塔名表": return DumpTowerNames(st);
                case "资源清单": return DumpResources(st);
                case "资源设": return SetResourceField(st);
                case "静态清单": return DumpStaticFields(st);
                case "静态自检": return StaticSelfCheck(st);
                case "协程清单": return ListCoroutines(st);
                case "协程测试": return StartTestCoroutine(st);
                case "协程探针": {
                    CoroutineProbe.Enabled = I(st, "开", 1) != 0;
                    记("  → 协程探针 " + (CoroutineProbe.Enabled ? "开" : "关"));
                    return true;
                }
                case "刷怪表": return DumpSpawnTimes(st);
                case "选包就绪": return WaitMapModReady(st);
                case "查名": return SearchByName(st);
                case "关剧情": return CloseStoryPanel(st);
                case "弹窗清单": return ListPopups(st);
                case "分辨率": {
                    int w = I(st, "宽", 1280), h = I(st, "高", 720);
                    bool full = st != null && st["全屏"] != null && (bool)st["全屏"];
                    Screen.SetResolution(w, h, full ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed);
                    // 游戏自己可能锁了垂直同步/30 帧，录像时先解开，否则连拍再快也只有 30fps
                    int cap = I(st, "帧率上限", 0);
                    if (cap > 0)
                    {
                        QualitySettings.vSyncCount = 0;
                        Application.targetFrameRate = cap;
                    }
                    记("  → 游戏分辨率设为 " + w + "x" + h + " 窗口化=" + (!full)
                        + (cap > 0 ? (" 帧率上限=" + cap + " vsync=0") : ""));
                    return true;
                }
                case "随机抽样": 记("  [随机抽样] " + LevelSaveMod.Core.RngState.Sample(I(st, "次数", 8))); return true;
                case "随机置位": {
                    int seed = I(st, "种子", 12345);
                    UnityEngine.Random.InitState(seed);
                    记("  [随机置位] InitState(" + seed + ") state=" + LevelSaveMod.Core.RngState.Capture());
                    return true;
                }
                case "权重掷骰": {
                    // 模拟制图圈那种"同一权重值，掷出来的组合可能不同"的抽法：掷 3 次 0/1，报三次之和
                    int n = I(st, "轮", 6);
                    var sb = new System.Text.StringBuilder();
                    sb.Append("state=").Append(LevelSaveMod.Core.RngState.Capture()).Append(" 组合=");
                    for (int r = 0; r < n; r++)
                    {
                        int sum = 0;
                        var bits = new System.Text.StringBuilder();
                        for (int k = 0; k < 3; k++)
                        {
                            int v = UnityEngine.Random.Range(0, 2);
                            bits.Append(v);
                            sum += v;
                        }
                        if (r > 0) sb.Append(' ');
                        sb.Append(bits).Append("=>").Append(sum);
                    }
                    sb.Append(" 之后state=").Append(LevelSaveMod.Core.RngState.Capture());
                    记("  [权重掷骰] " + sb.ToString());
                    return true;
                }
                case "连拍": return BurstStart(st);
                case "连拍停": return BurstStop();
                case "逐帧图": {
                    _shotTotal = I(st, "帧", 30);
                    _shotFrames = _shotTotal;
                    _shotPrefix = S(st, "前缀");
                    if (string.IsNullOrEmpty(_shotPrefix)) _shotPrefix = "帧";
                    var dir = Path.Combine(Application.persistentDataPath, "_帧图");
                    Directory.CreateDirectory(dir);
                    _shotPath = Path.Combine(dir, _shotPrefix + "_");
                    _shotJsonl = Path.Combine(dir, _shotPrefix + ".jsonl");
                    try { if (File.Exists(_shotJsonl)) File.Delete(_shotJsonl); } catch { }
                    记("  → 开始逐帧截图 " + _shotTotal + " 帧 → " + dir + Path.DirectorySeparatorChar + _shotPrefix + "_XXXX.png");
                    return true;
                }
                case "敌逐帧":
                    _watchFrames = I(st, "帧", 30);
                    _watchSeen.Clear();
                    记("  → 开始逐帧观察敌人 " + _watchFrames + " 帧");
                    return true;
                case "调用静态": return InvokeStatic(st);
                case "静态字典": return StaticDictionaryProbe(st);
                case "节点升级": return NodeUpgrade(st);
                case "塔自定义数据": return DumpTowerCustomData(st);
                case "字幕清单": {
                    LevelSaveMod.Core.UISnapshot.CaptureBroadcasts();   // 采集器自带日志：文本/可见/alpha/播放中
                    记("  [字幕清单] 已采集当前字幕状态（见 [UI] 字幕采集 行）");
                    return true;
                }
                case "战绩": {
                    var lm2 = Singleton<LevelDataManager>.Instance;
                    if (lm2 == null) { 记("  !! 战绩：没有 LevelDataManager"); return true; }
                    int live = 0;
                    foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>()) if (e != null) live++;
                    记("  [战绩] 击杀=" + IntFieldOf(lm2, "EnemyKillCount")
                        + " 资源=$" + IntFieldOf(lm2, "Money") + " 岩石=" + IntFieldOf(lm2, "Rock")
                        + " 场上敌=" + live + " 天=" + Singleton<LevelTimeManager>.Instance.CurrentDay
                        + " timeScale=" + Time.timeScale.ToString("0.##"));
                    return true;
                }
                case "塔数": {
                    var all = UnityEngine.Object.FindObjectsOfType<Tower>();
                    int n = 0, pb = 0;
                    foreach (var t in all)
                    {
                        if (t == null || HierarchyBuilder.IsTemplate(t)) continue;
                        n++;
                        if (t.gameObject.name.StartsWith("PoisonBomb")) pb++;
                    }
                    记("  [塔数 " + S(st, "名") + "] 共 " + n + " 座（PoisonBomb=" + pb + "）帧=" + Time.frameCount);
                    return true;
                }
                case "敌人清单": return ListEnemiesNow(st);
                case "敌体检": return CheckEnemiesNow(st);
                case "找怪": return FindEnemyAssets(st, false);
                case "关卡怪表": return DumpLevelEnemyTables(st);
                case "敌数据表": return DumpEnemyDataAssets(st);
                case "造芒果": return SpawnModEnemyByType(st);
                case "造怪_指定": return FindEnemyAssets(st, true);
                case "关弹窗": return CloseModalsByCode(st);
                case "清面板": return HideOverlayPanels(st);
                case "列UI": return ListUiPanels(st);
                case "塔设定": return SetTowerState(st);
                case "超级塔": return BuildSuperTower(st);
                case "塔增益": return BuffTowers(st);
                case "设塔态": return SetTowerTimer(st);
                case "音乐状态": return DumpAudio(st);
            case "删槽": return DeleteSlotStep(st);
            case "选卡状态": return DumpLockMode(st);
            case "界面核对": return DumpPanels(st);
            case "点击核对": return DumpClickBlockers(st);
            case "进地图": return GotoMapScene(st);
            case "章节表": return DumpChapters(st);
            case "卡住静默载入": return StallQuietDone(st);
            case "相机位": return LogCamera(st);
            case "相机移": return MoveCamera(st);
                case "开战_代码": return StartLevelByCode(st);
                case "跳时间": {
                    var tm = Singleton<LevelTimeManager>.Instance;
                    if (tm == null) { 记("  !! 跳时间：没有 LevelTimeManager"); return true; }
                    float want = st != null && st["秒"] != null ? (float)st["秒"] : 0f;
                    int day = st != null && st["天"] != null ? (int)st["天"] : 0;
                    float before = tm.CurrentSecond;
                    if (day > 0) tm.CurrentDay = day;
                    tm.CurrentSecond = want;
                    tm.CheckTimeState();
                    tm.TimeUpdate();
                    记("  → 跳时间 " + before.ToString("0.0") + " → " + tm.CurrentSecond.ToString("0.0")
                        + "s  天=" + tm.CurrentDay + " " + tm.TimeState);
                    return true;
                }
                case "组件诊断": CustomProbe.DumpComponent(st != null && st["名"] != null ? st["名"].ToString() : ""); 记("  → 组件诊断 " + (st != null && st["名"] != null ? st["名"].ToString() : "")); return true;
                case "等还原": return WaitSlotRestore();
                case "回菜单": return BackToMenu();
                case "窗口批量": { bool on = st["开"] == null || (bool)st["开"]; LevelSaveMod.UI.SlotWindow.SetBatchForTest(on); 记("  → 批量模式=" + (on ? "开" : "关")); return true; }
                case "窗口行": 记("  [窗口行] " + LevelSaveMod.UI.SlotWindow.RowsForTest()); return true;
                case "快速存档": 记("  → " + LevelSaveMod.Core.Hotkey.QuickSaveForTest()); return true;
                case "槽位名规则": 记("  [槽位名规则] " + LevelSaveMod.Core.SaveSlot.NamingRuleForTest(I(st, "槽位", 999))); return true;
                case "槽位标题": {
                    int sl = I(st, "槽位", 999);
                    var m = LevelSaveMod.Core.SaveSlot.ReadMeta(sl);
                    记("  [槽位标题] slot=" + sl + " 名=" + (m == null ? "（无）" : "「" + m.Name + "」")
                        + (m == null ? "" : " 自定义=" + (m.CustomName ? "是" : "否") + " 关=" + m.LevelNo + "/" + m.LevelTitle + " 难度=" + m.Difficulty));
                    return true;
                }
                case "窗口缺mod": 记("  [窗口缺mod] " + LevelSaveMod.UI.SlotWindow.MissingUiForTest()); return true;
                case "缺mod悬停": 记("  [缺mod悬停] " + LevelSaveMod.UI.SlotWindow.HoverMissingUiForTest()); return true;
                case "缺mod悬停进": LevelSaveMod.UI.SlotWindow.HoverChipForTest(true); 记("  [缺mod悬停] 鼠标进入红字"); return true;
                case "缺mod悬停出": LevelSaveMod.UI.SlotWindow.HoverChipForTest(false); 记("  [缺mod悬停] 鼠标离开红字"); return true;
                case "缺mod悬停态": 记("  [缺mod悬停] " + LevelSaveMod.UI.SlotWindow.HoverStateForTest()); return true;
                case "缺mod详情开": LevelSaveMod.UI.SlotWindow.OpenMissingDetailForTest(); 记("  [缺mod详情] " + LevelSaveMod.UI.SlotWindow.MissingDetailUiForTest()); return true;
                case "缺mod详情": 记("  [缺mod详情] " + LevelSaveMod.UI.SlotWindow.MissingDetailUiForTest()); return true;
                case "缺mod详情关": LevelSaveMod.UI.SlotWindow.HideMissingDetailForTest(); 记("  [缺mod详情] 已按返回关闭"); return true;
                case "缺mod按Esc": 记("  [缺mod详情] Esc 关闭=" + (LevelSaveMod.UI.SlotWindow.EscCloseForTest() ? "成功" : "弹窗没开")); return true;
                case "缺mod返回悬停": 记("  [缺mod详情] " + LevelSaveMod.UI.SlotWindow.BackHoverForTest(st != null && st["开"] != null ? (bool)st["开"] : true)); return true;
                case "地图目录": 记("  [地图目录] " + LevelSaveMod.Core.地图目录.DumpForTest() + " | " + LevelSaveMod.Core.地图目录.LiveForTest()); return true;
                case "关卡清单": return ListGroupsDetailed();
                case "窗口开": LevelSaveMod.UI.SlotWindow.OpenIfClosed(); 记("  → 存档窗口已开"); return true;
                case "造塔类": {
                    // 按"组件类型名"造塔：塔名是中文，按名字挑不准（MegaCastTower=极引导轨塔, WitchTower=法术塔）
                    var j2 = new Newtonsoft.Json.Linq.JObject();
                    j2["数"] = st != null && st["数"] != null ? (int)st["数"] : 1;
                    j2["级"] = st != null && st["级"] != null ? (int)st["级"] : 1;
                    j2["类型"] = st != null && st["类型"] != null ? st["类型"].ToString() : "";
                    j2["近敌"] = st != null && st["近敌"] == null ? true : (st["近敌"] != null && (bool)st["近敌"]);
                    if (st != null && st["近刷怪点"] != null) j2["近刷怪点"] = (bool)st["近刷怪点"];
                    return BuildTowers(j2);
                }
                case "子弹详情": {
                    var blts = UnityEngine.Object.FindObjectsOfType<Bullet>();
                    var sb2 = new System.Text.StringBuilder();
                    sb2.Append("[子弹详情] 共" + blts.Length + " 颗");
                    int shown = 0;
                    foreach (var bt in blts)
                    {
                        if (bt == null || shown >= 12) continue;
                        shown++;
                        var p = bt.transform.position;
                        sb2.Append(" ｜" + bt.GetType().Name + "@(" + p.x.ToString("0.00") + "," + p.y.ToString("0.00")
                            + ") rotZ=" + bt.transform.eulerAngles.z.ToString("0.0"));
                        foreach (var cp in bt.GetComponents<Component>())
                        {
                            if (cp == null) continue;
                            var tn = cp.GetType().Name;
                            if (tn == "Transform" || tn.EndsWith("Renderer") || tn == "SpriteRenderer") continue;
                            var fields = new List<string>();
                            foreach (var fl in cp.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                            {
                                var ft = fl.FieldType;
                                if (!(ft.IsPrimitive || ft.IsEnum || ft == typeof(string))) continue;
                                object v = null;
                                try { v = fl.GetValue(cp); } catch { continue; }
                                if (v == null) continue;
                                string sv = v.ToString();
                                if (sv == "0" || sv == "False" || sv == "" ) continue;
                                fields.Add(fl.Name + "=" + sv);
                            }
                            if (fields.Count > 0) sb2.Append(" {" + tn + ": " + string.Join(",", fields) + "}");
                        }
                    }
                    记(sb2.ToString());
                    return true;
                }
                case "造特效": {
                    // 直接叫游戏的 VFX 入口放一个一次性特效（默认 damageVFX，就是法术塔那个旋转十字架）
                    var vfxm = Singleton<VFXManager>.Instance;
                    if (vfxm == null || vfxm.VFXData == null) { 记("  !! 造特效：没有 VFXManager"); return true; }
                    string fldName = st != null && st["字段"] != null ? st["字段"].ToString() : "damageVFX";
                    var fld = typeof(VFXConfig).GetField(fldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    var prefab = fld != null ? fld.GetValue(vfxm.VFXData) as GameObject : null;
                    if (prefab == null)
                    {
                        // VFXConfig 里没有就找"塔组件上的同名字段"（法术塔的 damageVFX 就长在 WitchTower 上）
                        foreach (var tw in UnityEngine.Object.FindObjectsOfType<Tower>())
                        {
                            if (tw == null) continue;
                            var tf = tw.GetType().GetField(fldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                            if (tf == null) continue;
                            prefab = tf.GetValue(tw) as GameObject;
                            if (prefab != null) { 记("  → 造特效：从 " + tw.GetType().Name + "." + fldName + " 取到 prefab"); break; }
                        }
                    }
                    if (prefab == null) { 记("  !! 造特效：VFXData." + fldName + " 与塔上同名字段都取不到 prefab"); return true; }
                    var cam = UnityEngine.Object.FindObjectOfType<Camera>();
                    Vector3 pos = cam != null ? cam.transform.position + new Vector3(1f, 1f, 6f) : Vector3.zero;
                    vfxm.InitVFX(prefab, pos, Vector2.right);
                    记("  → 造特效 " + fldName + "=" + prefab.name + " @ " + pos);
                    return true;
                }
                case "等特效": {
                    // 等到"打了标记的一次性特效"真的出现在场上，然后立刻冻结 —— 特效寿命很短，
                    // 不冻住根本来不及存档（法术塔的十字架就是这样）。
                    float cap2 = st != null && st["上限秒"] != null ? (float)st["上限秒"] : 25f;
                    int cnt2 = LevelSaveMod.Core.VfxSpawnRegistry.MarkedRoots().Count;
                    if (cnt2 > 0)
                    {
                        try { Singleton<LevelStateManager>.Instance.SetTimeScale(0f); } catch { }
                        记("  → 等特效：出现 " + cnt2 + " 个 → 已冻结 timeScale=" + UnityEngine.Time.timeScale.ToString("0.##"));
                        return true;
                    }
                    if (_stepStart <= 0f) _stepStart = _now;
                    if (_now - _stepStart > cap2) { 记("  !! 等特效超时（" + cap2 + " 秒）标记数=0"); return true; }
                    return false;
                }
                case "一次性特效": {
                    // 先报"打过标记的特效根"（VFXManager.InitVFX 产出的那些），
                    // 再报场上的非粒子网格对象 —— 粒子类的只有前者看得见。
                    var roots3 = LevelSaveMod.Core.VfxSpawnRegistry.MarkedRoots();
                    var sb5 = new System.Text.StringBuilder();
                    for (int i = 0; i < roots3.Count && i < 10; i++)
                        sb5.Append(" | " + roots3[i].name.Replace("(Clone)", "") + "@(" +
                            roots3[i].transform.position.x.ToString("0.0") + "," + roots3[i].transform.position.y.ToString("0.0") + ")");
                    记("  [特效标记] 共" + roots3.Count + "个" + sb5.ToString());
                    int n = 0; var sb3 = new System.Text.StringBuilder();
                    foreach (var mr in UnityEngine.Object.FindObjectsOfType<MeshRenderer>())
                    {
                        if (mr == null || !mr.gameObject.activeInHierarchy) continue;
                        var go = mr.gameObject;
                        if (go.GetComponent<ParticleSystem>() != null || go.GetComponentInChildren<LineVFX>(true) != null) continue;
                        if (go.GetComponent<Tower>() != null || go.GetComponent<Enemy>() != null || go.GetComponent<Bullet>() != null) continue;
                        n++;
                        if (n <= 10) sb3.Append(" | " + go.name.Replace("(Clone)", "") + "@(" + go.transform.position.x.ToString("0.0") + "," + go.transform.position.y.ToString("0.0") + ") rotZ=" + go.transform.eulerAngles.z.ToString("0") + " scale=" + go.transform.localScale.x.ToString("0.00"));
                    }
                    记("  [一次性特效] 共" + n + sb3.ToString());
                    return true;
                }
                case "造线": {
                    // 直接叫游戏自己的特效入口拉一条线：用来验证"卡住的线会不会被保险丝收回池子"
                    var vfx = Singleton<VFXManager>.Instance;
                    if (vfx == null || vfx.VFXData == null || vfx.VFXData.lineVFX == null) { 记("  !! 造线：没有 VFXData.lineVFX"); return true; }
                    var camx = Singleton<CameraManager>.Instance != null ? UnityEngine.Object.FindObjectOfType<Camera>() : null;
                    Vector3 a = camx != null ? (Vector3)camx.transform.position + new Vector3(-2f, 0f, 5f) : new Vector3(0f, 0f, 0f);
                    Vector3 b2 = a + new Vector3(8f, 3f, 0f);
                    float delay = st != null && st["延迟"] != null ? (float)st["延迟"] : -0.01f;
                    float dur = st != null && st["显示"] != null ? (float)st["显示"] : 5f;
                    vfx.InitLineVFX(vfx.VFXData.lineVFX, a, b2, delay, dur, 0.03f, 0.15f);
                    记("  → 造线 延迟=" + delay + " 显示=" + dur + "（" + a + " → " + b2 + "）");
                    return true;
                }
                case "卡线": {
                    // 把场上每条线强行钉在 phrase=1（等补间回调的那一刻）——等价于读档后遗留的坏状态
                    var fld = HarmonyLib.AccessTools.Field(typeof(LineVFX), "phrase");
                    int nstuck = 0;
                    foreach (var lv in UnityEngine.Object.FindObjectsOfType<LineVFX>())
                    {
                        if (lv == null) continue;
                        fld?.SetValue(lv, 1); nstuck++;
                    }
                    记("  → 已把 " + nstuck + " 条线钉在 phrase=1（保险丝应在 1.5 秒后收回）");
                    return true;
                }
                case "光束": {
                    var lvs = UnityEngine.Object.FindObjectsOfType<LineVFX>();
                    var sb = new System.Text.StringBuilder();
                    int active = 0;
                    var fld = HarmonyLib.AccessTools.Field(typeof(LineVFX), "phrase");
                    foreach (var lv in lvs)
                    {
                        if (lv == null) continue;
                        var lr = lv.GetComponent<LineRenderer>();
                        bool vis = lr != null && lr.positionCount > 0 && lv.gameObject.activeInHierarchy;
                        if (vis) active++;
                        sb.Append(" | " + lv.gameObject.name + (vis ? "(可见)" : "(隐藏)") + " phrase=" + (fld != null ? fld.GetValue(lv) : "?"));
                    }
                    记("  [光束] 共" + lvs.Length + " 可见=" + active + sb.ToString());
                    return true;
                }
                case "复制槽位": {
                    int from = st != null && st["从"] != null ? (int)st["从"] : 0;
                    int to = st != null && st["到"] != null ? (int)st["到"] : 0;
                    bool okc = LevelSaveMod.Core.SaveSlot.CopySlot(from, to);
                    记("  → 复制 slot " + from + " → " + to + " 成功=" + okc);
                    return true;
                }
                case "窗口选中": {
                    var arr = st["槽位"] as JArray;
                    var list = new List<int>();
                    if (arr != null) foreach (var t in arr) list.Add((int)t);
                    LevelSaveMod.UI.SlotWindow.SelectForTest(list.ToArray());
                    记("  → 已选中 " + list.Count + " 个存档: " + string.Join(",", list));
                    return true;
                }
                case "窗口选行": {
                    int sl3 = I(st, "槽位", -1);
                    bool ok3 = LevelSaveMod.UI.SlotWindow.SelectSingleForTest(sl3);
                    记("  → 选中行 slot=" + sl3 + " " + (ok3 ? "成功" : "列表里没有这一格"));
                    return true;
                }
                case "窗口勾选悬停": { int w = I(st, "框", 0); LevelSaveMod.UI.SlotWindow.HoverBoxForTest(w); 记("  → 勾选框悬停=" + w); return true; }
                case "窗口覆盖": { string tx = st["文本"] != null ? st["文本"].ToString() : null; string tc = st["打"] != null ? st["打"].ToString() : "Z"; 记("  → " + LevelSaveMod.UI.SlotWindow.OverwriteForTest(I(st, "框", 0), st["开"] != null && (bool)st["开"], tx, I(st, "光标", 0), tc)); return true; }
                case "窗口输入": { string tx = st["文本"] != null ? st["文本"].ToString() : null; 记("  → " + LevelSaveMod.UI.SlotWindow.InputForTest(I(st, "框", 0), tx)); return true; }
                case "窗口耗时": { 记("  → " + LevelSaveMod.UI.SlotWindow.TimingForTest()); return true; }
                case "窗口回顶": { LevelSaveMod.UI.SlotWindow.ScrollTopForTest(); 记("  → 已按回到顶部"); return true; }
                case "窗口顶部悬停": { 记("  → " + LevelSaveMod.UI.SlotWindow.TopHoverForTest(I(st, "序号", 0))); return true; }
                case "窗口新建": { 记("  → " + LevelSaveMod.UI.SlotWindow.NewSlotForTest()); return true; }
                case "窗口进入": { LevelSaveMod.UI.SlotWindow.EnterForTest(); 记("  → 已按进入存档"); return true; }
                case "窗口全选": { LevelSaveMod.UI.SlotWindow.ToggleAllForTest(); 记("  → 已点全选"); return true; }
                case "窗口自检": { 记("  → " + LevelSaveMod.UI.SlotWindow.UiStateForTest()); return true; }
                case "窗口写入悬停": { 记("  → " + LevelSaveMod.UI.SlotWindow.WriteHoverForTest(I(st, "按钮", 0))); return true; }
            case "窗口底部悬停": { string r = LevelSaveMod.UI.SlotWindow.FooterHoverForTest(I(st, "按钮", 2)); 记("  → " + r); return true; }
                case "窗口搜索悬停": { LevelSaveMod.UI.SlotWindow.HoverSearchForTest(st["开"] == null || (bool)st["开"]); 记("  → 搜索框悬停"); return true; }
                case "窗口排序": { string r = LevelSaveMod.UI.SlotWindow.SortForTest(); 记("  → " + r); return true; }
                case "窗口进度": { string r = LevelSaveMod.UI.SlotWindow.ProgressForTest(); 记("  → " + r); return true; }
                case "窗口按键": { string r = LevelSaveMod.UI.SlotWindow.ArrowForTest(I(st, "方向", 1), I(st, "次数", 1)); 记("  → " + r); return true; }
                case "窗口确认悬停": { int w = I(st, "按钮", 1); LevelSaveMod.UI.SlotWindow.HoverConfirmForTest(w); 记("  → 确认框按钮悬停=" + w); return true; }
                case "窗口悬停": { int r = I(st, "行", 0); LevelSaveMod.UI.SlotWindow.HoverRowForTest(r); 记("  → 悬停行=" + r); return true; }
                case "窗口搜索": { string q = st["文本"] != null ? st["文本"].ToString() : ""; LevelSaveMod.UI.SlotWindow.SetSearchForTest(q); 记("  → 搜索框=" + (q.Length == 0 ? "（空）" : q)); return true; }
                case "窗口单选": { int sl = I(st, "槽位", 0); bool ok = LevelSaveMod.UI.SlotWindow.SelectSingleForTest(sl); 记("  → 选中 SLOT " + sl + " = " + ok); return true; }
                case "窗口确认": LevelSaveMod.UI.SlotWindow.ConfirmForTest(I(st, "数量", 1)); 记("  → 已弹出删除确认框"); return true;
                case "窗口删除": LevelSaveMod.UI.SlotWindow.DeleteClickedForTest(); 记("  → 已点删除（弹确认框）"); return true;
                case "窗口确认是": LevelSaveMod.UI.SlotWindow.ConfirmYesForTest(); 记("  → 已按「是」，执行删除"); return true;
                case "窗口勾选": {
                    var arr2 = st["槽位"] as JArray;
                    var l2 = new List<int>();
                    if (arr2 != null) foreach (var t in arr2) l2.Add((int)t);
                    LevelSaveMod.UI.SlotWindow.SelectForTest(l2.ToArray());
                    记("  → 批量勾选 " + l2.Count + " 个: " + string.Join(",", l2));
                    return true;
                }
                case "关窗口": LevelSaveMod.UI.SlotWindow.CloseIfOpen(); 记("  → 请求关窗（淡出中）"); return true;
                case "开窗口": LevelSaveMod.UI.SlotWindow.Toggle(); 记("  → 存档窗口 = " + (LevelSaveMod.UI.SlotWindow.IsOpen ? "开" : "关")); return true;
                case "窗口存位": return WindowSave();
                case "窗选":   return WindowSelect(st);
                case "窗口状态": return WindowState();
case "行宽":   return RowWidths();
case "关卡组": return ListLevelGroups();
case "无敌":   return GodMode(st);
                case "窗读":   return WindowRead(st);
                case "改版本": return PatchMetaVersion(st);
                case "窗口截图": return ShotToFile(st);
                case "比对":   return DoCompare();
                case "采样":   { 记("  [采样 " + S(st, "名") + "] " + Now()); return true; }
                case "记基线": return DoBaseline();
                case "断言":   return DoAssert(st);
                case "退出":   记("  → 请求退出"); Finish("主动退出"); return true;
                default:
                    记("  !! 未识别的动作「" + act + "」");
                    _fail++;
                    return true;
            }
        }

        // 通用：按类型名调一个静态方法（可选读回几个静态属性的值）。地图包这类"必须在界面上选"的东西，
        // 用它在游戏内直接替你把选择做掉，不碰鼠标。
        static bool _invoked;

        static bool InvokeStatic(JObject st)
        {
            _invoked = false;
            var typeN = S(st, "类型"); var methodN = S(st, "方法"); var arg = S(st, "参数");
            if (string.IsNullOrEmpty(typeN) || string.IsNullOrEmpty(methodN)) { 记("  !! 调用静态：要给 类型= 方法="); return true; }
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")) continue;
                Type t = null;
                try { t = asm.GetType(typeN); } catch { }
                if (t == null)
                {
                    Type[] ts; try { ts = asm.GetTypes(); } catch { ts = null; }
                    if (ts != null)
                        t = ts.FirstOrDefault(x => x.Name == typeN)
                            ?? ts.FirstOrDefault(x => x.FullName != null && x.FullName.EndsWith("." + typeN));
                }
                if (t == null) continue;
                foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name != methodN) continue;
                    object[] args;
                    var ps = m.GetParameters();
                    if (ps.Length == 0) args = new object[0];
                    else
                    {
                        // 多参数：参数 可以写成数组，也可以用 ｜ 或 | 分隔的单串
                        string[] parts = null;
                        var jarr = st["参数"] as JArray;
                        if (jarr != null) parts = jarr.Select(x => x == null ? "" : x.ToString()).ToArray();
                        else if (!string.IsNullOrEmpty(arg)) parts = arg.Split('|');
                        if (parts == null || parts.Length != ps.Length)
                        {
                            记("  !! 调用静态：" + methodN + " 需要 " + ps.Length + " 个参数，实际给了 " + (parts == null ? 0 : parts.Length) + " 个（用 参数数组，或 \"a|b\" 分隔）");
                            return true;
                        }
                        args = new object[ps.Length];
                        for (int ai = 0; ai < ps.Length; ai++)
                        {
                            var pt = ps[ai].ParameterType;
                            string raw = parts[ai].Trim();
                            if (pt == typeof(string)) args[ai] = raw;
                            else if (pt == typeof(float)) args[ai] = float.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
                            else if (pt == typeof(double)) args[ai] = double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
                            else if (pt == typeof(int)) args[ai] = int.Parse(raw);
                            else if (pt == typeof(bool)) args[ai] = raw == "true" || raw == "1";
                            else { 记("  !! 调用静态：" + methodN + " 第 " + (ai + 1) + " 个参数类型 " + pt.Name + " 暂不支持"); return true; }
                        }
                    }
                    object ret;
                    try { ret = m.Invoke(null, args); }
                    catch (System.Exception e) { 记("  !! 调用静态 " + typeN + "." + methodN + " 抛异常 " + (e.InnerException != null ? e.InnerException.GetType().Name + ": " + e.InnerException.Message : e.Message)); return true; }
                    string argText = st["参数"] is JArray ? string.Join("|", (st["参数"] as JArray).Select(x => x == null ? "" : x.ToString())) : (arg ?? "");
                    记("  [调用静态] " + typeN + "." + methodN + "(" + argText + ") → "
                        + (ret == null ? "null" : ret.ToString().Replace("\r", " ").Replace("\n", " / ")));
                    _invoked = true;
                    foreach (var pn in new[] { "HasSelectedMapMod", "IsBundleLoaded" })
                    {
                        var pr = t.GetProperty(pn, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pr == null) continue;
                        try { 记("    " + pn + " = " + pr.GetValue(null, null)); } catch { }
                    }
                    return true;
                }
                记("  !! 调用静态：类型 " + typeN + " 上没找到方法 " + methodN);
                return true;
            }
            记("  !! 调用静态：没找到类型 " + typeN);
            return true;
        }

        /// <summary>
        /// 给场上某座塔真的执行一次升级节点（走塔配置编辑器的 工具类.辅助类.执行节点升级），
        /// 用来造出「非空的升级历史 / 节点历史等级」样本，再验证存读档能不能带回来。
        /// 参数：序号（第几座塔，默认 0）/ 名（预制体名）/ 节点（节点ID，不给就取节点字典第一个键）。
        /// </summary>
        static bool NodeUpgrade(JObject st)
        {
            var towers = UnityEngine.Object.FindObjectsOfType<Tower>();
            int idx = I(st, "序号", 0);
            string want = S(st, "名");
            string wantType = S(st, "类型");
            Tower target = null;
            if (!string.IsNullOrEmpty(want))
            {
                foreach (var t in towers) if (t != null && t.TowerData != null && t.TowerData.towerName == want) { target = t; break; }
            }
            if (target == null && idx >= 0 && idx < towers.Length) target = towers[idx];
            if (target == null) { 记("  !! 节点升级：找不到目标塔（名=" + (want ?? "-") + " 序号=" + idx + " 场上塔=" + towers.Length + "）"); return true; }

            var GetDataType = FindModType("塔预制体类");
            var helper = FindModType("辅助类", "工具类");
            if (GetDataType == null || helper == null) { 记("  !! 节点升级：找不到 塔预制体类 / 工具类.辅助类（编辑器没装？）"); return true; }

            object data;
            try
            {
                var gm = GetDataType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(m => m.Name == "获取塔自定义数据" && m.GetParameters().Length == 1);
                if (gm == null) { 记("  !! 节点升级：塔预制体类 上没有 获取塔自定义数据(Tower)"); return true; }
                data = gm.Invoke(null, new object[] { target });
            }
            catch (Exception e) { 记("  !! 节点升级：取自定义数据异常 " + e.GetType().Name + " " + e.Message); return true; }
            if (data == null) { 记("  !! 节点升级：自定义数据为 null"); return true; }

            var dt = data.GetType();
            var histF = FieldOf(dt, "升级历史");
            var dictF = FieldOf(dt, "节点字典");
            int histBefore = histF != null ? CountOfAny(histF.GetValue(data)) : -1;
            int dictCount = dictF != null ? CountOfAny(dictF.GetValue(data)) : -1;

            string nodeId = S(st, "节点");
            if (string.IsNullOrEmpty(nodeId) && dictF != null)
            {
                var od = dictF.GetValue(data) as System.Collections.IDictionary;
                if (od != null) foreach (var k in od.Keys) { nodeId = k as string; break; }
                if (string.IsNullOrEmpty(nodeId))
                {
                    var en = dictF.GetValue(data) as System.Collections.IEnumerable;
                    if (en != null) foreach (var kv in en) { var kp = kv.GetType().GetProperty("Key"); if (kp != null) { nodeId = kp.GetValue(kv) as string; break; } }
                }
            }
            if (string.IsNullOrEmpty(nodeId)) { 记("  !! 节点升级：该塔节点字典是空的（节点字典=" + dictCount + "）"); return true; }

            var em = helper.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "执行节点升级" && m.GetParameters().Length == 3);
            if (em == null) { 记("  !! 节点升级：辅助类 上没有 执行节点升级(3 参)"); return true; }
            object ret;
            try { ret = em.Invoke(null, new object[] { target, nodeId, false }); }
            catch (Exception e) { var ie = e.InnerException ?? e; 记("  !! 节点升级：执行异常 " + ie.GetType().Name + " " + ie.Message); return true; }

            int histAfter = histF != null ? CountOfAny(histF.GetValue(data)) : -1;
            记("  [节点升级] 塔=" + (target.TowerData != null ? target.TowerData.towerName : target.name) + " 级=" + target.Level
                + " 节点ID=" + nodeId + " 返回=" + (ret ?? "null") + " 升级历史 " + histBefore + "→" + histAfter + " 节点字典=" + dictCount);
            DumpNodeHistory("节点升级后");
            return true;
        }

        /// <summary>打印每个塔的「自定义数据.升级历史」，用来核对读档后历史节点列表还在不在。</summary>
        static bool DumpTowerCustomData(JObject st)
        {
            DumpNodeHistory(S(st, "名") ?? "自定义数据");
            return true;
        }

        static void DumpNodeHistory(string tag)
        {
            var GetDataType = FindModType("塔预制体类");
            if (GetDataType == null) { 记("  !! " + tag + "：找不到 塔预制体类"); return; }
            var gm = GetDataType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "获取塔自定义数据" && m.GetParameters().Length == 1);
            if (gm == null) { 记("  !! " + tag + "：没有 获取塔自定义数据"); return; }
            int n = 0;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null) continue;
                try
                {
                    var data = gm.Invoke(null, new object[] { t });
                    if (data == null) continue;
                    var histF = FieldOf(data.GetType(), "升级历史");
                    var hist = histF != null ? histF.GetValue(data) as System.Collections.IEnumerable : null;
                    int cnt = CountOfAny(hist);
                    if (cnt <= 0) continue;
                    var parts = new List<string>();
                    foreach (var e in hist)
                    {
                        if (e == null) continue;
                        var idF = FieldOf(e.GetType(), "节点标识符");
                        var lvF = FieldOf(e.GetType(), "等级");
                        parts.Add((idF != null ? idF.GetValue(e) : "?") + "@" + (lvF != null ? lvF.GetValue(e) : "?"));
                        if (parts.Count >= 6) break;
                    }
                    记("  [" + tag + "] 塔=" + (t.TowerData != null ? t.TowerData.towerName : t.name) + " 级=" + t.Level
                        + " 位=" + t.transform.position.ToString("0.##") + " 升级历史=" + cnt + " 条：" + string.Join(" ", parts.ToArray()));
                    n++;
                }
                catch { }
            }
            记("  [" + tag + "] 有升级历史的塔 " + n + " 座");
        }

        static FieldInfo FieldOf(Type t, string name)
        {
            for (var c = t; c != null; c = c.BaseType)
            {
                var f = c.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) return f;
            }
            return null;
        }

        static int CountOfAny(object o)
        {
            if (o == null) return -1;
            var p = o.GetType().GetProperty("Count");
            if (p == null) return -1;
            try { return (int)p.GetValue(o); } catch { return -1; }
        }

        static bool _类型加载异常已记;

        static Type FindModType(string name, string fullMustContain = null)
        {
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")) continue;
                Type[] ts;
                try { ts = asm.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e)
                {
                    // 一个类型签名引用了缺失类型时，GetTypes() 整体抛；此时仍要能遍历能加载的那些类型，
                    // 否则整个程序集被跳过（"没找到类型 主入口类" 就是这么来的）。
                    ts = e.Types;
                    if (ts == null) continue;
                    if (!_类型加载异常已记) { _类型加载异常已记 = true; var le = e.LoaderExceptions; 记("  [工具] 程序集 " + an + " 有类型加载失败（已降级为遍历可用类型）：" + (le != null && le.Length > 0 && le[0] != null ? le[0].Message : "?")); }
                }
                catch (Exception) { continue; }
                foreach (var t in ts) if (t != null && t.Name == name && (fullMustContain == null || (t.FullName != null && t.FullName.Contains(fullMustContain)))) return t;
            }
            return null;
        }

        // 往某个静态字典里写/读一项：用来验证"静态集合/字典"这条还原通道对具体类型也成立。
        static bool StaticDictionaryProbe(JObject st)
        {
            var type = S(st, "类型"); var field = S(st, "字段"); var act = S(st, "模式");   // 不能叫"动作"，那是步骤类型本身
            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(field)) { 记("  !! 静态字典：要给 类型= 字段="); return true; }
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")) continue;
                Type[] ts;
                try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types; } catch { continue; }
                foreach (var t in ts)
                {
                    if (t == null || t.Name != type) continue;
                    var f = t.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f == null) { 记("  !! 静态字典：类型 " + type + " 里没有字段 " + field); return true; }
                    var dict = f.GetValue(null) as System.Collections.IDictionary;
                    if (dict == null) { 记("  !! 静态字典：" + field + " 不是 IDictionary"); return true; }
                    if (act == "写")
                    {
                        var keyParts = S(st, "键").Split(',');
                        var argT = dict.GetType().GetGenericArguments();
                        object key;
                        if (argT.Length >= 1 && argT[0] == typeof(Vector2Int))
                        {
                            int kx = keyParts.Length > 0 ? int.Parse(keyParts[0]) : 0;
                            int ky = keyParts.Length > 1 ? int.Parse(keyParts[1]) : 0;
                            key = new Vector2Int(kx, ky);
                        }
                        else if (argT.Length >= 1 && argT[0] == typeof(int)) key = int.Parse(keyParts[0]);
                        else if (argT.Length >= 1 && argT[0] == typeof(string)) key = S(st, "键");   // 字符串键整串原样当键（例如 "ArrowTower_攻击_0"）
                        else { 记("  !! 静态字典：不认识的键类型 " + (argT.Length > 0 ? argT[0].Name : "?")); return true; }
                        float vy = float.Parse(S(st, "值"), System.Globalization.CultureInfo.InvariantCulture);
                        if (argT.Length >= 2 && argT[1] == typeof(float)) dict[key] = vy;
                        else if (argT.Length >= 2 && argT[1] == typeof(int)) dict[key] = (int)vy;
                        else { 记("  !! 静态字典：不认识的值类型 " + (argT.Length > 1 ? argT[1].Name : "?")); return true; }
                        记("  [静态字典-写] " + type + "." + field + "[" + S(st, "键") + "]=" + vy + " 现在共 " + dict.Count + " 项");
                        return true;
                    }
                    var sb = new StringBuilder();
                    sb.Append("  [静态字典-查] ").Append(type).Append('.').Append(field).Append(" 共 ").Append(dict.Count).Append(" 项：");
                    int n = 0;
                    foreach (System.Collections.DictionaryEntry e in dict) { if (n++ >= 8) break; sb.Append('{').Append(e.Key).Append('=').Append(e.Value).Append("} "); }
                    记(sb.ToString());
                    return true;
                }
            }
            记("  !! 静态字典：没找到类型 " + type);
            return true;
        }

        static int IntFieldOf(object o, string name)
        {
            if (o == null) return -1;
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) { try { return Convert.ToInt32(f.GetValue(o)); } catch { } }
                var pr = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (pr != null && pr.CanRead) { try { return Convert.ToInt32(pr.GetValue(o, null)); } catch { } }
            }
            return -1;
        }

        static string S(JObject st, string key)
        {
            return st != null && st[key] != null ? st[key].ToString() : "";
        }

        static float F(JObject st, string key, float def)
        {
            float v;
            return (st != null && st[key] != null && float.TryParse(st[key].ToString(), out v)) ? v : def;
        }

        static int I(JObject st, string key, int def)
        {
            int v;
            return (st != null && st[key] != null && int.TryParse(st[key].ToString(), out v)) ? v : def;
        }

        static string Now()
        {
            var ls = Singleton<LevelStateManager>.Instance;
            return "场景=" + SceneManager.GetActiveScene().name
                 + " 帧=" + Time.frameCount
                 + " timeScale=" + Time.timeScale
                 + " 状态=" + (ls == null ? "?" : ((int)ls.CurrentLevelState + "(" + ls.CurrentLevelState + ")"))
                 + " 塔=" + Count<Tower>() + " 敌=" + Count<Enemy>() + " 弹=" + Count<Bullet>();
        }

        static int Count<T>() where T : Component { return UnityEngine.Object.FindObjectsOfType<T>().Length; }

        static bool EnterLevel(JObject st)
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null) return false;                       // 世界还没建好，0.5 秒后重试
            // 用场景判断而不是 currentLevelDataGroup：UnloadLevel 之后那个字段还指着旧关卡，
            // 拿它判断会得出"已在关卡里"，于是该进关时什么也不做（实测踩过）。
            if (SlotLoader.InLevel && gm.currentLevelDataGroup != null)
            {
                记("  → 已在关卡 " + gm.currentLevelDataGroup.levelNameText);
                _waitUntil = _now + 1f;
                return true;
            }

            LevelDataGroup_SO g = null;
            string want = st != null && st["组"] != null ? st["组"].ToString() : "";
            // 「关卡」写关卡资源名（例如章节关的 Level SC-1A）。章节关的组名和关卡资源名不是一回事：
            // 组名 "Level SC-1" 在 memory 里找不到时必须靠关卡资源名反查，只传组名会一律失败。
            string wantKey = st != null && st["关卡"] != null ? st["关卡"].ToString() : "";
            int idx = st != null && st["索引"] != null ? (int)st["索引"] : 0;
            bool idxGiven = st != null && st["索引"] != null;
            if (!string.IsNullOrEmpty(want) || !string.IsNullOrEmpty(wantKey))
            {
                // 「组」也可以直接写关卡资源名（例如 FrozenRift_R-2）：组名/章节名/关卡名都试一遍。
                // mod 关卡（资源名是空的）用「名:显示名」定位，例如 "名:GB Level 8-1"。
                string resolveName = want;
                string resolveKey = string.IsNullOrEmpty(wantKey) ? want : wantKey;
                if (want.StartsWith("名:")) { resolveName = ""; resolveKey = want; }
                g = SaveSlot.ResolveGroup(resolveName, resolveKey);
                if (g == null)
                {
                    // 换章节的关卡组不在内存里（选关是按章节懒加载的），Resources 里如果有就直接捞出来
                    foreach (var gg in Resources.LoadAll<LevelDataGroup_SO>(""))
                    {
                        if (gg == null) continue;
                        if (gg.name == resolveName || gg.levelNameText == resolveName || gg.name == resolveKey
                            || (gg.levelDatas != null && System.Array.Exists(gg.levelDatas, x => x != null && x.name == resolveKey)))
                        { g = gg; break; }
                    }
                }
                if (g == null)
                {
                    // 关卡组资源是主菜单初始化时才加载的，进关指令往往比它早 —— 先重试，别急着报失败
                    if (_retry < 20) return false;
                    记("  !! 找不到关卡组「" + want + "」（重试 " + _retry + " 次），现有：" + GroupNames());
                    return true;
                }
                if (!idxGiven && g.levelDatas != null)
                {
                    string byName = want.StartsWith("名:") ? want.Substring(2) : want;
                    for (int i = 0; i < g.levelDatas.Length; i++)
                        if (g.levelDatas[i] != null && g.levelDatas[i].name == byName) { idx = i; break; }
                }
            }
            if (g == null) g = gm.debugData;
            if (g == null || g.levelDatas == null || g.levelDatas.Length == 0)
            {
                var all = Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].levelDatas != null && all[i].levelDatas.Length > 0) { g = all[i]; break; }
            }
            if (g == null) { 记("  !! 找不到任何有数据的关卡组（debugData 与 Resources 都空）"); return true; }

            记("  → LoadLevel(" + (string.IsNullOrEmpty(g.name) ? "<无名组:" + g.levelNameText + ">" : g.name) + ", " + idx + ") 组内关卡数=" + g.levelDatas.Length
                + " 当前场景=" + SceneManager.GetActiveScene().name);
            gm.LoadLevel(g, idx);
            _waitUntil = _now + 3f;
            return true;
        }

        // mod 关卡组的资源名与显示名都是空的（MTD.world / 灰白里程 都是这样），
        // 没法用名字定位；按关卡预制体名（1-1 / TestDemo(1-A) 这种）挑，进组内对应的那一关。
        /// <summary>把内存里每个关卡组的名字/章节/关卡（预制体名+资源名）逐条打出来 —— 挑「进关卡序」要用的预制体名。</summary>
        static bool ListGroupsDetailed()
        {
            int n = 0;
            foreach (var g in Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>())
            {
                if (g == null) continue;
                n++;
                string lv = "";
                if (g.levelDatas != null)
                {
                    var names = new List<string>();
                    for (int i = 0; i < g.levelDatas.Length; i++)
                    {
                        var ld = g.levelDatas[i];
                        if (ld == null) { names.Add("#" + i + "=空"); continue; }
                        names.Add("#" + i + "=" + (ld.levelPrefab != null ? ld.levelPrefab.name : "?") + "/" + (string.IsNullOrEmpty(ld.name) ? "无名" : ld.name));
                    }
                    lv = string.Join(",", names.ToArray());
                }
                string line = "  · 组=" + (string.IsNullOrEmpty(g.name) ? "<空>" : g.name)
                    + " 章=" + g.levelChapterNameText + " 序=" + g.levelIndexNameText
                    + " 名=" + g.levelNameText + " 关[" + lv + "]";
                if (line.Length > 420) line = line.Substring(0, 420) + "…";
                记(line);
            }
            记("  → 共 " + n + " 个关卡组");
            return true;
        }

        static bool EnterByPrefab(JObject st)
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null) return false;
            if (SlotLoader.InLevel && gm.currentLevelDataGroup != null)
            {
                记("  → 已在关卡 " + gm.currentLevelDataGroup.levelNameText);
                _waitUntil = _now + 1f;
                return true;
            }
            string want = S(st, "预制体");
            if (string.IsNullOrEmpty(want)) { 记("  !! 进关卡序：要给 预制体="); return true; }
            foreach (var g in Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>())
            {
                if (g == null || g.levelDatas == null) continue;
                for (int i = 0; i < g.levelDatas.Length; i++)
                {
                    var ld = g.levelDatas[i];
                    if (ld == null || ld.levelPrefab == null) continue;
                    if (ld.levelPrefab.name != want) continue;
                    记("  → LoadLevel(" + (string.IsNullOrEmpty(g.name) ? "<无名组:" + g.levelNameText + ">" : g.name) + ", " + i + ") 预制体=" + want
                        + " 天数=" + ld.TotalDay + " 刷怪组=" + (ld.enemySpawnDataList == null ? 0 : ld.enemySpawnDataList.Count));
                    gm.LoadLevel(g, i);
                    _waitUntil = _now + 3f;
                    return true;
                }
            }
            if (_retry < 20) return false;
            记("  !! 找不到预制体「" + want + "」的关卡（重试 " + _retry + " 次）");
            return true;
        }

        static int _fightTries;

        static bool StartFight()
        {
            var ls = Singleton<LevelStateManager>.Instance;
            if (ls == null) return false;

            // "真的开战" = 状态 Fight 且时间在跑。只看状态不够：ContinueGame 是先置状态再发事件，
            // 事件链一抛异常（本实例 SellButton.UpdateValue 空引用），状态就会被回滚成准备、timeScale 停在 0。
            if (ls.CurrentLevelState == LevelState.Fight && Time.timeScale > 0f)
            {
                记("  → 已开战 状态=2 timeScale=" + Time.timeScale);
                _fightTries = 0;
                return true;
            }

            _fightTries++;

            if (_fightTries == 1)
            {
                var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                var gm = Singleton<GameManager>.Instance;
                try
                {
                    if (pp != null) { pp.ClickStartButton(); 记("  → 走原生路径 ClickStartButton()"); }
                    else if (gm != null) { gm.ContinueGame(true); 记("  → 走原生路径 ContinueGame(true)"); }
                    else { 记("  !! 既无预部署面板也无 GameManager"); return false; }
                }
                catch (Exception e)
                {
                    var full = e.ToString();
                    if (full.Length > 1500) full = full.Substring(0, 1500);
                    记("  !! 原生开战抛异常（本实例事件链已知缺陷）: " + full);
                }
                _waitUntil = _now + 1f;
                return false;
            }

            if (_fightTries <= 12)
            {
                ForceFight();
                return false;
            }

            记("  !! 开战失败：12 次都没能停在战斗态");
            _fail++;
            _fightTries = 0;
            return true;
        }

        /// <summary>
        /// 兜底开战：把状态置 Fight、把预部署面板移出、时间跑起来。
        /// 为什么不用 ContinueGame 兜底 —— 它必走 CallEndSelectTowerEvent，而该链在本实例上会空引用。
        /// </summary>
        static void ForceFight()
        {
            var ls = Singleton<LevelStateManager>.Instance;
            try
            {
                var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                if (pp != null) { pp.MoveOutButtons(); }
            }
            catch (Exception e) { 记("  !! MoveOutButtons 异常 " + e.Message); }

            if (ls != null) ls.CurrentLevelState = LevelState.Fight;
            if (Time.timeScale <= 0f) Time.timeScale = 1f;
            记("  → 兜底开战 状态=" + (ls == null ? -1 : (int)ls.CurrentLevelState) + " timeScale=" + Time.timeScale);
            _waitUntil = _now + 0.6f;
        }

        static int _resumeCount;

        /// <summary>每帧把关卡时间跑起来：timeScale 归 1、状态推到 Fight。
        /// 只动状态与时间，不伪造任何事件。</summary>
        public static void 推进时间()
        {
            if (!_allowTimePush) return;         // 不给脚本许可就绝不动时间/状态
            if (Time.timeScale > 0f) return;     // 已经在跑就别碰，更不许把倍速按回 1
            try
            {
                if (Time.timeScale <= 0f)
                {
                    // 【2026-10-31 实测】直接赋值不生效 —— 同一帧游戏又把它拨回 0。
                    //   用游戏自己的 SetTimeScale（LevelStateManager.cs:60）走一遍，
                    //   并把状态同步置 Fight；再不行就连续补几帧（见下方 _timeFixFrames）。
                    // ★ 不许把倍速按回 1：玩家可能开着 x3/x5，推进时间只该"让它跑起来"。
                    var lsm = Singleton<LevelStateManager>.Instance;
                    SpeedKeeper.Resume(lsm, 1f);
                    if (_resumeCount < 3) { _resumeCount++; 记("  → 时间推进：SetTimeScale(1) 之后 timeScale=" + Time.timeScale); }
                }
                var ls = Singleton<LevelStateManager>.Instance;
                if (ls != null && ls.CurrentLevelState == LevelState.Preparation)
                    ls.CurrentLevelState = LevelState.Fight;
            }
            catch (Exception e) { 记("  !! 推进时间异常 " + e.GetType().Name + " " + e.Message); }
        }

        /// <summary>
        /// 本游戏每到"选塔/天气"阶段就 PauseGame（LevelBuff_SelectTower.OnWeatherEnter）：
        /// 状态压回 Preparation、Time.timeScale=0，敌人不再刷新。真实玩家此刻就是点一下"开始"。
        /// 测试要跑到"有敌人的战斗态"，所以等待期间每帧补一次原生续战（不是伪造状态）。
        /// </summary>
        static void ResumeIfPaused()
        {
            if (!_allowTimePush) return;         // 同上：没有许可不动时间
            if (Time.timeScale > 0f) return;     // 正在跑就不碰
            var ls = Singleton<LevelStateManager>.Instance;
            if (ls == null) return;

            // 【2026-10-31 实测】本实例进关卡后 Time.timeScale 恒为 0 ⇒ Time.deltaTime 恒为 0
            //   ⇒ Tower.Update 里所有依赖帧间隔的行为（每帧/每秒）都拿到零，看着像"不触发"。
            //   这里直接把时间跑起来：timeScale 归 1、状态推到 Fight。
            //   （只动状态与时间，不伪造任何事件；原生面板路径仍然优先。）
            try
            {
                if (Time.timeScale <= 0f)
                {
                    Time.timeScale = SpeedKeeper.ChosenOr(1f);
                    if (_resumeCount < 5) 记("  → timeScale=0 → 恢复运行（实际=" + Time.timeScale + "）");
                }
                if (ls.CurrentLevelState == LevelState.Preparation)
                {
                    ls.CurrentLevelState = LevelState.Fight;
                    记("  → 状态 Preparation → Fight");
                }
                _resumeCount++;
            }
            catch (Exception e) { 记("  !! 时间推进异常 " + e.GetType().Name + " " + e.Message); }
            if (Time.timeScale > 0f) return;
            if (ls.CurrentLevelState != LevelState.Preparation) return;
            try
            {
                var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                if (pp != null)
                {
                    pp.ClickStartButton();
                    _resumeCount++;
                    记("  → 暂停在预部署 → 原生续战 ClickStartButton() 第" + _resumeCount + "次");
                }
                else
                {
                    var gm = Singleton<GameManager>.Instance;
                    if (gm != null)
                    {
                        gm.ContinueGame(false);
                        _resumeCount++;
                        记("  → 暂停在预部署 → 原生续战 ContinueGame(false) 第" + _resumeCount + "次");
                    }
                }
            }
            catch (Exception e)
            {
                记("  !! 续战抛异常 " + e.GetType().Name + " " + e.Message);
                if (Time.timeScale <= 0f) Time.timeScale = 1f;
            }
        }

        static List<Vector3> _posMark;
        static bool _mapCensusDone;

        // 逐帧子弹观测（子弹寿命极短，单点采样会漏）
        static float _monEnd;
        static int _monMax, _monSum, _monFrames, _monTrailMax;
        static readonly HashSet<int> _monIds = new HashSet<int>();

        static void MonitorSample()
        {
            var arr = UnityEngine.Object.FindObjectsOfType<Bullet>();
            if (arr.Length > _monMax) _monMax = arr.Length;
            _monSum += arr.Length;
            _monFrames++;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] == null) continue;
                _monIds.Add(arr[i].GetInstanceID());
                // 拖尾是否真的有轨迹：读 Bullet 自己的 trailRenderer 字段（游戏用的就是它）
                var tr = arr[i].trailRenderer;
                if (tr != null && tr.positionCount > _monTrailMax) _monTrailMax = tr.positionCount;
            }
        }

        /// <summary>在一段时间窗口里**逐帧**统计子弹：峰值 / 平均 / 出现过的不同子弹数。</summary>
        static bool WatchBullets(JObject st)
        {
            float sec = st != null && st["秒"] != null ? (float)st["秒"] : 2f;
            if (_monEnd <= 0f)
            {
                _monMax = 0; _monSum = 0; _monFrames = 0; _monTrailMax = 0; _monIds.Clear();
                _monEnd = _now + sec;
                记("  → 观测子弹 " + sec + " 秒（逐帧）");
                return false;
            }
            if (_now < _monEnd) return false;
            _monEnd = 0f;
            记("  [子弹观测] 峰值=" + _monMax
                + " 平均=" + (_monFrames > 0 ? (_monSum / (float)_monFrames).ToString("0.00") : "0")
                + " 出现过的不同子弹=" + _monIds.Count + " 采样帧=" + _monFrames
                + " 拖尾点数峰值=" + _monTrailMax);
            return true;
        }

        /// <summary>记下当前所有敌人的位置（配合"等 N 秒 + 比位"做对照组：读档前动不动）。</summary>
        static bool MarkPositions(JObject st)
        {
            _posMark = new List<Vector3>();
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
                if (e != null) _posMark.Add(e.transform.position);
            记("  → 记位 敌=" + _posMark.Count);
            return true;
        }

        /// <summary>与上次"记位"比：多少敌人真的移动了，速度是多少。</summary>
        static bool ComparePositions(JObject st)
        {
            var now = new List<Vector3>();
            var vels = new List<float>();
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (e == null) continue;
                now.Add(e.transform.position);
                var rb = e.GetComponent<Rigidbody2D>();
                vels.Add(rb == null ? -1f : rb.velocity.magnitude);
            }
            string tag = S(st, "名");
            if (_posMark == null) { 记("  !! 比位 之前没记过位置"); return true; }

            int moved = 0; float maxD = 0f;
            for (int i = 0; i < Math.Min(_posMark.Count, now.Count); i++)
            {
                float d = (now[i] - _posMark[i]).magnitude;
                if (d > maxD) maxD = d;
                if (d > 0.02f) moved++;
            }
            vels.Sort();
            记("  [比位 " + tag + "] 移动=" + moved + "/" + _posMark.Count + " 最大位移=" + maxD.ToString("0.000")
                + " 速度=[" + string.Join(",", vels.ConvertAll(v => v.ToString("0.000")).ToArray()) + "]");
            return true;
        }

        /// <summary>把场上敌人各打掉一部分血 —— 满血存档时"血量是否恢复"根本测不出来（满血对满血必然相等）。</summary>
        static bool HurtEnemies(JObject st)
        {
            float rate = st != null && st["比例"] != null ? (float)st["比例"] : 0.3f;
            int n = 0;
            var hp = new List<string>();
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
            {
                if (e == null) continue;
                // 敌人刚出场有 0.2 秒无敌，GainHp 会直接 return —— 先清零再打，否则"伤了但血量没变"。
                ReflectionCache.Enemy_Invincible(e) = 0f;
                int before = e.Health;
                int dmg = Mathf.Max(1, Mathf.RoundToInt(e.MaxHealth * rate));
                e.GainHp(-dmg, false, false);
                hp.Add(before + "→" + e.Health);
                n++;
            }
            记("  → 已伤敌 " + n + " 个（每个 -" + Mathf.RoundToInt(rate * 100f) + "% 最大血）血量 " + string.Join(",", hp));
            return true;
        }


        /// <summary>
        /// 在场上造几座塔，并直接把等级 / 重铸形态设到目标值。
        /// 测塔等级、形态、子弹的前提是场上**有玩家塔**（测试关卡自带的 18 座只是模板）。
        /// </summary>
        static bool BuildTowers(JObject st)
        {
            var mtm = Singleton<MapTowerManager>.Instance;
            var md = Singleton<MapDataManager>.Instance;
            var gm = Singleton<ConstManager>.Instance;
            if (mtm == null || md == null || gm == null || gm.gameConstConfig == null)
            {
                记("  !! 造塔 缺少管理器");
                _fail++;
                return true;
            }

            string want = S(st, "名");
            string wantType = S(st, "类型");
            int count = st != null && st["数"] != null ? (int)st["数"] : 1;
            int lvl = st != null && st["级"] != null ? (int)st["级"] : 1;
            int repack = st != null && st["重铸"] != null ? (int)st["重铸"] : 0;

            var built = new List<string>();
            int made = 0;
            foreach (var p in gm.gameConstConfig.GetAllTowers(true))
            {
                if (made >= count) break;
                if (p == null) continue;
                var proto = p.GetComponent<Tower>();
                if (proto == null || proto.TowerData == null) continue;
                if (!string.IsNullOrEmpty(want) && !proto.TowerData.towerName.Contains(want)) continue;
                if (!string.IsNullOrEmpty(wantType) && p.GetComponent(wantType) == null) continue;

                bool nearEnemy = st != null && st["近敌"] != null && (bool)st["近敌"];
                bool nearSpawn = st != null && st["近刷怪点"] != null && (bool)st["近刷怪点"];
                var spawns2 = nearSpawn ? UnityEngine.Object.FindObjectsOfType<EnemySpawnpoint>() : new EnemySpawnpoint[0];
                // 离敌人太近会被一路揍死（实测塔建在路上 2 秒就 hp=0/Death），留出安全距离
                float minDist = st != null && st["最小距"] != null ? (float)st["最小距"] : 2f;
                var enemies = UnityEngine.Object.FindObjectsOfType<Enemy>();

                Vector2 spot = Vector2.zero;
                bool found = false;
                float bestD = float.MaxValue;

                void Consider(Vector2 wp)
                {
                    if (nearSpawn && spawns2 != null && spawns2.Length > 0)
                    {
                        // 建在离刷怪点最近的可建格上：塔要真能打到沿路走进来的敌人，
                        // 否则测出来的永远是"目标=null、弹=0"（法术塔那条十字架就这么一直没测到）。
                        float d = float.MaxValue;
                        for (int i = 0; i < spawns2.Length; i++)
                        {
                            if (spawns2[i] == null) continue;
                            float dd = ((Vector2)spawns2[i].transform.position - wp).sqrMagnitude;
                            if (dd < d) d = dd;
                        }
                        if (d < bestD) { bestD = d; spot = wp; found = true; }
                        return;
                    }
                    if (nearEnemy && enemies.Length > 0)
                    {
                        float d = float.MaxValue;
                        for (int i = 0; i < enemies.Length; i++)
                        {
                            if (enemies[i] == null) continue;
                            float dd = ((Vector2)enemies[i].transform.position - wp).sqrMagnitude;
                            if (dd < d) d = dd;
                        }
                        if (d >= minDist * minDist && d < bestD) { bestD = d; spot = wp; found = true; }
                    }
                    else if (!found) { spot = wp; found = true; }
                }

                for (int y = 0; y < md.Height; y++)
                {
                    for (int x = 0; x < md.Width; x++)
                    {
                        var wp = md.ArrayToWorldPos(y, x);
                        if (mtm.CanBuild(wp, proto.TowerData.tilemapType)) Consider(wp);
                    }
                }

                // 兜底：mod 塔的 towerData.tilemapType 可能是空表或只有特殊地块，用"全部地块类型"再扫一遍
                if (!found)
                {
                    var allTypes = new List<TileType>((TileType[])System.Enum.GetValues(typeof(TileType)));
                    for (int y = 0; y < md.Height; y++)
                    {
                        for (int x = 0; x < md.Width; x++)
                        {
                            var wp = md.ArrayToWorldPos(y, x);
                            if (mtm.CanBuild(wp, allTypes)) Consider(wp);
                        }
                    }
                }

                if (!found)
                {
                    if (!_mapCensusDone)
                    {
                        _mapCensusDone = true;
                        var tmap = md.Tilemap_TileType;
                        var towmap = mtm.Towermap_Type;
                        var cellTypes = new Dictionary<string, int>();
                        int empties = 0;
                        if (tmap != null && towmap != null)
                        {
                            for (int cy = 0; cy < md.Height; cy++)
                            {
                                for (int cx = 0; cx < md.Width; cx++)
                                {
                                    var k = tmap[cy, cx].ToString();
                                    cellTypes.TryGetValue(k, out int cc);
                                    cellTypes[k] = cc + 1;
                                    if (towmap[cy, cx] == string.Empty) empties++;
                                }
                            }
                        }
                        var cs = new List<string>();
                        foreach (var kv in cellTypes) cs.Add(kv.Key + "×" + kv.Value);
                        记("  [地图普查] " + md.Height + "x" + md.Width + " 空格=" + empties
                            + " 地块类型=" + string.Join(",", cs.ToArray())
                            + " 左上=" + md.ArrayToWorldPos(0, 0) + " 右下=" + md.ArrayToWorldPos(md.Height - 1, md.Width - 1)
                            + " tmap=" + (tmap == null ? "null" : "ok") + " towmap=" + (towmap == null ? "null" : "ok"));
                    }
                    记("  .. 造塔 无可建格: " + proto.TowerData.towerName);
                    continue;
                }

                GameObject go = null;
                try { go = mtm.BuildTower(p, spot, false, true); }
                catch (System.Exception ex) { 记("  !! 造塔异常 " + proto.TowerData.towerName + " : " + ex.Message); _fail++; continue; }
                if (go == null) continue;

                var t = go.GetComponent<Tower>();
                if (t != null)
                {
                    ReflectionCache.Tower_Level(t) = lvl;
                    ReflectionCache.Tower_Repack(t) = (TowerRepackType)repack;
                    try { t.OnUpgrade(lvl, (TowerRepackType)repack); } catch { }

                    // OnUpgrade 只换形态，不保证血量/状态；Death 态的塔 Tower.Update 里整段被跳过
                    // ⇒ 建出来的塔 hp=0、永远不开火（实测造塔后弹=0 就是这个原因）。
                    try
                    {
                        ReflectionCache.Tower_Health(t) = t.MaxHealth;
                        ReflectionCache.Tower_ActiveState(t) = TowerActiveState.Cooldown;
                        ReflectionCache.Tower_AtkCd(t) = 0f;
                    }
                    catch { }
                    built.Add(t.GetType().Name + "/" + t.TowerData.towerName + " 级=" + t.Level
                        + " 形态=" + t.ReapckType + " @(" + spot.x.ToString("0.0") + "," + spot.y.ToString("0.0") + ")");
                }
                made++;
            }
            记("  → 造塔 " + made + " 座（要求 名=" + (string.IsNullOrEmpty(want) ? "*" : want)
                + " 数=" + count + " 级=" + lvl + " 形态=" + repack + "）: " + string.Join(" | ", built));
            return true;
        }



        /// <summary>加一条天气 buff（正常会播一次字幕），用来验证"读档时字幕不该重播"。</summary>
        static bool AddWeather(JObject st)
        {
            var bm = Singleton<LevelBuffEventManager>.Instance;
            if (bm == null) { 记("  !! 加天气 缺少 LevelBuffEventManager"); _fail++; return true; }
            string name = S(st, "名");
            float param = st != null && st["参数"] != null ? (float)st["参数"] : 1f;
            BuffType bt;
            if (string.IsNullOrEmpty(name) || !System.Enum.TryParse(name, out bt))
            {
                记("  !! 加天气 不认识的 buff「" + name + "」");
                _fail++;
                return true;
            }

            LevelSaveMod.Patches.WeatherProbe.Reset();
            try { bm.AddNewBuff(bt, param); }
            catch (System.Exception e) { 记("  !! 加天气异常 " + e.Message); _fail++; return true; }

            var list = ReflectionCache.Buff_List(bm);
            记("  → 加天气 " + bt + "(" + param + ") 探针=" + LevelSaveMod.Patches.WeatherProbe.Text()
                + " buff数=" + (list == null ? -1 : list.Count));
            return true;
        }

        /// <summary>打印天气探针计数：读档前后应保持不变（否则字幕被重放）。</summary>
        static bool WeatherCount(JObject st)
        {
            var bm = Singleton<LevelBuffEventManager>.Instance;
            var list = bm == null ? null : ReflectionCache.Buff_List(bm);
            var sb = new StringBuilder();
            if (list != null)
                foreach (var bt in list)
                {
                    var d = ReflectionCache.Buff_Dict(bm);
                    string top = "?";
                    try { if (d != null && d.TryGetValue(bt, out var stack0) && stack0 != null && stack0.Count > 0) top = stack0.Peek().ToString("0.###"); }
                    catch { }
                    if (sb.Length < 160) sb.Append(bt).Append("=").Append(top).Append(" ");
                }
            记("  [天气计数] 探针=" + LevelSaveMod.Patches.WeatherProbe.Text()
                + " buff数=" + (list == null ? -1 : list.Count) + " 内容=" + sb.ToString().Trim());
            return true;
        }

        /// <summary>子弹诊断：数量 / 速度 / 拖尾组件是否为"自己身上的那个" / 拖尾点位数。</summary>
        // 快进找敌：把 timeScale 顶到 22/33 倍，让关卡自己把怪刷出来；一看到怪就定格（timeScale=0）并记一条。
        // 这样不用干等真实时间，脚本也能立刻读到"有没有敌人"。
        // UI元素：按名字过滤列出 Canvas 下的 Image/Text（名字、是否激活、fillAmount、颜色、位置），
        // 用来核对"读档后哪个界面零件没回来"这类问题。
        // 时刻：打印关卡时间 + 时间条三角标位置（验证"三角标有没有自己偷跑"）。
        static float _lastClockSecond = -1f, _lastClockReal = -1f;
        static Vector2 _lastHandle;

        static bool DumpClock(JObject st)
        {
            string tag = st != null && st["名"] != null ? (string)st["名"] : "时刻";
            var lt = Singleton<LevelTimeManager>.Instance;
            if (lt == null) { ModLog.W("[驱动] FAIL 时刻：没有 LevelTimeManager"); return false; }
            float sec = lt.CurrentSecond;
            Vector2 handle = Vector2.zero; bool hasHandle = false;
            float m = 0, a = 0, e = 0, sp = 0;
            var ui = Singleton<UIManager>.Instance;
            var tpc = ui != null ? ui.timePanelController : null;
            if (tpc != null)
            {
                if (tpc.hander != null) { handle = tpc.hander.anchoredPosition; hasHandle = true; }
                m = tpc.morningSilder != null ? tpc.morningSilder.localScale.x : 0f;
                a = tpc.afternoonSilder != null ? tpc.afternoonSilder.localScale.x : 0f;
                e = tpc.eveningSilder != null ? tpc.eveningSilder.localScale.x : 0f;
                sp = tpc.specialSlider != null ? tpc.specialSlider.localScale.x : 0f;
            }
            float real = Time.realtimeSinceStartup;
            var sb = new StringBuilder($"[{tag}] 天={lt.CurrentDay + 1} 秒={sec:0.00} 状态={lt.TimeState} 三角标={(hasHandle ? handle.ToString() : "-")} 三段={m:0.00}/{a:0.00}/{e:0.00} 特殊={sp:0.00}");
            if (_lastClockSecond >= 0f && real > _lastClockReal)
            {
                float dSec = sec - _lastClockSecond, dReal = real - _lastClockReal;
                float dH = hasHandle ? handle.x - _lastHandle.x : 0f;
                sb.Append($"｜距上次 游戏+{dSec:0.00}s 真实+{dReal:0.00}s 三角标+{dH:0.0}px");
            }
            _lastClockSecond = sec; _lastClockReal = real; _lastHandle = handle;
            ModLog.I("[驱动] " + sb);
            return true;
        }

        // UI隐藏：按名字把若干 Image 关掉（用来验证"某块金色是不是这个物体画的"）。
        static bool HideUI(JObject st)
        {
            string names = st != null && st["名"] != null ? (string)st["名"] : "";
            var want = new HashSet<string>(names.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries));
            int n = 0;
            foreach (var img in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Image>())
            {
                if (img == null || !want.Contains(img.name)) continue;
                img.enabled = false; n++;
                ModLog.I("[驱动] UI隐藏 " + img.name + "（父=" + (img.transform.parent != null ? img.transform.parent.name : "-") + "）");
            }
            if (n == 0) ModLog.W("[驱动] FAIL UI隐藏：没找到 " + names);
            return n > 0;
        }


        // 把场上所有"文本"组件的文字与屏幕框打出来 —— 验证 UI 有没有把标签画到屏幕外，
        // 只看截图分不清"没画"和"画在边界外"。过滤：父链名包含 过滤 子串；上限 默认 60。
        static bool DumpUIText(JObject st)
        {
            string filter = st != null && st["过滤"] != null ? (string)st["过滤"] : "";
            int limit = st != null && st["上限"] != null ? (int)st["上限"] : 60;
            bool includeEmpty = st != null && st["空"] != null && (bool)st["空"];
            int sw = Screen.width, sh = Screen.height;
            var rows = new List<string>();
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                var tn = mb.GetType().Name;
                if (tn.IndexOf("Text", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var go = mb.gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                var rt = go.transform as RectTransform;
                if (rt == null) continue;
                string path = go.name;
                var t = go.transform.parent;
                for (int d = 0; d < 4 && t != null; d++) { path = t.name + "/" + path; t = t.parent; }
                if (!string.IsNullOrEmpty(filter) && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string txt = "";
                try
                {
                    var p = mb.GetType().GetProperty("text", BindingFlags.Instance | BindingFlags.Public);
                    if (p != null) txt = p.GetValue(mb) as string ?? "";
                }
                catch { }
                txt = (txt ?? "").Replace("\n", " / ").Replace("\r", "");
                if (txt.Length > 60) txt = txt.Substring(0, 60) + "…";
                if (txt.Length == 0 && !includeEmpty) continue;       // 空文本默认不算（占位/隐藏的都在这儿）

                var corners = new Vector3[4];
                try { rt.GetWorldCorners(corners); } catch { continue; }
                float x0 = Mathf.Min(Mathf.Min(corners[0].x, corners[1].x), Mathf.Min(corners[2].x, corners[3].x));
                float x1 = Mathf.Max(Mathf.Max(corners[0].x, corners[1].x), Mathf.Max(corners[2].x, corners[3].x));
                float y0 = Mathf.Min(Mathf.Min(corners[0].y, corners[1].y), Mathf.Min(corners[2].y, corners[3].y));
                float y1 = Mathf.Max(Mathf.Max(corners[0].y, corners[1].y), Mathf.Max(corners[2].y, corners[3].y));
                string off = "";
                if (x1 > sw + 1f) off = " ←越右边界" + (x1 - sw).ToString("0");
                if (x0 < -1f) off = " ←越左边界" + (-x0).ToString("0");
                if (y1 > sh + 1f) off += " ↑越上边界" + (y1 - sh).ToString("0");
                if (y0 < -1f) off += " ↓越下边界" + (-y0).ToString("0");
                rows.Add("(" + x0.ToString("0") + "," + y0.ToString("0") + ")-(" + x1.ToString("0") + "," + y1.ToString("0")
                    + ") 「" + txt + "」 " + tn + "@" + path + off);
            }
            rows.Sort();
            var sb = new StringBuilder();
            int n = 0;
            foreach (var r in rows) { if (n >= limit) break; sb.AppendLine("    " + r); n++; }
            ModLog.I("[驱动] UI文字 过滤=\"" + filter + "\" 命中 " + rows.Count + "/" + n + "（屏幕 " + sw + "x" + sh + "）" + Environment.NewLine + sb);
            return true;
        }


        // 把某个物体（按 类型 或 名字 找根）的整棵 UI 子树打出来：节点名 / 显示与否 / 屏幕框 / 组件，
        // 文本组件连内容一起打。用来回答"标签是没画、画空了，还是画到屏幕外"。
        // 参数：类型（组件类型名，如 TowerInfoPanelController）/ 名字（物体名包含）/ 深度（默认 6）/ 上限（默认 200）
        static bool DumpUITree(JObject st)
        {
            string typeName = S(st, "类型");
            string goName = S(st, "名字");
            int depth = st != null && st["深度"] != null ? (int)st["深度"] : 6;
            int cap = st != null && st["上限"] != null ? (int)st["上限"] : 200;
            Transform root = null;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                if (!string.IsNullOrEmpty(typeName) && mb.GetType().Name != typeName) continue;
                if (!string.IsNullOrEmpty(goName) && (mb.gameObject == null || mb.gameObject.name.IndexOf(goName, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                root = mb.transform;
                break;
            }
            if (root == null) { ModLog.W("[驱动] FAIL UI树：没找到 类型=" + typeName + " 名字=" + goName); return true; }

            _treeTextCap = st != null && st["文本上限"] != null ? (int)st["文本上限"] : 40;
            var sb = new StringBuilder();
            int n = 0;
            Walk2(root, 0, depth, cap, sb, ref n);
            ModLog.I("[驱动] UI树 根=" + root.name + "（类型=" + typeName + "）节点=" + n + Environment.NewLine + sb);
            return true;
        }

        static int _treeTextCap = 40;

        static void Walk2(Transform t, int lv, int maxDepth, int cap, StringBuilder sb, ref int n)
        {
            if (t == null || lv > maxDepth || n >= cap) return;
            n++;
            var go = t.gameObject;
            var rt = t as RectTransform;
            string box = "";
            if (rt != null)
            {
                var c = new Vector3[4];
                try { rt.GetWorldCorners(c); } catch { }
                float x0 = Mathf.Min(Mathf.Min(c[0].x, c[1].x), Mathf.Min(c[2].x, c[3].x));
                float y0 = Mathf.Min(Mathf.Min(c[0].y, c[1].y), Mathf.Min(c[2].y, c[3].y));
                float x1 = Mathf.Max(Mathf.Max(c[0].x, c[1].x), Mathf.Max(c[2].x, c[3].x));
                float y1 = Mathf.Max(Mathf.Max(c[0].y, c[1].y), Mathf.Max(c[2].y, c[3].y));
                box = "[" + x0.ToString("0") + "," + y0.ToString("0") + "→" + x1.ToString("0") + "," + y1.ToString("0") + "]";
                if (x1 > Screen.width + 1f) box += "越右" + (x1 - Screen.width).ToString("0");
                if (x0 < -1f) box += "越左";
            }
            var comps = new StringBuilder();
            foreach (var cp in go.GetComponents<Component>())
            {
                if (cp == null) continue;
                string cn = cp.GetType().Name;
                comps.Append(cn);
                if (cn.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string tx = "";
                    try
                    {
                        var p = cp.GetType().GetProperty("text", BindingFlags.Instance | BindingFlags.Public);
                        if (p != null) tx = p.GetValue(cp) as string ?? "";
                    }
                    catch { }
                    tx = tx.Replace("\n", " / ");
                    if (tx.Length > _treeTextCap) tx = tx.Substring(0, _treeTextCap) + "…";
                    comps.Append("「").Append(tx).Append("」");
                }
                comps.Append(",");
            }
            sb.Append(' ', lv * 2).Append("- ").Append(go.name)
              .Append(go.activeSelf ? "" : "(隐藏)").Append(' ').Append(box).Append(' ').Append(comps).AppendLine();
            for (int i = 0; i < t.childCount; i++) Walk2(t.GetChild(i), lv + 1, maxDepth, cap, sb, ref n);
        }


        // 把系统光标移到游戏窗口客户区内的 (x,y)（左上原点，和截图坐标一致），并把游戏窗口抢到前台。
        // 只移动、不点击 —— 用来触发 IMGUI 的悬停提示（AttributeCard 的 tooltip 靠 Input.mousePosition）。
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT rc);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }
        static string _mouseProbe;
        static float _mouseProbeAt;
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        static bool MoveMouseTo(JObject st)
        {
            int x = st != null && st["x"] != null ? (int)st["x"] : Screen.width / 2;
            int y = st != null && st["y"] != null ? (int)st["y"] : Screen.height / 2;
            string note = st != null && st["说明"] != null ? st["说明"].ToString() : "";
            try
            {
                // 窗口客户区和 Screen.width/height 不是 1:1（实测客户区(1500,930) 打进去 Unity 只认到 (1133,442)），
                // 所以先量 GetClientRect，再按比例把"截图坐标"折算成客户区坐标。
                IntPtr hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                if (hwnd == IntPtr.Zero) hwnd = GetActiveWindow();
                SetForegroundWindow(hwnd);
                RECT rc;
                bool haveRc = GetClientRect(hwnd, out rc);
                int cw = haveRc ? (rc.Right - rc.Left) : Screen.width;
                int ch = haveRc ? (rc.Bottom - rc.Top) : Screen.height;
                if (cw <= 0) cw = Screen.width;
                if (ch <= 0) ch = Screen.height;
                int cx = (int)System.Math.Round((double)x * cw / Screen.width);
                int cy = (int)System.Math.Round((double)y * ch / Screen.height);
                var p = new POINT { X = 0, Y = 0 };
                ClientToScreen(hwnd, ref p);
                SetCursorPos(p.X + cx, p.Y + cy);
                _mouseProbe = "截图(" + x + "," + y + ")→客户区(" + cx + "," + cy + ") 客户区尺寸=" + cw + "x" + ch + " 屏幕=" + Screen.width + "x" + Screen.height;
                _mouseProbeAt = Time.realtimeSinceStartup + 0.35f;
                记("  → 移鼠标 " + _mouseProbe + (note.Length > 0 ? " 说明=" + note : ""));
            }
            catch (Exception e) { 记("  !! 移鼠标失败 " + e.GetType().Name + " " + e.Message); }
            return true;
        }


        // 走系统级真按键（keybd_event）：游戏里有些热键读的是 Input.GetKeyDown，不认 KeyBoardEventHander 总线，
        // 例如月光塔的 E（切换月相）。先抢前台再按下，否则键会打进别的窗口。
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, System.UIntPtr dwExtraInfo);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        static bool RealKey(JObject st)
        {
            string key = st != null && st["键"] != null ? st["键"].ToString() : "e";
            int holdMs = st != null && st["按住毫秒"] != null ? (int)st["按住毫秒"] : 60;
            byte vk = 0;
            if (key.Length == 1)
            {
                char c = char.ToUpperInvariant(key[0]);
                vk = (byte)c;                                  // A-Z 与数字的虚拟键码就是 ASCII
            }
            else
            {
                string k = key.ToLowerInvariant();
                if (k == "esc" || k == "escape") vk = 0x1B;
                else if (k == "space") vk = 0x20;
                else if (k == "enter") vk = 0x0D;
                else if (k == "tab") vk = 0x09;
                else if (k.StartsWith("f") && int.TryParse(k.Substring(1), out int fn) && fn >= 1 && fn <= 12) vk = (byte)(0x70 + fn - 1);
            }
            if (vk == 0) { 记("  !! 真实按键：不认识 '" + key + "'"); return true; }
            try
            {
                IntPtr hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                IntPtr fg = GetForegroundWindow();
                uint fgPid = 0; uint fgThread = GetWindowThreadProcessId(fg, out fgPid);
                if (fgPid != myPid && hwnd != IntPtr.Zero)
                {
                    // 后台进程调 SetForegroundWindow 会被前台锁挡掉：先把自己的线程挂到当前前台线程上，再抢
                    uint myThread = GetCurrentThreadId();
                    bool attached = AttachThreadInput(myThread, fgThread, true);
                    SetForegroundWindow(hwnd);
                    AttachThreadInput(myThread, fgThread, false);
                    System.Threading.Thread.Sleep(120);
                    IntPtr fg2 = GetForegroundWindow();
                    uint fgPid2 = 0; GetWindowThreadProcessId(fg2, out fgPid2);
                    记("  [真实按键] 前台 " + (attached ? "已挂线程" : "未挂线程") + "：前=" + fgPid + " 后=" + fgPid2 + " 本进程=" + myPid
                        + (fgPid2 == myPid ? "（抢到了）" : "（没抢到，键可能没进游戏）"));
                }
                else
                {
                    记("  [真实按键] 前台已是本进程（pid=" + fgPid + "）");
                }
                keybd_event(vk, 0, 0, System.UIntPtr.Zero);
                System.Threading.Thread.Sleep(holdMs);
                keybd_event(vk, 0, 2, System.UIntPtr.Zero);
                记("  → 真实按键 '" + key + "'（vk=0x" + vk.ToString("X2") + "，按住 " + holdMs + "ms，已抢前台）");
            }
            catch (Exception e) { 记("  !! 真实按键失败 " + e.GetType().Name + " " + e.Message); }
            return true;
        }


        // 反射写字段：给"必须由 mod 自己状态驱动"的测试用（例如 小九的 MoonExManager.Instance.currentTower）。
        // 参数：类型=类名（简单名即可）/ 单例=静态属性或字段名（可省）/ 字段=实例字段或属性名 /
        //       塔=用名字匹配场上塔（赋 Tower）| 值=基本值（true/false/数字/字符串）
        // 把 JSON 读出来的值转成目标成员类型（bool/int/float/枚举/string），转不了就原样交回去让 SetValue 报错。
        static object Coerce(object value, Type target)
        {
            if (value == null || target == null) return value;
            if (target.IsInstanceOfType(value)) return value;
            try
            {
                if (target == typeof(bool)) return Convert.ToBoolean(value);
                if (target.IsEnum) return value is string ? Enum.Parse(target, (string)value, true) : Enum.ToObject(target, Convert.ToInt64(value));
                if (target == typeof(string)) return value.ToString();
                return Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch { return value; }
        }

        static bool SetFieldByReflection(JObject st)
        {
            string typeName = S(st, "类型");
            string singleton = S(st, "单例");
            string fieldName = S(st, "字段");
            string towerName = S(st, "塔");
            if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(fieldName)) { 记("  !! 设字段：要给 类型= 字段="); return true; }

            Type type = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("Unity") || an.StartsWith("System") || an.Contains("BepInEx") || an.Contains("Harmony")) continue;
                Type[] ts; try { ts = asm.GetTypes(); } catch { continue; }
                type = ts.FirstOrDefault(t => t.Name == typeName) ?? ts.FirstOrDefault(t => t.FullName == typeName)
                    ?? ts.FirstOrDefault(t => t.FullName != null && t.FullName.EndsWith("." + typeName));
                if (type != null) break;
            }
            if (type == null) { 记("  !! 设字段：找不到类型 " + typeName); return true; }

            object target = null;
            if (!string.IsNullOrEmpty(singleton))
            {
                const BindingFlags SB = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                var pf = type.GetProperty(singleton, SB);
                if (pf != null) { try { target = pf.GetValue(null, null); } catch { } }
                if (target == null) { var ff = type.GetField(singleton, SB); if (ff != null) { try { target = ff.GetValue(null); } catch { } } }
                if (target == null) { 记("  !! 设字段：" + type.Name + "." + singleton + " 取不到实例"); return true; }
            }
            else
            {
                var inst = Resources.FindObjectsOfTypeAll(type).FirstOrDefault();
                if (inst == null) { 记("  !! 设字段：" + type.Name + " 场上没有实例"); return true; }
                target = inst;
            }

            object value = null;
            if (!string.IsNullOrEmpty(towerName))
            {
                Tower pick = null;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
                {
                    if (t == null || t.TowerData == null || HierarchyBuilder.IsTemplate(t)) continue;
                    if (t.TowerData.towerName != null && t.TowerData.towerName.Contains(towerName)) { pick = t; break; }
                }
                if (pick == null) { 记("  !! 设字段：场上没有名字含「" + towerName + "」的塔"); return true; }
                value = pick;
            }
            else
            {
                var tok = st["值"];
                if (tok != null && tok.Type != JTokenType.Null)
                {
                    if (tok.Type == JTokenType.Boolean) value = (bool)tok;
                    else if (tok.Type == JTokenType.Integer) value = Convert.ToInt64(tok);
                    else if (tok.Type == JTokenType.Float) value = Convert.ToDouble(tok);
                    else
                    {
                        string raw = tok.ToString();
                        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) value = true;
                        else if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) value = false;
                        else { double d; value = double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? (object)d : raw; }
                    }
                }
            }

            const BindingFlags IB = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var prop = type.GetProperty(fieldName, IB);
            if (prop != null)
            {
                value = Coerce(value, prop.PropertyType);
                try { prop.SetValue(target, value, null); 记("  → 设字段 " + type.Name + "." + fieldName + " = " + (value == null ? "null" : value.ToString())); }
                catch (Exception e) { 记("  !! 设字段（属性）失败 " + e.GetType().Name + " " + e.Message); }
                return true;
            }
            var fld = type.GetField(fieldName, IB);
            if (fld == null) { 记("  !! 设字段：" + type.Name + " 上没有 " + fieldName); return true; }
            value = Coerce(value, fld.FieldType);
            try
            {
                fld.SetValue(target, value);
                object check = fld.GetValue(target);
                记("  → 设字段 " + type.Name + "." + fieldName + " = " + (value == null ? "null" : value.ToString())
                    + "（回读=" + (check == null ? "null" : check.ToString()) + "）");
            }
            catch (Exception e) { 记("  !! 设字段失败 " + e.GetType().Name + " " + e.Message); }
            return true;
        }


        // 反射读字段/属性：把列表或字典的内容原样打出来（用来核对编辑器塔列表里到底有哪些显示名）。
        // 参数：类型 / 字段 / 单例（可省）/ 上限（默认 200）
        static bool ReadFieldByName(JObject st)
        {
            try { return ReadFieldByName_内(st); }
            catch (Exception e) { 记("  !! 读字段异常 " + e.GetType().Name + ": " + e.Message); return true; }
        }

        static bool ReadFieldByName_内(JObject st)
        {
            string typeName = S(st, "类型");
            string fieldName = S(st, "字段");
            string singleton = S(st, "单例");
            int cap = st != null && st["上限"] != null ? (int)st["上限"] : 200;
            if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(fieldName)) { 记("  !! 读字段：要给 类型= 字段="); return true; }
            if (st != null && st["静态"] != null && (bool)st["静态"]) { /* 仅静态字段：下面用 null 实例 */ }

            Type type = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("Unity") || an.StartsWith("System") || an.Contains("BepInEx") || an.Contains("Harmony")) continue;
                Type[] ts; try { ts = asm.GetTypes(); } catch { continue; }
                type = ts.FirstOrDefault(t => t.Name == typeName) ?? ts.FirstOrDefault(t => t.FullName == typeName);
                if (type != null) break;
            }
            if (type == null) { 记("  !! 读字段：找不到类型 " + typeName); return true; }

            object target = null;
            const BindingFlags SB = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (!string.IsNullOrEmpty(singleton))
            {
                var pf = type.GetProperty(singleton, SB);
                if (pf != null) { try { target = pf.GetValue(null, null); } catch { } }
                if (target == null) { var ff = type.GetField(singleton, SB); if (ff != null) { try { target = ff.GetValue(null); } catch { } } }
            }
            else
            {
                // 静态类（如 塔预制体类）上做 FindObjectsOfTypeAll 会抛 ArgumentNullException，这里兜住
                try { target = Resources.FindObjectsOfTypeAll(type).FirstOrDefault(); } catch { target = null; }
            }
            const BindingFlags IB = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object val = null;
            string how = "";
            var prop = type.GetProperty(fieldName, IB);
            if (prop != null)
            {
                var getter = prop.GetGetMethod(true);
                bool isStaticProp = getter != null && getter.IsStatic;
                if (!isStaticProp && target == null) { 记("  !! 读字段：" + type.Name + " 拿不到实例（" + fieldName + " 是实例属性）"); return true; }
                try { val = prop.GetValue(isStaticProp ? null : target, null); how = "属性"; } catch (Exception e) { 记("  !! 读字段（属性）失败 " + e.Message); return true; }
            }
            if (how.Length == 0)
            {
                var fld = type.GetField(fieldName, IB | BindingFlags.Static);
                if (fld == null) { 记("  !! 读字段：" + type.Name + " 上没有 " + fieldName); return true; }
                if (!fld.IsStatic && target == null) { 记("  !! 读字段：" + type.Name + " 拿不到实例（" + fieldName + " 是实例字段）"); return true; }
                try { val = fld.GetValue(fld.IsStatic ? null : target); how = "字段"; } catch (Exception e) { 记("  !! 读字段失败 " + e.Message); return true; }
            }
            if (val == null) { 记("  → 读字段 " + type.Name + "." + fieldName + " = null"); return true; }

            var sb = new StringBuilder();
            int n = 0;
            if (val is System.Collections.IEnumerable en && !(val is string))
            {
                foreach (var item in en)
                {
                    if (n >= cap) { sb.AppendLine("  …（到上限）"); break; }
                    string s;
                    if (item != null && item.GetType().IsGenericType && item.GetType().GetProperty("Key") != null)
                    {
                        var k = item.GetType().GetProperty("Key")?.GetValue(item, null);
                        var v = item.GetType().GetProperty("Value")?.GetValue(item, null);
                        s = "[" + n + "] " + (k ?? "null") + " = " + (v ?? "null");
                    }
                    else s = "[" + n + "] " + (item == null ? "null" : item.ToString());
                    sb.AppendLine(s);
                    n++;
                }
            }
            else sb.AppendLine("单个值 = " + val);
            记("  → 读字段 " + type.Name + "." + fieldName + "（" + how + "，共 " + n + " 项，类型=" + val.GetType().Name + "）" + Environment.NewLine + sb);
            return true;
        }


        // 在光标处滚轮（只滚不点）：IMGUI 的 ScrollView 靠滚轮翻页，用来把页面滚到"升级/自制属性"那一段。
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, int dx, int dy, int dwData, System.UIntPtr dwExtraInfo);
        const uint MOUSEEVENTF_WHEEL = 0x0800;

        static bool ScrollWheel(JObject st)
        {
            int notches = st != null && st["格数"] != null ? (int)st["格数"] : -3;
            int step = st != null && st["每格"] != null ? (int)st["每格"] : 120;
            try
            {
                for (int i = 0; i < Mathf.Abs(notches); i++)
                {
                    mouse_event(MOUSEEVENTF_WHEEL, 0, 0, notches > 0 ? step : -step, System.UIntPtr.Zero);
                    System.Threading.Thread.Sleep(60);
                }
                记("  → 滚轮 " + notches + " 格（光标处=" + Input.mousePosition.ToString("0") + "）");
            }
            catch (Exception e) { 记("  !! 滚轮失败 " + e.GetType().Name + " " + e.Message); }
            return true;
        }

        static bool DumpUI(JObject st)
        {
            string filter = st != null && st["过滤"] != null ? (string)st["过滤"] : "";
            int limit = st != null && st["上限"] != null ? (int)st["上限"] : 40;
            int n = 0;
            var sb = new StringBuilder();
            foreach (var img in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Image>())
            {
                if (img == null) continue;
                var nm = img.name;
                var path = nm;
                var t = img.transform.parent;
                int depth = 0;
                while (t != null && depth < 3) { path = t.name + "/" + path; t = t.parent; depth++; }
                if (!string.IsNullOrEmpty(filter) && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var rt = img.transform as RectTransform;
                sb.AppendLine($"[UI] {path} 激活={img.gameObject.activeInHierarchy} 填充={img.fillAmount:0.00} 位={rt?.anchoredPosition} 尺寸={(rt != null ? rt.sizeDelta.ToString() : "-")} 缩放={(rt != null ? rt.localScale.ToString() : "-")} 宽={(rt != null ? rt.rect.width.ToString("0.0") : "-")}");
                if (++n >= limit) break;
            }
            ModLog.I($"[驱动] UI元素 过滤=\"{filter}\" 命中 {n}{Environment.NewLine}{sb}");
            return true;
        }

        // 截图：交给主线程那一帧去拍（ScreenCapture 只能在主线程调），这里只等文件落盘。
        internal static string PendingShot;

        static bool DoScreenshot(JObject st)
        {
            string name = st != null && st["文件"] != null ? (string)st["文件"] : "shot_" + DateTime.Now.ToString("HHmmss") + ".png";
            int count = st != null && st["张数"] != null ? (int)st["张数"] : 1;
            float gap = st != null && st["间隔"] != null ? (float)st["间隔"] : 0.35f;
            string dir = Path.Combine(BepInEx.Paths.GameRootPath, "BepInEx", "截图");
            Directory.CreateDirectory(dir);
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            int ok = 0;
            if (count <= 1)
            {
                // 主线程要等这一帧结束才真写盘，所以这里只"下单"，不阻塞；后面跟一个 等 0.4 即可
                string one = Path.Combine(dir, stem + ext);
                try { if (File.Exists(one)) File.Delete(one); } catch { }
                PendingShot = one;
                if (CurtainKeeper.Visible) ModLog.W("[驱动] 幕布还立着，这张截图大概率是黑的: " + one);
                ModLog.I("[驱动] 安排截图 " + one);
                return true;
            }
            for (int i = 1; i <= count; i++)
            {
                string fileName = count == 1 ? (stem + ext) : $"{stem}_{i}{ext}";
                string full = Path.Combine(dir, fileName);
                try { if (File.Exists(full)) File.Delete(full); } catch { }
                // 拍一张可能要跨帧，且偶尔会拍空；最多试 3 次，认"文件在长大且是 PNG"才算成
                for (int attempt = 1; attempt <= 3 && !IsUsablePng(full); attempt++)
                {
                    PendingShot = full;
                    float t0 = Time.realtimeSinceStartup;
                    while (Time.realtimeSinceStartup - t0 < 4f && !IsUsablePng(full))
                        System.Threading.Thread.Sleep(80);
                }
                if (IsUsablePng(full))
                {
                    ok++;
                    ModLog.I($"[驱动] 截图 {fileName}（{new FileInfo(full).Length / 1024} KB，帧={Time.frameCount} timeScale={Time.timeScale:0.##}）");
                }
                else ModLog.W("[驱动] FAIL 截图（4s×3 次没拍到）" + full);
                if (i < count) System.Threading.Thread.Sleep((int)(gap * 1000));
            }
            return ok > 0;
        }

        static bool IsUsablePng(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var fi = new FileInfo(path);
                if (fi.Length < 2048) return false;               // 还没写完
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var sig = new byte[8];
                    if (fs.Read(sig, 0, 8) != 8) return false;
                    return sig[0] == 0x89 && sig[1] == 0x50 && sig[2] == 0x4E && sig[3] == 0x47;
                }
            }
            catch { return false; }
        }

        // 等粒子：轮询"场上有粒子的系统数/粒子总数"，够数就返回（用来抓"正好有特效在放"的那一帧存档）。
        static bool WaitParticles(JObject st)
        {
            int need = st != null && st["至少"] != null ? (int)st["至少"] : 1;
            float cap = st != null && st["上限秒"] != null ? (float)st["上限秒"] : 12f;
            float t0 = Time.realtimeSinceStartup;
            int alive = 0, total = 0;
            while (Time.realtimeSinceStartup - t0 < cap)
            {
                alive = 0; total = 0;
                foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
                {
                    int c = ps.particleCount;
                    if (c <= 0) continue;
                    alive++; total += c;
                }
                if (alive >= need)
                {
                    ModLog.I($"[驱动] 等粒子：{alive} 个系统共 {total} 颗粒子（用时 {Time.realtimeSinceStartup - t0:0.0}s）");
                    return true;
                }
                System.Threading.Thread.Sleep(100);
            }
            ModLog.W($"[驱动] FAIL 等粒子：{cap:0.#}s 内只等到 {alive} 个系统 {total} 颗（要 {need} 个系统）");
            return false;
        }

        static bool FastFindEnemies(JObject st)
        {
            int need = st != null && st["至少"] != null ? (int)st["至少"] : 1;
            float spd = st != null && st["倍速"] != null ? (float)st["倍速"] : 22f;
            float cap = st != null && st["上限秒"] != null ? (float)st["上限秒"] : 120f;

            int n = Count<Enemy>();
            if (n >= need)
            {
                Time.timeScale = 0f;
                记("  → 快速找到敌人 敌=" + n + "，已暂停 timeScale=0");
                return true;
            }
            if (_stepStart <= 0f) _stepStart = _now;
            if (_now - _stepStart > cap)
            {
                Time.timeScale = 1f;
                记("  !! 快速找敌超时（" + cap + " 秒）敌=" + n + " < " + need);
                return true;
            }
            Time.timeScale = spd;
            if (_now - _lastFastLog > 4f)
            {
                _lastFastLog = _now;
                var ls = Singleton<LevelStateManager>.Instance;
                var tm = Singleton<LevelTimeManager>.Instance;
                记("  · 快进 " + spd + "× 敌=" + n + " 状态=" + (ls == null ? "?" : ((int)ls.CurrentLevelState).ToString())
                    + " 天=" + (tm == null ? "?" : tm.CurrentDay.ToString()) + " " + (tm == null ? "" : tm.TimeState.ToString())
                    + " " + (tm == null ? 0f : tm.CurrentSecond).ToString("0") + "s  timeScale=" + Time.timeScale.ToString("0"));
            }
            return false;
        }

        static float _lastFastLog;

        // 立刻刷怪：不等时钟走到刷怪点，直接借原版 EnemySpawnpoint.SpawnEnemy 出怪。
        // 预制体优先问 MapMod.EnemyPrefabCache（mod 关卡用它解析名字），退路才是工程里的 Enemy 原型。
        static bool SpawnEnemiesNow(JObject st)
        {
            string name = S(st, "名");
            int count = st != null && st["数"] != null ? (int)st["数"] : 1;
            float strength = st != null && st["强度"] != null ? (float)st["强度"] : 3f;

            var sps = Resources.FindObjectsOfTypeAll<EnemySpawnpoint>();
            EnemySpawnpoint sp = null;
            // 靠塔：挑离那座塔最近的刷怪点。不指定时取第一个（老行为）。
            // 为什么需要：塔造在"离刷怪点最近"的格子上，但造怪取的是"第一个"刷怪点，
            // 两者不是同一个点时怪就刷在射程外，塔永远 目标=null（法术塔那只十字架一直测不到）。
            string near = S(st, "靠塔");
            if (!string.IsNullOrEmpty(near))
            {
                Vector3 anchor = Vector3.zero; bool got = false;
                foreach (var tw3 in UnityEngine.Object.FindObjectsOfType<Tower>())
                {
                    if (tw3 == null) continue;
                    if (tw3.GetType().Name != near && tw3.name.Replace("(Clone)", "").Trim() != near) continue;
                    anchor = tw3.transform.position; got = true; break;
                }
                if (got)
                {
                    float best = float.MaxValue;
                    foreach (var x in sps)
                    {
                        if (x == null || !x.gameObject.activeInHierarchy) continue;
                        float d = ((Vector2)x.transform.position - (Vector2)anchor).sqrMagnitude;
                        if (d < best) { best = d; sp = x; }
                    }
                    记("  → 造怪：靠近 " + near + " 的刷怪点 " + (sp != null ? sp.name + " 距离=" + Mathf.Sqrt(best).ToString("0.0") : "没找到"));
                }
            }
            if (sp == null) foreach (var x in sps) if (x != null && x.gameObject.activeInHierarchy) { sp = x; break; }
            if (sp == null) { 记("  !! 造怪：场上没有刷怪点"); return true; }

            GameObject prefab = null;
            try
            {
                var cache = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(x => { try { return x.GetType("MapMod.EnemyPrefabCache", false); } catch { return null; } })
                    .FirstOrDefault(x => x != null);
                var m = cache?.GetMethod("GetEnemyPrefab", BindingFlags.Public | BindingFlags.Static);
                if (m != null) prefab = m.Invoke(null, new object[] { name }) as GameObject;
            }
            catch { }

            if (prefab == null)
            {
                foreach (var e in Resources.FindObjectsOfTypeAll<Enemy>())
                {
                    if (e == null) continue;
                    var go = e.gameObject;
                    bool asset; try { asset = !go.scene.IsValid(); } catch { asset = false; }
                    if (!asset) continue;
                    var tn = e.GetType().Name;
                    if (tn == name || tn.Contains(name) || go.name.Contains(name)) { prefab = go; break; }
                }
            }
            if (prefab == null) { 记("  !! 造怪：找不到敌人预制体 " + name); return true; }

            int ok = 0;
            for (int i = 0; i < count; i++)
            {
                try { sp.SpawnEnemy(prefab, strength); ok++; }
                catch (Exception e) { 记("  !! 造怪异常 " + e.GetType().Name + " " + e.Message); break; }
            }
            记("  → 造怪 " + name + " ×" + ok + "/" + count + "（刷怪点 " + sp.name + "，强度 " + strength + "）");
            return true;
        }

        static string NodePath(Transform t)
        {
            if (t == null) return "?";
            var s = t.name;
            var p = t.parent;
            int guard = 0;
            while (p != null && guard++ < 6) { s = p.name + "/" + s; p = p.parent; }
            return s;
        }

        /// <summary>弹字段：把一颗子弹的所有 float/int 字段打出来（找真正在倒计时的那个寿命字段）。</summary>
        static bool DumpBulletFloats(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Bullet>();
            if (all.Length == 0) { 记("  [弹字段] 没有子弹"); return true; }
            var b = all[0];
            var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var parts = new List<string>();
            foreach (var f in typeof(Bullet).GetFields(bf))
            {
                try
                {
                    var v = f.GetValue(b);
                    if (v is float) parts.Add(f.Name + "=" + ((float)v).ToString("0.000"));
                    else if (v is int) parts.Add(f.Name + "=" + v);
                }
                catch { }
            }
            记("  [弹字段] " + string.Join("  ", parts.ToArray()) + "   (弹数=" + all.Length + ", timeScale=" + Time.timeScale.ToString("0.##") + ")");
            return true;
        }

        /// <summary>弹时钟：子弹到底停没停？刚体是不是还在模拟？寿命字段走到哪了？</summary>
        /// <summary>敌人会不会走：报 状态/路径点/第几段/目标/速度倍率/刚体/数据，第二次调用再给位移。
        /// 「别的东西都在动，就这一堆不动」这种描述，只有位移数能判定。</summary>
        static readonly System.Collections.Generic.Dictionary<int, Vector3> _enemyPosBase = new System.Collections.Generic.Dictionary<int, Vector3>();

        static bool DumpEnemyMotion(JObject st)
        {
            int limit = I(st, "上限", 8);
            var all = UnityEngine.Object.FindObjectsOfType<Enemy>();
            int moving = 0;
            foreach (var e in all) if (e != null && e.EnemyState == EnemyState.Moving) moving++;
            float curSec = 0f;
            try { curSec = Singleton<LevelTimeManager>.Instance != null ? Singleton<LevelTimeManager>.Instance.CurrentSecond : 0f; } catch { }
            记("  [敌诊断] 游戏秒=" + curSec.ToString("0.00") + " timeScale=" + Time.timeScale.ToString("0.##")
                + " dt=" + Time.deltaTime.ToString("0.0000") + " 敌人=" + all.Length + " 状态Moving=" + moving);
            var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var fTL = typeof(Enemy).GetField("targetList", bf);
            var fCC = typeof(Enemy).GetField("currentCount", bf);
            var fTP = typeof(Enemy).GetField("targetPosition", bf);
            var fSM = typeof(Enemy).GetField("speedMulRate", bf);
            var fED = typeof(Enemy).GetField("enemyData", bf);
            int shown = 0;
            foreach (var e in all)
            {
                if (e == null || shown >= limit) continue;
                shown++;
                var p = e.transform.position;
                var rb = e.GetComponent<Rigidbody2D>();
                string tlCount = "?", tp = "?", sm = "?", ed = "?";
                try { var tl = fTL != null ? fTL.GetValue(e) as System.Collections.IList : null; tlCount = tl == null ? "null" : tl.Count.ToString(); } catch { }
                try { var v = fTP != null ? fTP.GetValue(e) : null; tp = (v is Vector3) ? ((Vector3)v).x.ToString("0.00") + "," + ((Vector3)v).y.ToString("0.00") : "?"; } catch { }
                try { sm = fSM != null ? ((float)fSM.GetValue(e)).ToString("0.000") : "?"; } catch { }
                try
                {
                    var d = fED != null ? fED.GetValue(e) as UnityEngine.Object : null;
                    ed = d == null ? "null" : (d.name + " maxSpeed=" + e.MaxSpeed.ToString("0.00"));
                }
                catch { ed = "读失败"; }
                bool has = false; float dx = 0f, dy = 0f;
                int id = e.GetInstanceID();
                if (_enemyPosBase.ContainsKey(id)) { var b0 = _enemyPosBase[id]; dx = p.x - b0.x; dy = p.y - b0.y; has = true; }
                else _enemyPosBase[id] = p;
                记("     敌" + shown + " " + e.GetType().Name + "@(" + p.x.ToString("0.00") + "," + p.y.ToString("0.00") + ")"
                   + " 状态=" + e.EnemyState
                   + " 路径点=" + tlCount + " 第几段=" + (fCC != null ? fCC.GetValue(e) : "?")
                   + " 目标=" + tp + " 速度倍率=" + sm
                   + " 刚体=" + (rb == null ? "null" : ("type=" + rb.bodyType + " 睡=" + rb.IsSleeping() + " 速度=" + rb.velocity.magnitude.ToString("0.00")))
                   + " 数据=" + ed
                   + (has ? (" 位移=" + dx.ToString("0.000") + "," + dy.ToString("0.000")) : " 位移=基线"));
            }
            // 汇总：用来做"同一张档读两次"的对照 —— 单只敌人的 instanceID 每次都不一样，
            // 但"只数 / 平均速度 / 平均速度倍率 / 位置总和"这些聚合量应当逐位一致。
            try
            {
                double sv = 0, sm = 0, sx = 0, sy = 0; int n = 0;
                foreach (var e in all)
                {
                    if (e == null) continue;
                    var rb = e.GetComponent<Rigidbody2D>();
                    if (rb != null) sv += rb.velocity.magnitude;
                    sm += e.SpeedMulRate;
                    sx += e.transform.position.x; sy += e.transform.position.y;
                    n++;
                }
                if (n > 0)
                    记("  [敌诊断] 汇总 只数=" + n
                        + " 平均速度=" + (sv / n).ToString("0.0000")
                        + " 平均倍率=" + (sm / n).ToString("0.0000")
                        + " 位置和=(" + sx.ToString("0.00") + "," + sy.ToString("0.00") + ")");
            }
            catch { }
            记("  [敌诊断] 基线 " + _enemyPosBase.Count + " 只（同一次运行里再调一次就给位移）");
            return true;
        }

        /// <summary>把某座塔的 lockTarget 故意绑成它自己：game 的 TargetExsit 会认为"目标存在且激活"，
        /// 但 GetComponent&lt;Enemy&gt;() 是 null —— 用来验证通用守卫真的拦得住"每帧 NRE"那种局面。</summary>
        static bool BreakTowerLock(JObject st)
        {
            string want = S(st, "类型");
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null || t.TowerData == null) continue;
                if (!string.IsNullOrEmpty(want) && t.GetType().Name != want) continue;
                try
                {
                    ReflectionCache.Tower_LockTarget(t) = t.transform;
                    t.TowerActiveState = TowerActiveState.Attack;
                    记("  → 已把 " + t.GetType().Name + "@(" + t.transform.position.x.ToString("0.0") + ","
                        + t.transform.position.y.ToString("0.0") + ") 的 lockTarget 绑成它自己，状态=Attack（等几秒看守卫）");
                }
                catch (System.Exception e) { 记("  !! 坏目标失败: " + e.GetType().Name + " " + e.Message); }
                return true;
            }
            记("  !! 没找到可用的塔（先 造塔类）");
            return true;
        }

        static bool DumpBulletClocks(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Bullet>();
            记("  [弹时钟] timeScale=" + Time.timeScale.ToString("0.##") + " 子弹=" + all.Length);
            int shown = 0;
            foreach (var b in all)
            {
                if (b == null || shown >= 3) continue;
                shown++;
                var rb = b.GetComponent<Rigidbody2D>();
                string life = "?", remain = "?";
                try
                {
                    var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                    var f1 = typeof(Bullet).GetField("bulletExsitTime", bf);
                    var f2 = typeof(Bullet).GetField("exsitTime", bf);
                    life = f1 != null ? ((float)f1.GetValue(b)).ToString("0.000") : "无字段";
                    remain = f2 != null ? ((float)f2.GetValue(b)).ToString("0.000") : "无字段";
                }
                catch (System.Exception ex) { life = "读失败:" + ex.GetType().Name; }
                var p = b.transform.position;
                记("     弹" + shown + " 位=(" + p.x.ToString("0.00") + "," + p.y.ToString("0.00") + ")"
                    + " 刚体=" + (rb == null ? "null" : ("type=" + rb.bodyType + " 模拟=" + rb.simulated + " 睡=" + rb.IsSleeping()
                        + " 速度=" + rb.velocity.magnitude.ToString("0.00") + " 重力=" + rb.gravityScale.ToString("0.00")))
                    + " 寿命=" + life + " 剩余=" + remain);
            }
            try
            {
                int n = 0; var sb = new StringBuilder();
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    var tn = mb.GetType().Name;
                    if (tn.IndexOf("Vfx", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Effect", StringComparison.OrdinalIgnoreCase) < 0
                        && tn.IndexOf("Trail", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (n++ < 8) sb.Append(" ").Append(tn).Append("@")
                        .Append(mb.transform.position.x.ToString("0.0")).Append(",").Append(mb.transform.position.y.ToString("0.0"));
                }
                记("  [弹时钟] 特效类组件共 " + n + " 个：" + sb.ToString());
            }
            catch (System.Exception ex) { 记("  [弹时钟] 特效枚举失败: " + ex.Message); }
            try
            {
                int ps = 0, trc = 0, lrc = 0, beam = 0;
                foreach (var p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>()) if (p != null && p.gameObject.activeInHierarchy) ps++;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TrailRenderer>()) if (t != null && t.gameObject.activeInHierarchy) trc++;
                foreach (var l in UnityEngine.Object.FindObjectsOfType<LineRenderer>()) if (l != null && l.gameObject.activeInHierarchy) lrc++;
                foreach (var m in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (m == null) continue;
                    var n = m.GetType().Name;
                    if (n.IndexOf("Vfx", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("Effect", StringComparison.OrdinalIgnoreCase) >= 0) beam++;
                }
                记("  [弹时钟] 活动特效：粒子=" + ps + " 拖尾组件=" + trc + " 线段=" + lrc + " 特效类组件=" + beam);
            }
            catch (System.Exception ex) { 记("  [弹时钟] 计数失败: " + ex.Message); }
            return true;
        }

        /// <summary>弹结构：把前几颗子弹的整棵层级 + 每个节点的组件类型打出来（找拖尾到底挂在哪个节点上）。</summary>
        static bool DumpBulletTree(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Bullet>();
            记("  [弹结构] 子弹总数=" + all.Length);
            int shown = 0;
            foreach (var b in all)
            {
                if (b == null || shown >= 2) continue;
                shown++;
                var trField = b.trailRenderer;
                记("  · 弹" + shown + " 根=" + b.gameObject.name
                    + " 拖尾字段=" + (trField == null ? "null" : (trField.GetType().Name + "@" + NodePath(trField.transform))));
                try
                {
                    var rootP = b.transform.position;
                    Transform trailNode = null;
                    var ttr = b.GetComponentsInChildren<TrailRenderer>(true);
                    if (ttr.Length > 0 && ttr[0] != null) trailNode = ttr[0].transform;
                    string tp = "无";
                    if (trailNode != null)
                    {
                        var wp = trailNode.position;
                        var lp = trailNode.localPosition;
                        tp = "节点世界=(" + wp.x.ToString("0.00") + "," + wp.y.ToString("0.00") + ")"
                           + " 本地=(" + lp.x.ToString("0.00") + "," + lp.y.ToString("0.00") + ")"
                           + " 局部缩放=" + trailNode.localScale.ToString("0.00")
                           + " 与根距离=" + Vector2.Distance(wp, rootP).ToString("0.00");
                    }
                    记("      根世界=(" + rootP.x.ToString("0.00") + "," + rootP.y.ToString("0.00") + ") 拖尾" + tp);
                }
                catch (System.Exception ex) { 记("      位置读取失败: " + ex.Message); }
                var all2 = b.GetComponentsInChildren<Transform>(true);
                foreach (var t in all2)
                {
                    var comps = t.GetComponents<Component>();
                    var names = new List<string>();
                    foreach (var c in comps)
                    {
                        if (c == null) continue;
                        string extra = "";
                        var tr = c as TrailRenderer;
                        if (tr != null) extra = "[点数=" + tr.positionCount + " 启用=" + tr.enabled + " 发射=" + tr.emitting
                            + " time=" + tr.time.ToString("0.00") + " minDist=" + tr.minVertexDistance.ToString("0.000")
                            + " 宽=" + tr.widthMultiplier.ToString("0.00") + " mat=" + (tr.sharedMaterial == null ? "null" : tr.sharedMaterial.name) + "]";
                        var lr = c as LineRenderer;
                        if (lr != null) extra = "[点数=" + lr.positionCount + " 启用=" + lr.enabled + "]";
                        names.Add(c.GetType().Name + extra);
                    }
                    记("      " + NodePath(t) + " :: " + string.Join(", ", names.ToArray()));
                }
            }
            return true;
        }

        static bool DiagnoseBullets(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Bullet>();
            int moving = 0, withTrail = 0, fieldNull = 0, fieldMismatch = 0, points = 0;
            var sb = new StringBuilder();
            int shown = 0;
            foreach (var b in all)
            {
                if (b == null) continue;
                var rb = b.GetComponent<Rigidbody2D>();
                if (rb != null && rb.velocity.magnitude > 0.01f) moving++;

                var tr = b.GetComponent<TrailRenderer>();
                if (tr != null) { withTrail++; points += tr.positionCount; }
                if (b.trailRenderer == null) fieldNull++;
                else if (tr != null && b.trailRenderer != tr) fieldMismatch++;

                if (shown < 3)
                {
                    shown++;
                    sb.Append(Environment.NewLine + "    弹" + shown + " 速="
                        + (rb == null ? "?" : rb.velocity.magnitude.ToString("0.00"))
                        + " 拖尾字段=" + (b.trailRenderer == null ? "null" : "有值")
                        + " 拖尾组件=" + (tr == null ? "null" : ("点数=" + tr.positionCount + " 发射=" + tr.emitting + " 启用=" + tr.enabled + " 时间=" + tr.time.ToString("0.00")))
                        + " 位=(" + b.transform.position.x.ToString("0.00") + "," + b.transform.position.y.ToString("0.00") + ")");
                    try
                    {
                        var srs = b.GetComponentsInChildren<SpriteRenderer>(true);
                        var parts = new List<string>();
                        foreach (var sr in srs)
                        {
                            if (sr == null) continue;
                            parts.Add(sr.gameObject.name + ":sprite=" + (sr.sprite == null ? "null" : sr.sprite.name)
                                + "/mat=" + (sr.sharedMaterial == null ? "null" : sr.sharedMaterial.name)
                                + "/色=" + ColorUtility.ToHtmlStringRGBA(sr.color));
                        }
                        if (tr != null)
                            parts.Add("Trail:mat=" + (tr.sharedMaterial == null ? "null" : tr.sharedMaterial.name)
                                + "/tex=" + tr.textureMode + "/宽=" + tr.widthMultiplier.ToString("0.00")
                                + "/起点宽=" + tr.startWidth.ToString("0.00") + "/终点宽=" + tr.endWidth.ToString("0.00")
                                + "/颜色=" + ColorUtility.ToHtmlStringRGBA(tr.startColor));
                        sb.Append(Environment.NewLine + "      渲染: " + string.Join(" | ", parts.ToArray()));
                    }
                    catch (System.Exception ex) { sb.Append(" 渲染读取失败:" + ex.Message); }
                }
            }
            记("  [弹诊断] 总数=" + all.Length + " 速度>0.01的=" + moving + " 有拖尾=" + withTrail
                + " 拖尾字段null=" + fieldNull + " 拖尾字段≠自身组件=" + fieldMismatch
                + " 拖尾点数合计=" + points
                + " 播种 弹=" + LevelSaveMod.Core.SnapshotRestore.SeedBullets
                + " 点=" + LevelSaveMod.Core.SnapshotRestore.SeedPoints + sb);
            return true;
        }

        /// <summary>塔的活体诊断：类型 / 名称 / 等级 / 形态 / 状态 / 血量 / 位置。</summary>
        // 直接改塔的状态（等级/血量/充能），用来验证"升级过的塔"能不能原样回来。
        // 用反射写字段：游戏版本之间 Tower 的属性实现改过（字段/属性都可能），反射两种都能写。
        static bool SetTowerState(JObject st)
        {
            int level = st != null && st["级"] != null ? (int)st["级"] : 0;
            float hp = st != null && st["血"] != null ? (float)st["血"] : 0f;
            float radius = st != null && st["半径"] != null ? (float)st["半径"] : 3f;
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            Vector3? center = null;
            int touched = 0;
            foreach (var t in all)
            {
                if (t == null || HierarchyBuilder.IsTemplate(t)) continue;
                if (center == null) center = t.transform.position;
                else if (Vector2.Distance(new Vector2(t.transform.position.x, t.transform.position.y),
                                           new Vector2(center.Value.x, center.Value.y)) > radius) continue;
                if (level > 0) { try { SetMember(t, "Level", level); } catch { } }
                if (hp > 0f) { try { SetMember(t, "Health", hp); } catch { } }
                touched++;
            }
            记("  → 塔设定 级=" + level + " 血=" + hp + " 改动塔=" + touched + "/" + all.Length);
            return touched > 0;
        }

        // 给场上已有的塔加 buff，不新建。默认只挑 MoonTower：它已经建好、玩家可能手动升过级，
        // 这里直接把属性覆盖回指定值（尤其是弹片数=SpecialElementType.ShrapnelNumber，升级升出来的只有一百来）。
        static bool BuffTowers(JObject st)
        {
            string typeName = S(st, "类型"); if (string.IsNullOrEmpty(typeName)) typeName = "MoonTower";
            float hp = st != null && st["血"] != null ? (float)st["血"] : 100000000f;
            float dmg = st != null && st["伤害"] != null ? (float)st["伤害"] : 100000000f;
            float cd = st != null && st["冷却"] != null ? (float)st["冷却"] : 0.05f;
            int bullets = st != null && st["弹片"] != null ? (int)st["弹片"] : 100000000;
            float range = st != null && st["射程"] != null ? (float)st["射程"] : 15f;

            int hit = 0;
            float lastShrapnel = -1f;
            foreach (var tower in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (tower == null || HierarchyBuilder.IsTemplate(tower)) continue;
                if (tower.GetType().Name != typeName) continue;
                try { SetMember(tower, "maxHealthEncrease", (int)hp - tower.TowerData.maxHealth); } catch { }
                try { SetMember(tower, "Health", (int)hp); } catch { }
                try { SetMember(tower, "attackPowerEncrease", dmg); } catch { }
                try { SetMember(tower, "attackPowerMulRate", 1f); } catch { }
                try { SetMember(tower, "attackTimeDecrease", Mathf.Max(0f, tower.TowerData.attackTime - cd)); } catch { }
                try { SetMember(tower, "attackTimeMulRate", 1f); } catch { }
                try { SetMember(tower, "attackRangeEncrease", Mathf.Max(0f, range - tower.TowerData.attackRange)); } catch { }
                try { tower.AddSpecialElementValue(SpecialElementType.ShrapnelNumber, bullets); } catch { }
                try { lastShrapnel = tower.GetSpecialElementValue(SpecialElementType.ShrapnelNumber); } catch { }
                hit++;
            }
            记("  → 塔增益 " + typeName + " 命中 " + hit + " 座：血=" + hp + " 伤害=" + dmg
                + " 冷却=" + cd + " 要求弹片=" + bullets + " 实际弹片=" + lastShrapnel + " 射程=" + range);
            return hit > 0;
        }

        // 在锚点塔（默认关底那颗 SunTower）旁边建一座指定类型的塔，属性顶到离谱值。
        // 全部走 Tower 的"实例增量"字段（maxHealthEncrease / attackPowerEncrease / attackTimeDecrease /
        // bulletNumberEncrease / attackRangeEncrease），**不碰 TowerData_SO** —— 那是共享 ScriptableObject，
        // 改它会污染所有同名塔，还会被写进快照。锚点周围按圈找第一个 CanBuild 的格子。
        static bool BuildSuperTower(JObject st)
        {
            var mtm = Singleton<MapTowerManager>.Instance;
            var gm = Singleton<ConstManager>.Instance;
            if (mtm == null || gm == null || gm.gameConstConfig == null)
            { 记("  !! 超级塔 缺少管理器"); _fail++; return true; }

            string typeName = S(st, "类型"); if (string.IsNullOrEmpty(typeName)) typeName = "MoonTower";
            string anchorName = S(st, "靠塔"); if (string.IsNullOrEmpty(anchorName)) anchorName = "SunTower";
            float hp = st != null && st["血"] != null ? (float)st["血"] : 100000000f;
            float dmg = st != null && st["伤害"] != null ? (float)st["伤害"] : 100000000f;
            float cd = st != null && st["冷却"] != null ? (float)st["冷却"] : 0.05f;
            int bullets = st != null && st["弹片"] != null ? (int)st["弹片"] : 100000000;
            float range = st != null && st["射程"] != null ? (float)st["射程"] : 15f;

            Tower anchor = null;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null || HierarchyBuilder.IsTemplate(t)) continue;
                if (t.GetType().Name == anchorName) { anchor = t; break; }
            }
            if (anchor == null) { 记("  !! 超级塔 找不到锚点塔 " + anchorName); _fail++; return true; }

            GameObject proto = null;
            foreach (var p in gm.gameConstConfig.GetAllTowers(true))
            {
                if (p == null || p.GetComponent(typeName) == null) continue;
                var tv0 = p.GetComponent<Tower>();
                if (tv0 == null || tv0.TowerData == null) continue;
                proto = p; break;
            }
            if (proto == null) { 记("  !! 超级塔 找不到原型 " + typeName); _fail++; return true; }

            var protoTower = proto.GetComponent<Tower>();
            Vector2 basePos = anchor.transform.position;
            Vector2 spot = Vector2.zero; bool found = false;
            for (int ring = 1; ring <= 4 && !found; ring++)
                for (int dx = -ring; dx <= ring && !found; dx++)
                    for (int dy = -ring; dy <= ring && !found; dy++)
                    {
                        if (Mathf.Abs(dx) != ring && Mathf.Abs(dy) != ring) continue;
                        var wp = new Vector2(Mathf.Floor(basePos.x) + dx + 0.5f, Mathf.Floor(basePos.y) + dy + 0.5f);
                        if (mtm.CanBuild(wp, protoTower.TowerData.tilemapType)) { spot = wp; found = true; }
                    }
            if (!found) { 记("  !! 超级塔 锚点四圈内没有可建格"); _fail++; return true; }

            GameObject go = null;
            try { go = mtm.BuildTower(proto, spot, false, false); }
            catch (Exception ex) { 记("  !! 超级塔 建造异常: " + ex.Message); _fail++; return true; }
            var tower = go != null ? go.GetComponent<Tower>() : null;
            if (tower == null) { 记("  !! 超级塔 建造失败"); _fail++; return true; }

            try { SetMember(tower, "maxHealthEncrease", (int)hp - tower.TowerData.maxHealth); } catch (Exception ex) { 记("    ! 血量 " + ex.Message); }
            try { SetMember(tower, "Health", (int)hp); } catch (Exception ex) { 记("    ! Health " + ex.Message); }
            try { SetMember(tower, "attackPowerEncrease", dmg); } catch (Exception ex) { 记("    ! 伤害 " + ex.Message); }
            try { SetMember(tower, "attackPowerMulRate", 1f); } catch { }
            try { SetMember(tower, "attackTimeDecrease", Mathf.Max(0f, tower.TowerData.attackTime - cd)); } catch (Exception ex) { 记("    ! 冷却 " + ex.Message); }
            try { SetMember(tower, "attackTimeMulRate", 1f); } catch { }
            try { SetMember(tower, "bulletNumberEncrease", bullets - tower.TowerData.bulletNumber); } catch (Exception ex) { 记("    ! 弹片 " + ex.Message); }
            try { SetMember(tower, "attackRangeEncrease", Mathf.Max(0f, range - tower.TowerData.attackRange)); } catch (Exception ex) { 记("    ! 射程 " + ex.Message); }
            // ★ 弹片数不是 TowerData.bulletNumber：MoonTower.Attack 里读的是
            //   GetSpecialElementValue(SpecialElementType.ShrapnelNumber)，语义是"范围攻击最多命中几个目标"。
            //   只写 bulletNumberEncrease 对这类塔完全无效（实测：敌 389 只死一个/次，塔外照样堆满）。
            try { tower.AddSpecialElementValue(SpecialElementType.ShrapnelNumber, bullets); } catch (Exception ex) { 记("    ! 弹片(特殊元素) " + ex.Message); }

            记("  → 超级塔 " + typeName + " @(" + spot.x.ToString("0.0") + "," + spot.y.ToString("0.0") + ")"
                + " 靠 " + anchorName + "(" + basePos.x.ToString("0.0") + "," + basePos.y.ToString("0.0") + ")"
                + " 血=" + tower.MaxHealth + " 冷却=" + tower.AttackTime.ToString("0.###")
                + " 弹片=" + tower.BulletNumber + " 射程=" + tower.AttackRange.ToString("0.##"));
            return true;
        }

        static void SetMember(object obj, string name, object val)
        {
            var t = obj.GetType();
            while (t != null)
            {
                var pi = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (pi != null && pi.CanWrite) { pi.SetValue(obj, Convert.ChangeType(val, pi.PropertyType)); return; }
                var fi = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (fi != null) { fi.SetValue(obj, Convert.ChangeType(val, fi.FieldType)); return; }
                t = t.BaseType;
            }
            throw new MissingMemberException(name);
        }

        // 关掉挡路的弹窗：mod 关卡进来常连弹几个剧情框，用鼠标点"X"的坐标是不可靠的。
        // 这里按名字找关闭按钮（close/关闭/X）直接调 onClick，点不中就用 Esc 兜底。
        static bool CloseModalsByCode(JObject st)
        {
            int closed = 0;
            for (int pass = 0; pass < 10; pass++)
            {
                bool any = false;
                var btns = Resources.FindObjectsOfTypeAll<UnityEngine.UI.Button>();
                foreach (var b in btns)
                {
                    if (b == null || !b.gameObject.activeInHierarchy) continue;
                    string own = b.name ?? "";
                    string par = b.transform.parent == null ? "" : (b.transform.parent.name ?? "");
                    string s = (own + "/" + par).ToLowerInvariant();
                    if (!(s.Contains("close") || s.Contains("关闭") || s.Contains("shut") || s.Contains("quit") || own.Trim().Equals("x", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    try { b.onClick.Invoke(); closed++; any = true; }
                    catch { }
                }
                if (!any) break;
            }
            记("  → 关弹窗：调用关闭按钮 " + closed + " 次");
            return true;
        }

        // 列出当前活着的 UI 组件（类型名 + 物体名 + 屏幕框），用来认清"挡住画面的那块是什么"。
        static bool ListUiPanels(JObject st)
        {
            var seen = new HashSet<string>();
            var sb = new StringBuilder();
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                var go = mb.gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                Canvas c = null;
                try { c = mb.GetComponentInParent<Canvas>(); } catch { }
                if (c == null) continue;
                var tn = mb.GetType().Name;
                var rt = go.transform as RectTransform;
                float w = 0f, h = 0f;
                if (rt != null) { w = rt.rect.width * c.scaleFactor; h = rt.rect.height * c.scaleFactor; }
                bool big = w > Screen.width * 0.4f && h > Screen.height * 0.3f;
                if (!big && !(tn.Contains("Panel") || tn.Contains("Popup") || tn.Contains("Card") || tn.Contains("Info")
                      || tn.Contains("Window") || tn.Contains("UI") || tn.Contains("Menu"))) continue;
                var img2 = go.GetComponent<UnityEngine.UI.Image>();
                var cg2 = go.GetComponent<CanvasGroup>();
                var key = tn + "@" + go.name + " [" + (int)w + "x" + (int)h + "]"
                    + (img2 != null ? " imgA=" + img2.color.a.ToString("0.00") : "")
                    + (cg2 != null ? " cgA=" + cg2.alpha.ToString("0.00") : "");
                if (!seen.Add(key)) continue;
                if (sb.Length < 1500) sb.Append(Environment.NewLine).Append("    ").Append(key);
            }
            记("  [列UI] 命中 " + seen.Count + " 个：" + sb.ToString());
            return true;
        }

        // 截图前把浮在战斗界面上的信息面板收掉（图鉴/敌人说明/塔 ID 卡这类）。
        // 按类型名匹配，不点坐标：这些面板多是 Image + 自定义点击处理，没有 Button 可调。
        static bool HideOverlayPanels(JObject st)
        {
            int hidden = 0;
            var all = Resources.FindObjectsOfTypeAll<MonoBehaviour>();
            foreach (var mb in all)
            {
                if (mb == null) continue;
                var tn = mb.GetType().Name;
                if (!(tn.Contains("IDCard") || tn.Contains("IdCard") || tn.Contains("InfoPanel")
                      || tn.Contains("Popup") || tn.Contains("Handbook") || tn.Contains("Tujian")
                      || tn.Contains("Describe") || tn.Contains("EventInfo"))) continue;
                var go = mb.gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                if (go.GetComponent<Canvas>() == null && go.transform.parent != null && go.transform.parent.GetComponent<Canvas>() == null)
                {
                    // 只收拾"挂在 Canvas 上的浮层"，别误伤场景里的逻辑组件
                    if (!go.name.ToLowerInvariant().Contains("panel")) continue;
                }
                try { go.SetActive(false); hidden++; }
                catch { }
            }
            // 第二轮：按几何尺寸认"模态遮罩" —— 铺满大半屏的活动 UI，无论叫什么名字都收掉。
            // 名字匹配太脆（灰白里程的图鉴叫 DescribePanel/EventInfo，换个 mod 又叫别的）。
            int byGeometry = 0;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null) continue;
                var go = mb.gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                Canvas c = null;
                try { c = mb.GetComponentInParent<Canvas>(); } catch { }
                if (c == null) continue;
                var rt = go.transform as RectTransform;
                if (rt == null) continue;
                // 用 rect*scaleFactor 量尺寸：GetWorldCorners 在缩放 canvas 的子物体上会退化成 0
                float w = rt.rect.width * c.scaleFactor;
                float h = rt.rect.height * c.scaleFactor;
                if (w < Screen.width * 0.5f || h < Screen.height * 0.35f) continue;
                var nm = go.name.ToLowerInvariant();
                if (nm.Contains("hud") || nm.Contains("root") || nm.Contains("canvas")) continue;
                // 有半透明压暗底板的才算遮罩，避免误收战斗 HUD 的大面板
                bool dim = false;
                var cg = go.GetComponent<CanvasGroup>();
                if (cg != null && cg.alpha > 0.2f) dim = true;
                var img = go.GetComponent<UnityEngine.UI.Image>();
                if (!dim && img != null && img.color.a > 0.2f) dim = true;
                if (!dim) continue;
                try { go.SetActive(false); byGeometry++; }
                catch { }
            }
            记("  → 清面板：收起 " + hidden + " 个浮层（按名字）+ " + byGeometry + " 个全屏遮罩（按尺寸）");
            return true;
        }

        // 用游戏自己的按钮入口开战：StartButton.OnClick() 是 public 的，
        // 比"盲点屏幕坐标"稳得多，也会走完整的关卡开始流程（LevelStart 事件等）。
        static bool StartLevelByCode(JObject st)
        {
            int started = 0;
            var list = Resources.FindObjectsOfTypeAll<StartButton>();
            foreach (var sb in list)
            {
                if (sb == null || !sb.gameObject.activeInHierarchy) continue;
                try { sb.OnClick(); started++; }
                catch (Exception e) { 记("  !! StartButton.OnClick 异常 " + e.GetType().Name + " " + e.Message); }
            }
            // 读档之后再开战：那一排 StartButton 往往还没重建/仍是未激活，按按钮找不到。
            // 退回面板自己的入口 ClickStartButton()，走的是同一条 ContinueGame 链。
            if (started == 0)
            {
                var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                if (pp != null)
                {
                    try { pp.ClickStartButton(); started++; 记("  → 开战_代码：改用 PreparePanelController.ClickStartButton()"); }
                    catch (Exception e) { 记("  !! ClickStartButton 异常 " + e.GetType().Name + " " + e.Message); }
                }
            }
            var ls = Singleton<LevelStateManager>.Instance;
            记("  → 开战_代码：StartButton 共 " + list.Length + " 个，调用 " + started + " 次，状态="
                + (ls == null ? "?" : ((int)ls.CurrentLevelState + "(" + ls.CurrentLevelState + ")")));
            return true;
        }

        // 逐只列敌：mod 的特殊敌人（灰白里程的"芒果形"等）是不是真的在场上、类型对不对，
        // 读档前后各列一次就能对上。
        static bool ListEnemiesNow(JObject st)
        {
            string tag = S(st, "名");
            var all = UnityEngine.Object.FindObjectsOfType<Enemy>();
            Array.Sort(all, (a, b) =>
            {
                int c = a.transform.position.y.CompareTo(b.transform.position.y);
                return c != 0 ? c : a.transform.position.x.CompareTo(b.transform.position.x);
            });
            var byType = new Dictionary<string, int>();
            foreach (var e in all)
            {
                if (e == null) continue;
                var tn = e.GetType().Name;
                byType.TryGetValue(tn, out int c); byType[tn] = c + 1;
            }
            var parts = new StringBuilder();
            foreach (var kv in byType) if (parts.Length < 400) parts.Append(kv.Key).Append("×").Append(kv.Value).Append(" ");
            记("  [敌人清单 " + tag + "] 共 " + all.Length + " 只 类型分布=" + parts.ToString().Trim());
            int i = 0;
            foreach (var e in all)
            {
                if (e == null) continue;
                if (i++ >= 12) break;
                记("    #" + i + " " + e.GetType().Name + "/" + e.gameObject.name + " hp=" + e.Health
                    + " 位=(" + e.transform.position.x.ToString("0.00") + "," + e.transform.position.y.ToString("0.00") + ")"
                    + " 数据=" + DescribeEnemyData(e) + " 图=" + SpriteOf(e) + " 速度=" + SpeedOf(e)
                    + " 父=" + ParentChain(e.transform) + " 活=" + e.gameObject.activeSelf + " 回池=" + ReturnedFlag(e));
            }
            return true;
        }

        // 按组件类型名硬造一只 mod 敌人（芒果形）。mod 自己的注册链断了也能造出来，
        // 目的只有一个：确认这种"预制体拿不到"的敌人到底能不能进存档、能不能读回来。
        static bool SpawnModEnemyByType(JObject st)
        {
            string typeName = S(st, "类型");
            if (string.IsNullOrEmpty(typeName)) typeName = "MangoShapeEnemy";
            Type t = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { t = asm.GetType(typeName, false) ?? asm.GetTypes().FirstOrDefault(x => x.Name == typeName); } catch { }
                if (t != null) break;
            }
            if (t == null) { 记("  → 找不到类型 " + typeName); return false; }

            var sp = UnityEngine.Object.FindObjectsOfType<EnemySpawnpoint>()
                .FirstOrDefault(x => x != null && x.gameObject.activeInHierarchy);
            var pos = sp != null ? sp.transform.position : Vector3.zero;
            var go = new GameObject(typeName + "_测试");
            go.transform.position = pos;
            Component comp;
            try { comp = go.AddComponent(t); }
            catch (System.Exception ex)
            {
                记("  → AddComponent 失败 " + ex.GetType().Name + ": " + ex.Message);
                UnityEngine.Object.DestroyImmediate(go);
                return false;
            }
            var e = comp as Enemy;
            if (e == null) { 记("  → 不是 Enemy"); UnityEngine.Object.DestroyImmediate(go); return false; }

            var any = UnityEngine.Object.FindObjectsOfType<Enemy>().FirstOrDefault(x => x != null && x.enemyData != null);
            if (any != null)
            {
                var f = typeof(Enemy).GetField("enemyData", BindingFlags.Public | BindingFlags.Instance);
                try { f?.SetValue(e, any.enemyData); } catch { }
            }
            try
            {
                var hp = typeof(Enemy).GetField("health", BindingFlags.NonPublic | BindingFlags.Instance)
                         ?? typeof(Enemy).GetField("Health", BindingFlags.Public | BindingFlags.Instance);
                if (hp != null) hp.SetValue(e, 777);
            }
            catch { }
            记("  → 已造 " + e.GetType().Name + " 名=" + go.name + " 位=(" + pos.x.ToString("0.00") + "," + pos.y.ToString("0.00") + ")"
                + " 血=" + e.Health + " 数据=" + DescribeEnemyData(e));
            return true;
        }

        // 列出内存里所有敌人数值资产（enemyData）的名字 —— mod 注册自己的敌人时要按名字找
        // 原版数值资产当模板（日志：找不到 NormalSquare 的数值资产，芒果形 Normal 无法注册）。
        static bool DumpEnemyDataAssets(JObject st)
        {
            string kw = S(st, "关键词");
            var f = typeof(Enemy).GetField("enemyData", BindingFlags.Public | BindingFlags.Instance);
            var dt = f != null ? f.FieldType : null;
            if (dt == null) { 记("  [敌数据表] 取不到 enemyData 字段类型"); return false; }
            var arr = Resources.FindObjectsOfTypeAll(dt);
            var names = new List<string>();
            foreach (var o in arr)
            {
                if (o == null) continue;
                var uo = o as UnityEngine.Object;
                var n = uo != null ? uo.name : "?";
                if (!names.Contains(n)) names.Add(n);
            }
            var show = new List<string>();
            foreach (var n in names)
            {
                if (string.IsNullOrEmpty(kw) || n.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) show.Add(n);
            }
            记("  [敌数据表 " + (string.IsNullOrEmpty(kw) ? "全部" : kw) + "] 资产=" + names.Count + " 命中=" + show.Count);
            int i = 0;
            foreach (var n in show) { if (i++ >= 24) break; 记("    · " + n); }
            return true;
        }

        // 扫内存里所有关卡数据的敌人表：mod 的特殊敌人（芒果形）到底挂在哪些关、叫什么名字。
        // 靠它决定"该进哪一关去验证"，而不是瞎试。
        static bool DumpLevelEnemyTables(JObject st)
        {
            string kw = S(st, "关键词");
            var all = Resources.FindObjectsOfTypeAll<LevelData_SO>();
            int lv = 0;
            var hitNames = new List<string>();
            var allNames = new List<string>();
            foreach (var ld in all)
            {
                if (ld == null) continue;
                lv++;
                var list = ld.enemySpawnDataList;
                if (list == null) continue;
                var names = new List<string>();
                foreach (var d in list)
                {
                    if (d == null || d.enemyPrefab == null) continue;
                    var n = d.enemyPrefab.name;
                    names.Add(n);
                    if (!allNames.Contains(n)) allNames.Add(n);
                    if (!string.IsNullOrEmpty(kw) && n.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                        && !hitNames.Contains(n)) hitNames.Add(n);
                }
            }
            var show = string.IsNullOrEmpty(kw) ? allNames : hitNames;
            记("  [关卡怪表 " + (string.IsNullOrEmpty(kw) ? "全部" : kw) + "] 关卡=" + lv
                + " 不同敌人预制体=" + allNames.Count + " 命中=" + show.Count);
            int i = 0;
            foreach (var n in show)
            {
                if (i++ >= 20) break;
                记("    · " + n);
            }
            return true;
        }

        // 按关键字找敌人预制体（"芒果"/"Mango"），需要时立刻生成一只。
        // mod 的自定义敌人不在关卡表里时，这是唯一能在场上造出来验证存读档的路子。
        static bool FindEnemyAssets(JObject st, bool spawn)
        {
            string kw = S(st, "关键词");
            if (string.IsNullOrEmpty(kw)) kw = "芒果";
            var hits = new List<GameObject>();
            foreach (var e in Resources.FindObjectsOfTypeAll<Enemy>())
            {
                if (e == null) continue;
                bool ok = e.GetType().Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                          || e.gameObject.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!ok && e.enemyData != null)
                    ok = (e.enemyData.name ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                         || (e.enemyData.enemyType ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!ok) continue;
                var root = e.transform.root.gameObject;
                if (!hits.Contains(root)) hits.Add(root);
            }
            记("  [找怪 " + kw + "] 命中 " + hits.Count + " 个预制体");
            int i = 0;
            foreach (var g in hits)
            {
                if (i++ >= 10) break;
                var e = g.GetComponent<Enemy>() ?? g.GetComponentInChildren<Enemy>(true);
                记("    · " + g.name + " 类型=" + (e != null ? e.GetType().Name : "?") + " 数据=" + (e != null ? DescribeEnemyData(e) : "?"));
            }
            if (!spawn || hits.Count == 0) return hits.Count > 0;

            var sp = UnityEngine.Object.FindObjectsOfType<EnemySpawnpoint>().FirstOrDefault(x => x != null && x.gameObject.activeInHierarchy);
            if (sp == null) { 记("  → 造怪失败：没有活动出生点"); return false; }
            // 优先挑"根物体就是那个敌人"的：名字完全命中的第一，其次名字里含关键词的。
            // ObjectPool 这类容器也会被命中（它的子物体里有同名敌人），拿它去 SpawnEnemy 会 NRE。
            GameObject picked = null;
            foreach (var g in hits)
            {
                if (g != null && g.name == kw) { picked = g; break; }
            }
            if (picked == null)
                foreach (var g in hits)
                {
                    if (g == null || g.name.StartsWith("ObjectPool")) continue;
                    var pe = g.GetComponent<Enemy>();
                    if (pe != null) { picked = g; break; }
                }
            if (picked == null) { 记("  → 造怪失败：命中里没有可直接生成的敌人根物体"); return false; }
            var prefab = picked;
            // 强度必须给正值：SpawnEnemy(prefab, 0f) 出来的怪血量是 0 —— 之前所有"造出来的怪血<=0"
            // 都是这个 0f 造成的，看着像 mod 的敌人有问题，其实是驱动传参传错了。
            float strength = 1f;
            if (st != null && st["强度"] != null) float.TryParse(st["强度"].ToString(), out strength);
            if (strength <= 0f) strength = 1f;
            int want = I(st, "数", 1);
            if (want < 1) want = 1;
            if (want > 200) want = 200;               // 只是别让手滑写成 9999；失败即停，不会再滚雪球
            int done = 0;
            for (int k = 0; k < want; k++)
            {
                try { sp.SpawnEnemy(prefab, strength); done++; }
                catch (System.Exception ex)
                {
                    记("  → 造怪第 " + (k + 1) + " 只异常 " + ex.GetType().Name + ": " + ex.Message);
                    break;                            // 失败就停，不再重试刷屏
                }
            }
            记("  → 造怪 " + prefab.name + " ×" + done + "/" + want + "（出生点 " + sp.name + " 强度 " + strength.ToString("0.##") + "）");
            return true;
        }

        // 敌人"体质检查"：读档后有没有凭空多出来的死怪/跑到天边的怪。
        // 只有"hp<=0 或 |坐标|>200"的才会被列出来，正常对局一眼就能看出干净不干净。
        static bool CheckEnemiesNow(JObject st)
        {
            string tag = S(st, "名");
            var all = UnityEngine.Object.FindObjectsOfType<Enemy>();
            int dead = 0, far = 0;
            var sb = new StringBuilder();
            foreach (var e in all)
            {
                if (e == null) continue;
                var p = e.transform.position;
                bool isDead = e.Health <= 0;
                bool isFar = Mathf.Abs(p.x) > 200f || Mathf.Abs(p.y) > 200f;
                if (isDead) dead++;
                if (isFar) far++;
                if ((isDead || isFar) && sb.Length < 900)
                    sb.Append(Environment.NewLine).Append("    ! ").Append(e.GetType().Name).Append(" hp=").Append(e.Health)
                      .Append(" 位=(").Append(p.x.ToString("0")).Append(',').Append(p.y.ToString("0")).Append(")")
                      .Append(" 父=").Append(ParentChain(e.transform)).Append(" 活=").Append(e.gameObject.activeSelf)
                      .Append(" 回池=").Append(ReturnedFlag(e));
            }
            记("  [敌体检 " + tag + "] 总=" + all.Length + " 血<=0 的 " + dead + " 只，跑到 200 外的 " + far + " 只" + sb.ToString());
            return true;
        }

        static string ParentChain(Transform t)
        {
            var sb = new StringBuilder();
            for (var p = t.parent; p != null && sb.Length < 60; p = p.parent) sb.Append(p.name).Append('<');
            return sb.Length == 0 ? "(根)" : sb.ToString();
        }

        static string ReturnedFlag(Enemy e)
        {
            var f = typeof(Enemy).GetField("isReturnedToPool", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
            object v = null;
            try { v = f?.GetValue(e); } catch { }
            return v == null ? "?" : v.ToString();
        }

        // 敌人当前的运动状态：刚体真实速度 + 速度倍率（游戏里速度 = enemyData.maxSpeed × speedMulRate）。
        static string SpeedOf(Enemy e)
        {
            var rb = e.GetComponent<Rigidbody2D>();
            var v = rb != null ? rb.velocity.magnitude : -1f;
            float top;
            try { top = e.MaxSpeed; } catch { top = -1f; }     // 没有数值资产时 MaxSpeed 会空引用
            float mul;
            try { mul = e.SpeedMulRate; } catch { mul = -1f; }
            return (rb == null ? "无刚体" : "v=" + v.ToString("0.000") + " w=" + rb.angularVelocity.ToString("0.000"))
                   + " 倍率=" + mul.ToString("0.00") + " 上限=" + top.ToString("0.00");
        }

        // 敌人带着哪个数据资源（名字/类型/血上限/说明）—— mod 特殊敌人（"芒果形"这类）
        // 的真身全在这里，类型名对了数据错了同样不算还原。
        static string SpriteOf(Enemy e)
        {
            try
            {
                var sr = e.GetComponentInChildren<SpriteRenderer>(true);
                if (sr == null) return "无渲染";
                if (sr.sprite == null) return "空精灵";
                return sr.sprite.name + "(" + sr.color.a.ToString("0.00") + (sr.enabled ? "" : ",关") + ")";
            }
            catch { return "?"; }
        }

        static string DescribeEnemyData(Enemy e)
        {
            var d = e.enemyData;
            if (d == null) return "无数据";
            var sb = new StringBuilder();
            sb.Append(d.name).Append(" type=").Append(d.enemyType);
            foreach (var f in d.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                var n = f.Name;
                if (!(n.Contains("ame") || n.Contains("Health") || n.Contains("Describe") || n.Contains("hp"))) continue;
                object v;
                try { v = f.GetValue(d); } catch { continue; }
                if (v == null) continue;
                var sv = v.ToString();
                if (sv.Length > 40) sv = sv.Substring(0, 40);
                sb.Append(' ').Append(n).Append('=').Append(sv);
                if (sb.Length > 200) break;
            }
            return sb.ToString();
        }

        // 逐座列塔：哪一座没进快照、哪一座状态变了，只能靠这个对齐（诊断只给分布，看不出个体）。
        static bool ListTowersNow(JObject st)
        {
            string tag = S(st, "名");
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            all = System.Array.FindAll(all, x => x != null && !HierarchyBuilder.IsTemplate(x));
            Array.Sort(all, (a, b) =>
            {
                int c = a.transform.position.y.CompareTo(b.transform.position.y);
                return c != 0 ? c : a.transform.position.x.CompareTo(b.transform.position.x);
            });
            记("  [塔清单 " + tag + "] 共 " + all.Length + " 座");
            int limit = I(st, "数", 20);
            int i = 0;
            foreach (var t in all)
            {
                if (i++ >= limit) break;
                string tn = t.TowerData == null ? "?" : t.TowerData.towerName;
                记("    #" + i + " " + t.GetType().Name + "/" + tn + " 级=" + t.Level + " hp=" + t.Health
                    + " 状态=" + t.TowerActiveState + " 态时=" + ReflectionCache.Tower_StateTime(t).ToString("0.000")
                    + " 冷却=" + ReflectionCache.Tower_AtkCd(t).ToString("0.000")
                    + " 位=(" + t.transform.position.x.ToString("0.00")
                    + "," + t.transform.position.y.ToString("0.00") + ") 子=" + t.transform.childCount);
            }
            return true;
        }

        // 卡槽 = 预部署面板底部那排防御塔卡（Items.CardSlot_7..12 买来的位置）。
        // 存档里到底有没有它，只能把运行期几个容器全列出来对一遍。
        static bool DumpCardSlots(JObject st)
        {
            string tag = S(st, "名");
            var gd = Singleton<GameDataManager>.Instance;
            记("  [卡槽" + tag + "] GameDataManager=" + (gd == null ? "null" : "有"));
            DumpObjFields(gd, "GD", 40);

            var pp = FindCompByName("PreparePanelController");
            记("  [卡槽" + tag + "] PreparePanel=" + (pp == null ? "没找到" : pp.name));
            DumpObjFields(pp, "PP", 60);

            var gm = Singleton<GameManager>.Instance;
            if (gm != null && gm.currentLevelDataGroup != null)
            {
                var grp = gm.currentLevelDataGroup;
                var ld = (grp.levelDatas != null && gm.currentLevelData != null) ? gm.currentLevelData : null;
                记("  [卡槽" + tag + "] 组=" + grp.name + " 关卡=" + (ld == null ? "?" : ld.name));
                if (ld != null)
                {
                    try
                    {
                        var lk = ld.lockModeTowers;
                        记("  [卡槽" + tag + "] lockModeTowers=" + (lk == null ? "null" : lk.Count.ToString()) + DescribeList(lk));
                    }
                    catch (Exception e) { 记("  !! lockModeTowers 读不出来: " + e.Message); }
                }
            }
            return true;
        }

        // 二档验证用：一个"外层等内层、内层等计时、外层再等计时"的三段协程。
        // 读档后应该只看到后半段（内层结束 → 外层恢复 → 外层结束），不该重新打印外层开始。
        static System.Collections.IEnumerator NestedInner(float sec)
        {
            ModLog.I("[Cor] 嵌套内层开始 秒=" + sec.ToString("0.00") + " t=" + Time.realtimeSinceStartup.ToString("0.00"));
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 嵌套内层结束 t=" + Time.realtimeSinceStartup.ToString("0.00"));
        }

        static System.Collections.IEnumerator NestedOuter(float sec)
        {
            ModLog.I("[Cor] 嵌套外层开始 t=" + Time.realtimeSinceStartup.ToString("0.00"));
            yield return NestedInner(sec);
            ModLog.I("[Cor] 嵌套外层恢复 t=" + Time.realtimeSinceStartup.ToString("0.00"));
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 嵌套外层结束 t=" + Time.realtimeSinceStartup.ToString("0.00"));
        }

        // 局部变量能不能活：C# 迭代器会把"跨 yield 还活着"的局部量提升成状态机字段，
        // 所以能不能还原，取决于这些提升出来的字段的类型能不能被复制。
        static System.Collections.IEnumerator LocalProbeBasic(float sec, Tower gadget)
        {
            int k = 7;
            float f = 1.25f;
            string s = "本地串";
            Vector2 v = new Vector2(3.5f, -2.25f);
            TowerActiveState state = TowerActiveState.Cooldown;
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 局部复活(基本) k=" + k + " f=" + f.ToString("0.00") + " s=" + s
                + " v=" + v.ToString("0.0") + " 枚举=" + state
                + " 塔=" + (gadget == null ? "null" : gadget.gameObject.name));
        }

        static System.Collections.IEnumerator LocalProbeWithList(float sec)
        {
            int k = 9;
            var list = new List<int> { 1, 2, 3 };
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 局部复活(含集合) k=" + k + " 集合=" + (list == null ? "null" : list.Count.ToString()));
        }

        // 字段树靶子：集合、字典、自定义 struct、自定义 class、以及套在集合里的 class。
        public struct ProbePack { public int a; public float b; public string tag; }
        public class ProbeBox { public int V; public string N; public List<int> Items; public ProbeBox Self; }

        static readonly string[] 资源词 = { "money", "rock", "tech", "kill", "sun", "gold", "crystal", "energy", "resource", "value", "count", "amount", "score", "point", "currency", "income", "buff", "stock", "mine", "ore", "azure", "资源", "晶", "光", "石" };

        static bool Is资源名(string n)
        {
            var low = n.ToLowerInvariant();
            foreach (var w in 资源词) if (low.Contains(w)) return true;
            return false;
        }

        // 盘点「钱/资源」到底散落在哪：GameManager、GameDataManager、以及 Managers 下各组件的标量字段。
        // 用来回答「mod 新加的资源值会不会被还原」——先知道它在哪，再比它有没有进快照。
        static bool DumpResources(JObject st)
        {
            var gm = Singleton<GameManager>.Instance;
            var sb = new StringBuilder();
            sb.AppendLine("  [资源清单]");
            if (gm != null)
            {
                foreach (var f in gm.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!Is资源名(f.Name)) continue;
                    if (f.FieldType != typeof(int) && f.FieldType != typeof(float) && f.FieldType != typeof(long) && f.FieldType != typeof(double)) continue;
                    sb.Append("    GM.").Append(f.Name).Append('=').Append(f.GetValue(gm)).AppendLine();
                }
            }
            var gd = Singleton<GameDataManager>.Instance;
            if (gd != null)
            {
                foreach (var f in gd.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!Is资源名(f.Name)) continue;
                    if (f.FieldType != typeof(int) && f.FieldType != typeof(float)) continue;
                    sb.Append("    GDM.").Append(f.Name).Append('=').Append(f.GetValue(gd)).AppendLine();
                }
            }
            var mgrs = LevelSaveMod.Core.ManagerStateIO.Capture();
            foreach (var ms in mgrs)
            {
                sb.Append("    [Mgr] ").Append(ms.Path).AppendLine();
                foreach (var c in ms.Components)
                {
                    sb.Append("      ").Append(c.TypeName).Append(" → ");
                    if (c.Fields != null && c.Fields.Names != null)
                    {
                        int n = 0;
                        for (int i = 0; i < c.Fields.Names.Count && i < c.Fields.Items.Count; i++)
                        {
                            var name = c.Fields.Names[i];
                            if (!Is资源名(name)) continue;
                            var fv = c.Fields.Items[i];
                            sb.Append(name).Append('=').Append(fv.Prim ?? (fv.Items != null ? fv.Items.Count + "项" : "?")).Append("; ");
                            n++;
                        }
                        if (n == 0) sb.Append("(无资源字样字段)");
                    }
                    sb.AppendLine();
                }
            }
            // 场景里所有"像资源/矿"的组件：mod 的新资源值往往挂在这些东西身上（天蓝矿 _amount、橙矿存量…）
            var seen = new HashSet<int>();
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null) continue;
                var tn = mb.GetType().Name;
                if (!Is资源名(tn) && !(mb.GetType().Namespace != null && mb.GetType().Namespace.Contains("SilverWhite"))) continue;
                if (!seen.Add(mb.GetInstanceID())) continue;
                var line = new StringBuilder();
                line.Append("    [场景] ").Append(tn).Append(" @").Append(DescribePath(mb.transform)).Append(" : ");
                foreach (var f in mb.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (f.FieldType != typeof(int) && f.FieldType != typeof(float) && f.FieldType != typeof(long)) continue;
                    line.Append(f.Name).Append('=').Append(f.GetValue(mb)).Append("; ");
                }
                sb.AppendLine(line.ToString());
            }
            记(sb.ToString());
            return true;
        }

        // 自检用的静态状态：用来证明"mod 静态标量 + 静态集合/字典"这条通道本身是通的，
        // 而不是靠天蓝矿一个具体字段碰巧对上。
        static class ProbeStaticState
        {
            public static int Counter = 1;
            public static float Rate = 1.5f;
            public static bool Flag = false;
            public static Dictionary<int, string> Map = new Dictionary<int, string> { { 1, "甲" } };
            public static HashSet<int> Set = new HashSet<int> { 5 };
            public static List<int> List = new List<int> { 7 };
            public static Dictionary<Vector2Int, float> Cells = new Dictionary<Vector2Int, float> { { new Vector2Int(3, 4), 0.5f } };
        }

        static bool StaticSelfCheck(JObject st)
        {
            var phase = S(st, "阶段");
            if (phase == "置")
            {
                ProbeStaticState.Counter = 4321;
                ProbeStaticState.Rate = 9.75f;
                ProbeStaticState.Flag = true;
                ProbeStaticState.Map[777] = "改过";
                ProbeStaticState.Set.Add(999);
                ProbeStaticState.List.Clear();
                ProbeStaticState.List.Add(42);
                ProbeStaticState.Cells[new Vector2Int(9, 9)] = 0.75f;
                记("  [静态自检] 已置：Counter=4321 Rate=9.75 Flag=True Map[777]=改过 Set+=999 List=[42] Cells[9,9]=0.75");
                return true;
            }
            var sb = new StringBuilder();
            sb.Append("  [静态自检] 现值：Counter=").Append(ProbeStaticState.Counter)
              .Append(" Rate=").Append(ProbeStaticState.Rate)
              .Append(" Flag=").Append(ProbeStaticState.Flag)
              .Append(" Map=").Append(ProbeStaticState.Map.Count).Append("项");
            foreach (var kv in ProbeStaticState.Map) sb.Append('[').Append(kv.Key).Append('=').Append(kv.Value).Append(']');
            sb.Append(" Set=").Append(ProbeStaticState.Set.Count).Append("项{").Append(string.Join(",", new List<int>(ProbeStaticState.Set).ConvertAll(x => x.ToString()).ToArray())).Append('}');
            sb.Append(" List=").Append(ProbeStaticState.List.Count).Append("项{").Append(string.Join(",", ProbeStaticState.List.ConvertAll(x => x.ToString()).ToArray())).Append('}');
            sb.Append(" Cells=").Append(ProbeStaticState.Cells.Count).Append("项{");
            foreach (var kv in ProbeStaticState.Cells) sb.Append('(').Append(kv.Key.x).Append(',').Append(kv.Key.y).Append(")=").Append(kv.Value).Append(' ');
            sb.Append('}');
            记(sb.ToString());
            return true;
        }

        // 点名打印某个类型的全部静态字段：标量给值，集合给条数与前几项。
        // 用途：确认 mod 的静态资源/集合在存读档前后是不是一致。
        static bool DumpStaticFields(JObject st)
        {
            var want = S(st, "类型");
            if (string.IsNullOrEmpty(want)) { 记("  !! 静态清单：要给 类型="); return true; }
            int hit = 0;
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")) continue;
                Type[] ts;
                try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types; } catch { continue; }
                foreach (var t in ts)
                {
                    if (t == null || t.Name != want) continue;
                    hit++;
                    记("  [静态清单] " + t.FullName + "（" + an + "）");
                    foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        object v;
                        try { v = f.GetValue(null); } catch { continue; }
                        var ft = f.FieldType;
                        if (ft == typeof(int) || ft == typeof(float) || ft == typeof(bool) || ft.IsEnum)
                        {
                            记("      " + f.Name + " = " + v);
                        }
                        else if (LevelSaveMod.Core.StaticModStateIO.IsPlainCollection(ft))
                        {
                            int cnt = LevelSaveMod.Core.StaticModStateIO.CountOf(v);
                            var head = new StringBuilder();
                            if (v is System.Collections.IEnumerable en && !(v is string))
                            {
                                int k = 0;
                                foreach (var item in en) { if (k >= 3) break; head.Append(item).Append(" ; "); k++; }
                            }
                            记("      " + f.Name + " (" + ft.Name + ") 条数=" + cnt + " 前几项=" + head);
                        }
                    }
                }
            }
            if (hit == 0) 记("  !! 静态清单：没找到类型 " + want);
            return true;
        }

        // 把某个 mod 资源组件的标量字段改成指定值，用来验证"改过之后存读档能不能原样回来"。
        static bool SetResourceField(JObject st)
        {
            var type = S(st, "类型");
            var field = S(st, "字段");
            var val = S(st, "值");
            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(field)) { 记("  !! 资源设：要给 类型= 和 字段="); return true; }
            int done = 0;
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null || mb.GetType().Name != type) continue;
                var f = mb.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) continue;
                object nv;
                if (f.FieldType == typeof(int)) nv = int.Parse(val);
                else if (f.FieldType == typeof(float)) nv = float.Parse(val, System.Globalization.CultureInfo.InvariantCulture);
                else if (f.FieldType == typeof(long)) nv = long.Parse(val);
                else continue;
                记("    [资源设] " + type + "." + field + " " + f.GetValue(mb) + " → " + val + " @" + DescribePath(mb.transform));
                f.SetValue(mb, nv);
                done++;
            }
            if (done == 0)
            {
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    var an = asm.GetName().Name ?? "";
                    if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")) continue;
                    Type[] ts;
                    try { ts = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types; } catch { continue; }
                    foreach (var t in ts)
                    {
                        if (t == null || t.Name != type) continue;
                        var f = t.GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (f == null) continue;
                        object nv;
                        if (f.FieldType == typeof(int)) nv = int.Parse(val);
                        else if (f.FieldType == typeof(float)) nv = float.Parse(val, System.Globalization.CultureInfo.InvariantCulture);
                        else if (f.FieldType == typeof(bool)) nv = bool.Parse(val);
                        else continue;
                        记("    [资源设-静态] " + t.Name + "." + field + " " + f.GetValue(null) + " → " + val);
                        f.SetValue(null, nv);
                        done++;

                        foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            if (m.GetParameters().Length == 0 && (m.Name == "UpdateHud" || m.Name == "RefreshHud" || m.Name == "Refresh"))
                            {
                                try { m.Invoke(null, null); 记("    [资源设-静态] 已调 " + m.Name + "()"); } catch { }
                                var hudField = t.GetField("_hudText", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                                if (hudField != null)
                                {
                                    try
                                    {
                                        var txt = hudField.GetValue(null);
                                        var tp = txt?.GetType().GetProperty("text");
                                        if (tp != null) 记("    [资源设-静态] HUD文字(刷新后)=" + tp.GetValue(txt));
                                    }
                                    catch { }
                                }
                                break;
                            }
                        }
                    }
                }
            }
            记("  [资源设] 改了 " + done + " 处");
            return true;
        }

        static string DescribePath(Transform t)
        {
            var s = t.name;
            int n = 0;
            while (t.parent != null && n++ < 4) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        // 所有可造塔的名字（含 mod 注入的），用来挑 mod 塔做存读档靶子。
        static bool DumpTowerNames(JObject st)
        {
            var cm = Singleton<ConstManager>.Instance;
            if (cm == null || cm.gameConstConfig == null) { 记("  !! 塔名表：拿不到 gameConstConfig"); return true; }
            var all = cm.gameConstConfig.GetAllTowers(true);
            记("  [塔名表] 共 " + all.Count + " 个预制体");
            var sb = new List<string>();
            foreach (var p in all)
            {
                if (p == null) continue;
                var tw = p.GetComponent<Tower>();
                var tn = tw != null && tw.TowerData != null ? tw.TowerData.towerName : null;
                if (string.IsNullOrEmpty(tn)) tn = p.name;
                sb.Add(tn + "/" + p.name);
            }
            记("    " + string.Join(" | ", sb.ToArray()));
            return true;
        }

        // 委托还原为什么绑不上：把描述串拆开逐段验证，不靠猜。
        static bool DelegateSelfCheck(JObject st)
        {
            var m = typeof(DebugDriver).GetMethod("ProbeStaticScale", BindingFlags.Static | BindingFlags.NonPublic);
            if (m == null) { 记("  !! 自检：连方法都取不到"); return true; }
            var ps = m.GetParameters();
            var sb = new StringBuilder();
            sb.Append(m.DeclaringType.AssemblyQualifiedName).Append('|').Append(m.Name).Append('|').Append(ps.Length);
            foreach (var p in ps) sb.Append('|').Append(p.ParameterType.AssemblyQualifiedName);
            string desc = sb.ToString();
            记("  [自检] 描述串=" + desc);
            var parts = desc.Split('|');
            for (int i = 0; i < parts.Length; i++) 记("    parts[" + i + "]=" + parts[i]);
            记("  [自检] Type.GetType(AQN) 结果=" + (Type.GetType(parts[0], false) != null));
            记("  [自检] Type.GetType(AQN, true)? ");
            try { Type.GetType(parts[0], true); 记("    → 没抛异常"); } catch (Exception e) { 记("    → 抛了 " + e.GetType().Name + ": " + e.Message); }
            记("  [自检] 参数类型=" + (Type.GetType(parts[3], false) != null) + " (" + parts[3] + ")");
            var resolved = LevelSaveMod.Core.CoroutineTimers.ResolveMethodDebug(desc);
            记("  [自检] ResolveMethod=" + (resolved == null ? "失败: " + LevelSaveMod.Core.CoroutineTimers.ResolveWhy : "成功 " + resolved.Name));
            return true;
        }

        // 委托与闭包：lambda 编译出来就是 DisplayClass 实例 + 指向它某个方法的指针。
        static float ProbeStaticScale(float x) { return x * 10f; }

        static System.Collections.IEnumerator LocalProbeDelegate(float sec)
        {
            int k = 6;
            int hits = 0;
            Func<int, int> f = x => x * 3 + k;
            Action a = () => hits++;
            Predicate<int> even = x => x % 2 == 0;
            Func<float, float> st = ProbeStaticScale;
            Action multi = null;
            multi += () => hits += 10;
            multi += () => hits += 100;
            yield return new WaitForSeconds(sec);

            int fv = f != null ? f(2) : -999;
            if (a != null) a();
            if (multi != null) multi();
            ModLog.I("[Cor] 局部复活(委托) f(2)=" + fv + "（应为 12）"
                + " 8是偶数=" + (even != null && even(8))
                + " 静态=" + (st != null ? st(2f).ToString("0.0") : "null")
                + " 闭包命中=" + hits + "（应为 111）");
        }

        // 共享引用 + 自引用环 + 数组：这三样以前会被放弃或者被复制成两份。
        static System.Collections.IEnumerator LocalProbeShare(float sec)
        {
            var arr = new int[] { 4, 5, 6 };
            var shared = new ProbeBox { V = 77, N = "共享" };
            var twice = new List<ProbeBox> { shared, shared };
            var cyc = new ProbeBox { V = 88, N = "环" };
            cyc.Self = cyc;
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 局部复活(共享/环) arr=[" + string.Join(",", Array.ConvertAll(arr, x => x.ToString())) + "]"
                + " 两处同一对象=" + ReferenceEquals(twice[0], twice[1])
                + " 引用名=" + (twice[1] == null ? "null" : twice[1].N) + " V=" + (twice[1] == null ? "?" : twice[1].V.ToString())
                + " 自引用成环=" + (cyc != null && ReferenceEquals(cyc.Self, cyc)));
        }

        static System.Collections.IEnumerator LocalProbeDeep(float sec)
        {
            var nums = new List<int> { 11, 22, 33 };
            var names = new List<string> { "甲", "乙" };
            var map = new Dictionary<string, int> { { "one", 1 }, { "two", 2 } };
            ProbePack pack = new ProbePack { a = 5, b = 2.5f, tag = "结构体" };
            var box = new ProbeBox { V = 42, N = "盒子", Items = new List<int> { 7, 8 } };
            var boxList = new List<ProbeBox> { new ProbeBox { V = 1, N = "一" }, new ProbeBox { V = 2, N = "二" } };
            yield return new WaitForSeconds(sec);
            ModLog.I("[Cor] 局部复活(字段树) nums=[" + string.Join(",", nums.ConvertAll(x => x.ToString()).ToArray()) + "]"
                + " names=[" + string.Join(",", names.ToArray()) + "]"
                + " map=" + map.Count + "(two=" + (map.ContainsKey("two") ? map["two"].ToString() : "缺") + ")"
                + " pack=" + pack.a + "/" + pack.b.ToString("0.0") + "/" + pack.tag
                + " box=" + (box == null ? "null" : box.V + "/" + box.N + "/" + (box.Items == null ? "null" : box.Items.Count.ToString()))
                + " boxList=" + (boxList == null ? "null" : boxList.Count + ":" + (boxList.Count > 1 ? boxList[1].N : "?")));
        }

        static bool StartLocalProbe(JObject st)
        {
            var all = LiveTowers();
            if (all.Length == 0) { 记("  !! 协程局部：场上没有塔"); return true; }
            float sec = F(st, "秒", 2f);
            var host = all[0];
            LevelSaveMod.Core.CoroutineTimers.AllowOwn = true;
            host.StartCoroutine(LocalProbeBasic(sec, host));
            host.StartCoroutine(LocalProbeWithList(sec));
            host.StartCoroutine(LocalProbeDeep(sec));
            host.StartCoroutine(LocalProbeShare(sec));
            host.StartCoroutine(LocalProbeDelegate(sec));
            记("  → 协程局部 已起五条：基本类型 / 含集合 / 字段树 / 共享与环 / 委托闭包（都等 " + sec.ToString("0.00") + " 秒）");
            return true;
        }

        static bool StartNestedRoutine(JObject st)
        {
            var all = LiveTowers();
            if (all.Length == 0) { 记("  !! 协程嵌套：场上没有塔"); return true; }
            float sec = F(st, "秒", 2f);
            var host = all[Mathf.Clamp(I(st, "塔", 0), 0, all.Length - 1)];
            LevelSaveMod.Core.CoroutineTimers.AllowOwn = true;   // 测试协程在本插件里，默认是"不包自己"
            host.StartCoroutine(NestedOuter(sec));
            记("  → 协程嵌套 在 " + host.gameObject.name + " 上启动（内层 " + sec.ToString("0.00") + " 秒 + 外层 " + sec.ToString("0.00") + " 秒）");
            return true;
        }

        static bool ListCoroutines(JObject st)
        {
            var live = LevelSaveMod.Core.CoroutineTimers.Live;
            记("  [协程清单] 跟踪中=" + live.Count);
            int i = 0;
            foreach (var e in live)
            {
                if (i++ >= 10) break;
                var deepest = e.Stack.Count > 0 ? e.Stack[e.Stack.Count - 1] : e.Inner;
                记("    #" + i + " 宿主=" + (e.Host == null ? "null" : e.Host.GetType().Name)
                    + " 深=" + Mathf.Max(1, e.Stack.Count)
                    + " 内层=" + (deepest == null ? "?" : deepest.GetType().Name)
                    + " 等待=" + e.WaitSeconds.ToString("0.00"));
            }
            return true;
        }

        // 逐发看子弹的"年龄"：bulletExsitTime 是总寿命、exsitTime 是剩余寿命，
        // 两者相减才是它已经飞了多久 —— 拖尾长度就该按这个铺。
        static readonly HarmonyLib.AccessTools.FieldRef<Bullet, float> _bLife =
            HarmonyLib.AccessTools.FieldRefAccess<Bullet, float>("bulletExsitTime");
        static readonly HarmonyLib.AccessTools.FieldRef<Bullet, float> _bRemain =
            HarmonyLib.AccessTools.FieldRefAccess<Bullet, float>("exsitTime");

        static bool DumpBulletAge(JObject st)
        {
            string tag = S(st, "名");
            var all = UnityEngine.Object.FindObjectsOfType<Bullet>();
            记("  [弹龄" + tag + "] 场上=" + all.Length);
            int i = 0;
            foreach (var b in all)
            {
                if (b == null) continue;
                if (i++ >= 8) break;
                var rb = b.GetComponent<Rigidbody2D>();
                var tr = b.trailRenderer;
                float life = _bLife(b), remain = _bRemain(b);
                记("    #" + i + " " + b.gameObject.name + " 总寿命=" + life.ToString("0.000")
                    + " 剩余=" + remain.ToString("0.000") + " 年龄=" + Mathf.Max(0f, life - remain).ToString("0.000")
                    + " 速=" + (rb != null ? rb.velocity.magnitude.ToString("0.0") : "?")
                    + " 拖尾点=" + (tr != null ? tr.positionCount.ToString() : "无")
                    + " 状态=" + b.BulletState);
            }
            return true;
        }

        // 验"拖尾按年龄铺"：不靠真子弹，直接给 TrailRenderer 喂几个年龄，看点数是不是跟着变。
        static bool TrailProbe(JObject st)
        {
            var go = new GameObject("LevelSaveTrailProbe");
            var tr = go.AddComponent<TrailRenderer>();
            tr.time = 0.2f;
            float[] ages = { 0f, 0.02f, 0.09f, 0.5f };
            foreach (var age in ages)
            {
                tr.Clear();
                LevelSaveMod.Core.SnapshotRestore.SeedTrailAt(tr, Vector3.zero, new Vector2(10f, 0f), age);
                记("  [拖尾试] 年龄=" + age.ToString("0.00") + "s → 点数=" + tr.positionCount);
            }
            UnityEngine.Object.Destroy(go);
            return true;
        }

        static Tower[] LiveTowers()
        {
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            return Array.FindAll(all, x => x != null && !HierarchyBuilder.IsTemplate(x));
        }

        static bool SelectTower(JObject st)
        {
            var all = LiveTowers();
            if (all.Length == 0) { 记("  !! 选中塔：场上没有塔"); return true; }
            int idx = Mathf.Clamp(I(st, "塔", 0), 0, all.Length - 1);
            // 按名字选（塔名包含即命中）：地图自带几十座塔时，按下标选根本选不到刚造的那座。
            string wantName = S(st, "名");
            if (!string.IsNullOrEmpty(wantName))
            {
                int hit = -1;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null || all[i].TowerData == null) continue;
                    if (all[i].TowerData.towerName != null && all[i].TowerData.towerName.Contains(wantName)) { hit = i; break; }
                }
                if (hit < 0) { 记("  !! 选中塔：场上没有名字含「" + wantName + "」的塔"); return true; }
                idx = hit;
            }
            var t = all[idx];
            CursorEventHander.CallClickTowerEvent(t);
            记("  [选中塔] 点了 #" + (idx + 1) + " " + (t.TowerData != null ? t.TowerData.towerName : t.name)
                + " @(" + t.transform.position.x.ToString("0.0") + "," + t.transform.position.y.ToString("0.0") + ")");
            return true;
        }

        static bool ClearSelection()
        {
            CursorEventHander.CallClickEmptyEvent();
            记("  [选中塔] 已清空（等同点空白）");
            return true;
        }

        static bool DumpSelection(JObject st)
        {
            var ip = UnityEngine.Object.FindObjectOfType<TowerInfoPanelController>();
            string name = "无（没找到详情页控制器）", pos = "", exist = "?";
            if (ip != null)
            {
                try
                {
                    var t = HarmonyLib.AccessTools.FieldRefAccess<TowerInfoPanelController, Tower>("currentTower")(ip);
                    if (t != null)
                    {
                        name = t.TowerData != null ? t.TowerData.towerName : t.name;
                        pos = " @(" + t.transform.position.x.ToString("0.0") + "," + t.transform.position.y.ToString("0.0") + ")";
                    }
                    else name = "无";
                }
                catch { }
                try { exist = HarmonyLib.AccessTools.FieldRefAccess<TowerInfoPanelController, bool>("panelExsit")(ip).ToString(); } catch { }
            }
            var up = UnityEngine.Object.FindObjectOfType<UpgradePanelController>();
            string upInfo = "无";
            if (up != null)
            {
                try
                {
                    bool be = HarmonyLib.AccessTools.FieldRefAccess<UpgradePanelController, bool>("buttonIsExsit")(up);
                    var lt = HarmonyLib.AccessTools.FieldRefAccess<UpgradePanelController, Tower>("lastTower")(up);
                    upInfo = "按钮=" + be + " 塔=" + (lt == null ? "null" : lt.name);
                }
                catch { }
            }
            记("  [选中清单" + S(st, "名") + "] 详情页塔=" + name + pos + " 面板在=" + exist + " 升级面板:" + upInfo);
            return true;
        }

        // 测试用：把卡槽直接改成指定塔名（用来说明"存的是当时那几格，不是后来改的"）。
        static bool SetCardSlots(JObject st)
        {
            string raw = S(st, "格");
            var gd = Singleton<GameDataManager>.Instance;
            if (gd == null) { 记("  !! 卡槽设：没有 GameDataManager"); return true; }
            var names = string.IsNullOrEmpty(raw) ? new string[0] : raw.Split(',');
            var list = new List<GameObject>();
            foreach (var n in names)
            {
                var nm = n.Trim();
                if (nm.Length == 0) continue;
                var prefab = LevelSaveMod.Core.SnapshotRestore.FindTowerPrefabPublic(nm);
                if (prefab == null) { 记("  !! 卡槽设：找不到 " + nm); continue; }
                list.Add(prefab);
            }
            gd.CurrentTowerList = list;
            记("  [卡槽设] 现在 " + list.Count + " 格：" + DescribeList(list));
            return true;
        }

        static string DescribeList(System.Collections.IEnumerable en)
        {
            if (en == null) return "";
            int total = 0; var parts = new List<string>();
            foreach (var item in en)
            {
                total++;
                if (parts.Count >= 10) continue;
                var io = item as UnityEngine.Object;
                parts.Add(io != null ? io.name : (item == null ? "null" : item.ToString()));
            }
            return " [" + string.Join(",", parts.ToArray()) + "]";
        }

        static Component FindCompByName(string typeName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = asm.GetTypes().FirstOrDefault(x => x.Name == typeName); } catch { }
                if (t == null) continue;
                try { var c = UnityEngine.Object.FindObjectOfType(t) as Component; if (c != null) return c; } catch { }
            }
            return null;
        }

        static void DumpObjFields(object o, string tag, int limit)
        {
            if (o == null) return;
            var t = o.GetType();
            int n = 0;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (n++ >= limit) { 记("    " + tag + " …字段过多已截断"); break; }
                object v;
                try { v = f.GetValue(o); } catch { continue; }
                string s;
                if (v == null) s = "null";
                else if (v is UnityEngine.Object uo) s = uo == null ? "null(销毁)" : uo.name;
                else if (v is System.Collections.IEnumerable en && !(v is string)) s = DescribeList(en);
                else s = v.ToString();
                记("    " + tag + "." + f.Name + " = " + s);
            }
        }

        // 自测用：在一座塔身上起一个"等 N 秒"的协程，用来验证读档能不能按剩余时间接着等。
        static System.Collections.IEnumerator TestTimerRoutine(float wait)
        {
            yield return new UnityEngine.WaitForSeconds(wait);
            ModLog.I("[Cor] 测试协程到点（本该等 " + wait.ToString("0.00") + " 秒）帧=" + Time.frameCount
                + " 时间=" + Time.realtimeSinceStartup.ToString("0.00"));
        }

        static bool StartTestCoroutine(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            all = System.Array.FindAll(all, x => x != null && !HierarchyBuilder.IsTemplate(x));
            if (all.Length == 0) { 记("  !! 协程测试：场上没有塔"); return true; }
            int idx = Mathf.Clamp(I(st, "塔", 0), 0, all.Length - 1);
            float sec = F(st, "秒", 3f);
            var host = all[idx];
            host.StartCoroutine(TestTimerRoutine(sec));
            记("  → 协程测试 在 " + host.gameObject.name + " 上启动，等 " + sec.ToString("0.00") + " 秒");
            return true;
        }

        // 相机位置漂移排查：还原前后各打一次，差值就是"揭幕时那几像素"的真实来源。
        /// <summary>看循环音乐现在在放什么、播到第几秒（BGM/BGS/ME）。</summary>
        static bool DumpAudio(JObject st)
        {
            string tag = S(st, "名");
            var am = Singleton<AudioManager>.Instance;
            if (am == null) { 记("  !! 音乐状态：没有 AudioManager"); return true; }
            var sb = new StringBuilder();
            var getSrc = am.GetType().GetMethod("GetAudioSource");
            foreach (var type in new[] { AudioType.BGM, AudioType.BGS, AudioType.ME })
            {
                object src = null;
                try { src = getSrc?.Invoke(am, new object[] { type }); } catch { }
                if (!(src is UnityEngine.Object uo) || uo == null) { sb.Append(" ").Append(type).Append("=无源"); continue; }
                object clip = null;
                try { clip = src.GetType().GetProperty("clip")?.GetValue(src); } catch { }
                string name = clip is UnityEngine.Object co && co != null ? co.name : "-";
                float time = 0f, vol = 0f; bool playing = false;
                try { time = Convert.ToSingle(src.GetType().GetProperty("time")?.GetValue(src)); } catch { }
                try { vol = Convert.ToSingle(src.GetType().GetProperty("volume")?.GetValue(src)); } catch { }
                try { playing = src.GetType().GetProperty("isPlaying")?.GetValue(src) is bool b && b; } catch { }
                sb.Append(" ").Append(type).Append("=").Append(name).Append("@").Append(time.ToString("0.00")).Append("s")
                  .Append(" vol=").Append(vol.ToString("0.00")).Append(playing ? " 播" : " 停");
            }
            记("  [音乐状态 " + tag + "]" + sb);
            return true;
        }

        /// <summary>删一个槽位并立刻回报列表有没有跟着更新（验证"删了还在列表里"这个反馈）。</summary>
        static bool DeleteSlotStep(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : -1;
            if (slot < 0) { 记("  !! 删槽：要给 槽位="); return true; }
            string r = "";
            try { r = LevelSaveMod.UI.SlotWindow.DeleteSlotForTest(slot); }
            catch (System.Exception e) { r = "抛异常 " + e.GetType().Name + " " + e.Message; }
            记("  [删槽 " + slot + "] " + r);
            return true;
        }

        /// <summary>看"固定选卡"（GameMode.LockTower）现在处于什么状态：关卡模式、可建塔清单、准备面板里的塔数。</summary>
        /// <summary>读档结束 3 秒后自动跑一次界面核对 + 点击核对（配置 DebugDriver/AutoDiag 关闭）。
        /// 试玩反馈里"UI 在但点不动"这种，光看日志看不出，必须把面板坐标与射线目标打出来。</summary>
        static float _autoDiagAt = -1f;

        /// <summary>读档揭幕后 delay 秒再跑诊断（要等幕布真的撤掉，否则只会看到我们自己的黑幕）。</summary>
        internal static void ArmAutoDiag(float delay) { _autoDiagAt = Time.realtimeSinceStartup + Mathf.Max(0.5f, delay); }

        internal static void PumpAutoDiag()
        {
            if (_autoDiagAt < 0f || Time.realtimeSinceStartup < _autoDiagAt) return;
            _autoDiagAt = -1f;
            AutoDiag();
        }

        internal static void AutoDiag()
        {
            ModLog.I("[自动诊断] 开始（幕布可见=" + LevelSaveMod.Core.CurtainKeeper.Visible + "）");
            try { DumpPanels(null); } catch (System.Exception e) { ModLog.W("[自动诊断] 界面核对失败: " + e.Message); }
            try { DumpClickBlockers(null); } catch (System.Exception e) { ModLog.W("[自动诊断] 点击核对失败: " + e.Message); }
            try { DumpAudioAll(); } catch (System.Exception e) { ModLog.W("[自动诊断] 音频核对失败: " + e.Message); }
        }

        static bool RepairMaster()
        {
            bool ok = CurtainKeeper.RepairMasterVolumeIfSilent();
            记("  [主音量修复] " + (ok ? "已把 AudioListener.volume 从 0 恢复成 1" : "无需修复（当前不是静音或被配置禁止）"));
            return true;
        }

        // 冻结：把倍速钉到 0（走游戏唯一漏斗 LevelStateManager.SetTimeScale），
        // 这样"存档前"和"读档后"两张截图处在同一时刻，子弹/特效的位置才可比。
        static bool Freeze(Newtonsoft.Json.Linq.JObject st)
        {
            float want = st["秒"] != null ? (float)st["秒"] : 0f;
            try
            {
                var lsm = Singleton<LevelStateManager>.Instance;
                if (lsm != null) lsm.SetTimeScale(want); else Time.timeScale = want;
                记("  [冻结] timeScale=" + Time.timeScale.ToString("0.###") + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##"));
            }
            catch (System.Exception e) { 记("  !! 冻结失败: " + e.Message); }
            return true;
        }

        // 敌清单：逐只打 类型/坐标/血量。画面上一模一样的格里换了敌人，字段比对比不出来，靠这个对着看。
        static bool DumpEnemies(Newtonsoft.Json.Linq.JObject st)
        {
            var list = UnityEngine.Object.FindObjectsOfType<Enemy>();
            记("  [敌清单" + (st["名"] != null ? ":" + st["名"].ToString() : "") + "] 共 " + list.Length + " 只");
            var rows = new List<string>();
            foreach (var e in list)
            {
                if (e == null) continue;
                var p = e.transform.position;
                string dataName = "-";
                try
                {
                    var data = e.GetType().GetField("enemyData")?.GetValue(e);
                    if (data != null) dataName = data.GetType().GetProperty("name")?.GetValue(data) as string ?? data.GetType().Name;
                }
                catch { }
                int hp = -1;
                try { hp = e.Health; } catch { }
                rows.Add(e.GetType().Name + "|" + dataName + "|" + p.x.ToString("0.00") + "," + p.y.ToString("0.00") + "|hp=" + hp);
            }
            rows.Sort(System.StringComparer.Ordinal);
            int i = 0;
            foreach (var r in rows) { if (i++ >= 26) { 记("    …（其余略）"); break; } 记("    " + r); }
            return true;
        }

        // 子弹位置：逐颗打 类型/坐标/是否在飞。读档前后各打一次，就能看"子弹位置有没有还原回来"。
        static bool DumpBulletPositions(Newtonsoft.Json.Linq.JObject st)
        {
            var list = UnityEngine.Object.FindObjectsOfType<Bullet>();
            记("  [子弹位置" + (st["名"] != null ? ":" + st["名"].ToString() : "") + "] 共 " + list.Length + " 颗");
            int n = 0;
            foreach (var b in list)
            {
                if (b == null) continue;
                if (n++ >= 14) { 记("    …（其余略）"); break; }
                var p = b.transform.position;
                bool act = b.gameObject.activeInHierarchy;
                记("    " + b.GetType().Name + " (" + p.x.ToString("0.00") + "," + p.y.ToString("0.00") + ")" + (act ? "" : " 停"));
            }
            return true;
        }

        // 视觉对比：同一个相机位置/同一份 UI 下，把"存档那一刻"和"读档之后"各截一张，
        // 逐像素算差异并落一张放大后的 diff 图。字段级比对看不见的东西（自定义类画的特效、
        // 颜色/透明度/缩放、mod 自己贴的图标）只能靠这张对比照。
        static UnityEngine.Color32[] _visPixels;
        static int _visW, _visH;
        static string _visDir;
        static string VisDir()
        {
            if (_visDir != null) return _visDir;
            _visDir = "D:/项目/_测试输出/视觉对比";
            try { System.IO.Directory.CreateDirectory(_visDir); } catch { }
            return _visDir;
        }

        static UnityEngine.Texture2D CaptureScreenTexture()
        {
            try
            {
                var t = System.Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule");
                var m = t?.GetMethod("CaptureScreenshotAsTexture", System.Type.EmptyTypes);
                if (m == null) return null;
                return m.Invoke(null, null) as UnityEngine.Texture2D;
            }
            catch (System.Exception e) { 记("  !! 截屏失败: " + e.Message); return null; }
        }

        static bool VisualBaseline(Newtonsoft.Json.Linq.JObject st)
        {
            var tex = CaptureScreenTexture();
            if (tex == null) { 记("  !! 视觉基线：拿不到屏幕纹理"); return true; }
            _visW = tex.width; _visH = tex.height;
            _visPixels = tex.GetPixels32();
            string p = System.IO.Path.Combine(VisDir(), (st["名"]?.ToString() ?? "before") + ".png");
            try { System.IO.File.WriteAllBytes(p, tex.EncodeToPNG()); } catch { }
            UnityEngine.Object.Destroy(tex);
            var cam = Camera.main;
            记("  [视觉基线] " + _visW + "x" + _visH + " 相机=" + (cam != null ? cam.transform.position.ToString("0.00") : "无")
                + " timeScale=" + Time.timeScale.ToString("0.##") + " 存=" + p);
            return true;
        }

        static bool VisualCompare(Newtonsoft.Json.Linq.JObject st)
        {
            if (_visPixels == null) { 记("  !! 视觉比对：还没记基线（先跑 视觉基线）"); return true; }
            var tex = CaptureScreenTexture();
            if (tex == null) { 记("  !! 视觉比对：拿不到屏幕纹理"); return true; }
            if (tex.width != _visW || tex.height != _visH)
            {
                记("  !! 视觉比对：分辨率变了 " + tex.width + "x" + tex.height + " vs " + _visW + "x" + _visH);
                UnityEngine.Object.Destroy(tex); return true;
            }
            var now = tex.GetPixels32();
            var diff = new UnityEngine.Color32[now.Length];
            long sum = 0; int max = 0, over = 0;
            for (int i = 0; i < now.Length; i++)
            {
                int d = Mathf.Abs(now[i].r - _visPixels[i].r) + Mathf.Abs(now[i].g - _visPixels[i].g) + Mathf.Abs(now[i].b - _visPixels[i].b);
                sum += d;
                if (d > max) max = d;
                if (d > 24) over++;
                byte v = (byte)Mathf.Min(255, d * 3);
                diff[i] = new UnityEngine.Color32(v, v, v, 255);
            }
            float avg = (float)sum / now.Length / 3f;
            float ratio = (float)over * 100f / now.Length;
            string p2 = System.IO.Path.Combine(VisDir(), (st["名"]?.ToString() ?? "after") + ".png");
            string p3 = System.IO.Path.Combine(VisDir(), (st["名"]?.ToString() ?? "after") + "_diff.png");
            try { System.IO.File.WriteAllBytes(p2, tex.EncodeToPNG()); } catch { }
            var dt = new UnityEngine.Texture2D(_visW, _visH, UnityEngine.TextureFormat.RGB24, false);
            try { dt.SetPixels32(diff); dt.Apply(); System.IO.File.WriteAllBytes(p3, dt.EncodeToPNG()); } catch { }
            UnityEngine.Object.Destroy(dt); UnityEngine.Object.Destroy(tex);
            var cam = Camera.main;
            记("  [视觉比对] 平均差=" + avg.ToString("0.000") + "/255 最大差=" + max + " 明显差异像素=" + over + "（" + ratio.ToString("0.00") + "%）"
                + " 相机=" + (cam != null ? cam.transform.position.ToString("0.00") : "无")
                + " 图=" + p2 + " 差异图=" + p3);
            return true;
        }

        // DLC 旗子：游戏自己的「测试DLC / 支持者DLC」开关（GameManager.ceShiDLC / supporterDLC）。
        // 它们决定 DLC 关卡按钮与 GameConstConfig 里的 DLC 塔表；玩家装的 Re: End of Hakuran 拨的就是这两面旗。
        static bool SetDlcFlags(Newtonsoft.Json.Linq.JObject st)
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null) { 记("  !! DLC旗子：没有 GameManager"); return true; }
            try
            {
                bool wantCe = st["测试"] != null ? (bool)st["测试"] : true;
                bool wantSp = st["支持者"] != null ? (bool)st["支持者"] : wantCe;
                gm.CeShiDLC = wantCe;
                gm.SupporterDLC = wantSp;
                记("  [DLC旗子] 测试DLC=" + gm.CeShiDLC + " 支持者DLC=" + gm.SupporterDLC);
            }
            catch (System.Exception e) { 记("  !! DLC旗子失败: " + e.Message); }
            return true;
        }

        // 悬停提示：把 DescribePanel 弄成 cris 遇到的那种"僵着的悬停提示"（面板开着、文字有内容、useDescribePanel=false），
        // 用来验证「存档里带着它 → 读档后必须被收起」。
        static bool FakeHoverTip(Newtonsoft.Json.Linq.JObject st)
        {
            var ui = Singleton<UIManager>.Instance;
            var dpc = ui != null ? ui.describePanelController : null;
            if (dpc == null) { 记("  !! 悬停提示：没有 describePanelController"); return true; }
            string title = st["标题"]?.ToString() ?? "水晶矿";
            string desc = st["描述"]?.ToString() ?? "以一倍速进行游戏";
            try
            {
                if (dpc.titleText != null) dpc.titleText.text = title;
                if (dpc.describeText != null) dpc.describeText.text = desc;
                if (dpc.describePanel != null) dpc.describePanel.SetActive(true);
                var f = HarmonyLib.AccessTools.Field(typeof(DescribePanelController), "useDescribePanel");
                if (f != null) f.SetValue(dpc, false);      // 僵住：Update 不会去收拾它
                记("  [悬停提示] 已摆出「" + title + " / " + desc + "」并让它僵住（面板开=" + (dpc.describePanel != null && dpc.describePanel.activeSelf) + "）");
            }
            catch (System.Exception e) { 记("  !! 悬停提示失败: " + e.Message); }
            return true;
        }

        // 试音效：在 currentAudioClip 冷却表之外随便挑一个 clip 播一次，用来验证"黑幕期间是否被掐掉"
        static bool TryPlayOneSfx()
        {
            var am = Singleton<AudioManager>.Instance;
            if (am == null) { 记("  !! 试音效：没有 AudioManager"); return true; }
            // AudioClip 在 UnityEngine.AudioModule 里，工程没引那个程序集 ⇒ 全程走反射，别写死类型
            object clip = null; object clipArray = null;
            try
            {
                var data = am.GetType().GetField("audioData")?.GetValue(am);
                if (data != null)
                {
                    foreach (var f in data.GetType().GetFields())
                    {
                        var v = f.GetValue(data);
                        if (v == null) continue;
                        if (v.GetType().Name == "AudioClip") { clip = v; break; }
                        if (v is System.Array arr && arr.Length > 0 && arr.GetValue(0) != null && arr.GetValue(0).GetType().Name == "AudioClip")
                        { clip = arr.GetValue(0); clipArray = v; break; }
                    }
                }
            }
            catch { }
            if (clip == null) { 记("  !! 试音效：audioData 里没有可用 clip"); return true; }
            BlockSfxForTest = true;
            try
            {
                var m = clipArray != null
                    ? am.GetType().GetMethod("PlaySoundEffect", new[] { typeof(AudioType), clipArray.GetType() })
                    : am.GetType().GetMethod("PlaySoundEffect", new[] { typeof(AudioType), clip.GetType() });
                if (m != null) m.Invoke(am, new object[] { AudioType.UI, clipArray ?? clip });
            }
            catch (System.Exception e) { 记("  !! 试音效调用失败: " + e.Message); }
            finally { BlockSfxForTest = false; }
            string nm = "-";
            try { nm = clip.GetType().GetProperty("name")?.GetValue(clip) as string ?? "-"; } catch { }
            记("  [试音效] 请求播放 " + nm + (CurtainKeeper.Visible ? "（幕布盖着 ⇒ 应被丢掉）" : "（幕布已撤 ⇒ 应能听到）"));
            return true;
        }

        internal static bool BlockSfxForTest;

        // 音频核对：五个音源（BGM/BGS/UI/SE/ME）的 曲名/音量/是否在播 + AudioListener.volume + audioData 是否还在。
        // 「完全静音」这类反馈，先把这些值打出来，才知道是主音量、某个音源，还是配置引用被弄丢。
        static bool DumpAudioAll()
        {
            var am = Singleton<AudioManager>.Instance;
            if (am == null) { 记("  !! 音频核对：没有 AudioManager"); return true; }
            float master = -1f;
            try
            {
                var t = System.Type.GetType("UnityEngine.AudioListener, UnityEngine.AudioModule");
                var p = t?.GetProperty("volume", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (p != null) master = System.Convert.ToSingle(p.GetValue(null, null));
            }
            catch { }
            object data = null;
            try { data = am.GetType().GetField("audioData")?.GetValue(am); } catch { }
            记("  [音频核对] 主音量(AudioListener)=" + master.ToString("0.00")
                + " audioData=" + (data == null ? "缺失!" : "在")
                + " 音频冷却表=" + (am.currentAudioClip != null ? am.currentAudioClip.Count.ToString() : "null"));
            var getSrc = am.GetType().GetMethod("GetAudioSource");
            foreach (var type in new[] { AudioType.BGM, AudioType.BGS, AudioType.UI, AudioType.SE, AudioType.ME })
            {
                object src = null;
                try { src = getSrc?.Invoke(am, new object[] { type }); } catch { }
                if (!(src is UnityEngine.Object uo) || uo == null) { 记("    " + type + " 音源缺失"); continue; }
                var st = src.GetType();
                string clip = "-"; float vol = -1f; bool playing = false; bool mute = false;
                try { var c = st.GetProperty("clip")?.GetValue(src); if (c is UnityEngine.Object co && co != null) clip = co.name; } catch { }
                try { vol = System.Convert.ToSingle(st.GetProperty("volume")?.GetValue(src)); } catch { }
                try { playing = st.GetProperty("isPlaying")?.GetValue(src) is bool b && b; } catch { }
                try { mute = st.GetProperty("mute")?.GetValue(src) is bool m && m; } catch { }
                记("    " + type + " 曲=" + clip + " 音量=" + vol.ToString("0.00") + (playing ? " 在播" : " 未播") + (mute ? " 静音!" : ""));
            }
            return true;
        }

        // 卡槽：建造栏每张塔卡的冷却现状（塔名/剩余/总量/扇形/是否置灰）
        static bool DumpBuildCooldowns(JObject st)
        {
            var bpc = UnityEngine.Object.FindObjectOfType<BuildPanelController>();
            var list = bpc != null ? bpc.BuildButtonList : null;
            if (list == null || list.Count == 0)
            {
                int n = -1;
                try { n = Singleton<GameDataManager>.Instance.CurrentTowerList?.Count ?? 0; } catch { }
                记("  !! 卡槽：建造栏没建出来（CurrentTowerList=" + n + "，面板=" + (bpc != null) + "）");
                return true;
            }
            记("  [卡槽] 共 " + list.Count + " 张");
            foreach (var b in list)
            {
                if (b == null) continue;
                string n = "-";
                try { if (b.Tower != null && b.Tower.TowerData != null) n = b.Tower.TowerData.towerName; } catch { }
                float fill = b.cdImage != null ? b.cdImage.fillAmount : -1f;
                bool imgOn = b.cdImage != null && b.cdImage.gameObject.activeSelf;
                记("    " + n + " 剩余=" + SnapshotCapture.CdOf(b).ToString("0.00")
                    + "/" + SnapshotCapture.CdTotalOf(b).ToString("0.00")
                    + " 扇形=" + fill.ToString("0.00") + (imgOn ? "(显示)" : "(隐藏)")
                    + " 可点=" + (b.button != null ? b.button.interactable.ToString() : "?"));
            }
            return true;
        }

        // 卡槽冷却：给前 N 张卡按一个冷却秒数（测试用：不用真的建塔也能验证还原）
        static bool SeedBuildCooldown(JObject st)
        {
            float sec = st != null && st["秒"] != null ? (float)st["秒"] : 3f;
            int n = st != null && st["张数"] != null ? (int)st["张数"] : 1;
            var bpc = UnityEngine.Object.FindObjectOfType<BuildPanelController>();
            var list = bpc != null ? bpc.BuildButtonList : null;
            if (list == null || list.Count == 0) { 记("  !! 卡槽冷却：建造栏没建出来"); return true; }
            int done = 0;
            foreach (var b in list)
            {
                if (b == null || done >= n) continue;
                SnapshotCapture._bbCdTotal(b) = sec;
                SnapshotCapture._bbCd(b) = sec;
                if (b.cdImage != null) { b.cdImage.gameObject.SetActive(true); b.cdImage.fillAmount = 1f; }
                if (b.button != null) b.button.interactable = false;
                done++;
            }
            记("  [卡槽冷却] 已给 " + done + " 张卡设 " + sec.ToString("0.##") + "s 冷却");
            return true;
        }

        // 按键：走游戏自己的快捷键链路（KeyBoardEventHander.CallKeyPressedEvent），
        // 所以 TimeScaleController.canClick 这类"门"会照样生效——用它验证"准备阶段空格该不该动时间"。
        /// <summary>走一遍 F9 真正会走的那条路（Hotkey.Load），但不依赖 Unity 的 Input。
        /// 驱动里的"按键"只调 KeyBoardEventHander.CallKeyPressedEvent —— 那是游戏自己的快捷键总线，
        /// F5/F9 根本不走它（Hotkey.Update 直接读 Input.GetKeyDown），所以用它永远验不到 F9。</summary>
        static bool SimulateF9(JObject st)
        {
            try
            {
                var hk = UnityEngine.Object.FindObjectOfType<LevelSaveMod.Core.Hotkey>();
                if (hk == null) { 记("  !! 场上没有 Hotkey 组件"); return true; }
                var m = typeof(LevelSaveMod.Core.Hotkey).GetMethod("Load",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (m == null) { 记("  !! 找不到 Hotkey.Load"); return true; }
                记("  → 模拟 F9：调用 Hotkey.Load()");
                m.Invoke(hk, null);
            }
            catch (System.Exception e) { 记("  !! 模拟F9 失败: " + e.GetType().Name + " " + e.Message); }
            return true;
        }

        static bool SendKey(JObject st)
        {
            string key = st != null && st["键"] != null ? (string)st["键"] : "space";
            var tscs = UnityEngine.Object.FindObjectsOfType<TimeScaleController>();
            // "space" 是给不熟游戏的人写的名字：真正的快捷键字符串在 TimeScaleController.shortcutKey 上
            if (key == "space" && tscs.Length > 0 && tscs[0] != null && !string.IsNullOrEmpty(tscs[0].shortcutKey))
                key = tscs[0].shortcutKey;
            float before = UnityEngine.Time.timeScale;
            记("  [按键] 发 '" + key + "'（前 timeScale=" + before.ToString("0.##") + "）");
            try { KeyBoardEventHander.CallKeyPressedEvent(key); }
            catch (System.Exception e) { 记("  !! 按键链路异常: " + e.Message); }
            float after = UnityEngine.Time.timeScale;
            记("  [按键] 后 timeScale=" + after.ToString("0.##") + " 变化=" + (Mathf.Abs(after - before) > 0.01f ? "是" : "否"));
            foreach (var t in tscs)
            {
                if (t == null) continue;
                object can = null;
                try
                {
                    var f = typeof(TimeScaleController).GetField("canClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                    if (f != null) can = f.GetValue(t);
                }
                catch { }
                记("  [按键] " + t.name + " canClick=" + (can == null ? "?" : can.ToString()) + " 当前档=" + t.GetCurrentIndex());
            }
            return true;
        }

        // 点击核对：查"UI 看得见但点不动"。列出事件系统状态、中心点射线命中，以及所有
        // 铺满屏幕且 raycastTarget 的图形（最可能是它把点击全吃掉了）。
        static bool DumpClickBlockers(JObject st)
        {
            string tag = st != null && st["名"] != null ? (string)st["名"] : "点击核对";
            var es = UnityEngine.EventSystems.EventSystem.current;
            记("  [点击核对:" + tag + "] EventSystem=" + (es == null ? "null" : es.name + " enabled=" + es.enabled));
            object kbm = null;
            try { var t = typeof(UIManager).Assembly.GetType("KeyboardManager"); if (t != null) kbm = t.GetProperty("Instance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(null, null); } catch { }
            string ignoreV = "?";
            try { if (kbm != null) { var p = kbm.GetType().GetProperty("IgnoreInput"); ignoreV = p != null ? p.GetValue(kbm, null).ToString() : "?"; } } catch { }
            记("    IgnoreInput=" + ignoreV
                + " timeScale=" + UnityEngine.Time.timeScale.ToString("0.##")
                + " 面板开关=" + SingletonsUI());
            if (es != null)
            {
                var modules = es.GetComponents<UnityEngine.EventSystems.BaseInputModule>();
                var sb = new StringBuilder();
                foreach (var m in modules) sb.Append(m == null ? "null," : m.GetType().Name + (m.enabled ? "(on)," : "(OFF),"));
                记("    输入模块=" + (sb.Length == 0 ? "无" : sb.ToString()));
                var ped = new UnityEngine.EventSystems.PointerEventData(es);
                ped.position = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                var hits = new System.Collections.Generic.List<UnityEngine.EventSystems.RaycastResult>();
                es.RaycastAll(ped, hits);
                记("    中心点命中 " + hits.Count + " 个：");
                for (int i = 0; i < hits.Count && i < 6; i++)
                {
                    记("      #" + i + " " + (hits[i].gameObject == null ? "null" : PathOf(hits[i].gameObject.transform)) + " 深度=" + hits[i].sortingOrder + "/" + hits[i].depth);
                    // 逐个祖先看：激活了没、CanvasGroup 让不让穿透
                    for (var t2 = hits[i].gameObject.transform; t2 != null; t2 = t2.parent)
                    {
                        var cg2 = t2.GetComponent<CanvasGroup>();
                        var cv2 = t2.GetComponent<Canvas>();
                        记("           ↑ " + t2.name + " 激活=" + t2.gameObject.activeSelf
                            + (cg2 == null ? " 无CG" : " alpha=" + cg2.alpha.ToString("0.00") + " 挡射线=" + cg2.blocksRaycasts)
                            + (cv2 == null ? "" : " Canvas排序=" + cv2.sortingOrder));
                    }
                }
            }
            var full = new System.Collections.Generic.List<string>();
            foreach (var g in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Graphic>(true))
            {
                if (g == null || !g.raycastTarget || !g.isActiveAndEnabled) continue;
                var rt = g.rectTransform;
                if (rt == null) continue;
                var c = new Vector3[4];
                rt.GetWorldCorners(c);
                float w = Mathf.Abs(c[2].x - c[0].x), h = Mathf.Abs(c[2].y - c[0].y);
                if (w < Screen.width * 0.9f || h < Screen.height * 0.9f) continue;
                var cg = g.GetComponentInParent<CanvasGroup>();
                float a = cg != null ? cg.alpha : 1f;
                bool br = cg == null || cg.blocksRaycasts;
                if (a < 0.01f || !br) continue;
                var cv = g.GetComponentInParent<Canvas>();
                full.Add(PathOf(g.transform) + " 颜色=" + UnityEngine.ColorUtility.ToHtmlStringRGBA(g.color) + " alpha=" + a.ToString("0.00")
                    + " canvas排序=" + (cv == null ? -1 : cv.sortingOrder));
            }
            记("    铺满屏幕的射线目标 " + full.Count + " 个：");
            foreach (var s in full) 记("      · " + s);
            return true;
        }

        static string SingletonsUI()
        {
            var ui = Singleton<UIManager>.Instance;
            if (ui == null) return "无UIManager";
            return "ok";
        }

        static string PathOf(Transform t)
        {
            var sb = new StringBuilder(t.name);
            for (var p = t.parent; p != null; p = p.parent) sb.Insert(0, p.name + "/");
            return sb.ToString();
        }

        // 界面核对：把 UIManager 上挂的所有面板/控制器连同「激活/透明度/屏幕框」列出来，
        // 第二次调用打印与上一次的差异（消失/新出现）。用来抓"HUD 整片不见"这种数值看不出来的问题。
        static readonly Dictionary<string, string> _panelLast = new Dictionary<string, string>();

        static bool DumpPanels(JObject st)
        {
            string tag = st != null && st["名"] != null ? (string)st["名"] : "界面核对";
            var uis = UnityEngine.Object.FindObjectsOfType<UIManager>(true);
            if (uis.Length == 0) { 记("  !! 界面核对：场景里没有 UIManager"); return true; }
            var now = new Dictionary<string, string>();
            foreach (var ui in uis)
            {
                foreach (var f in ui.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    object v = null;
                    try { v = f.GetValue(ui); } catch { continue; }
                    if (v == null) continue;
                    MonoBehaviour mb = v as MonoBehaviour;
                    GameObject go = v as GameObject;
                    if (mb == null && go == null) continue;
                    var t = mb != null ? mb.transform : go.transform;
                    if (t == null) continue;
                    string path = t.name;
                    var cg = t.GetComponent<CanvasGroup>();
                    float alpha = cg != null ? cg.alpha : 1f;
                    bool active = t.gameObject.activeInHierarchy;
                    string pos = "-";
                    var rt = t as RectTransform;
                    if (rt != null)
                    {
                        var corners = new Vector3[4];
                        rt.GetWorldCorners(corners);
                        pos = "(" + corners[0].x.ToString("0") + "," + corners[0].y.ToString("0") + ")-(" + corners[2].x.ToString("0") + "," + corners[2].y.ToString("0") + ")";
                    }
                    now[f.Name + "=" + path] = (active ? "on" : "OFF") + " a=" + alpha.ToString("0.00") + " " + pos;
                }
            }
            // 准备面板的两颗按钮单独打：战斗态本该是收起来的，"游戏在跑但开始游戏还在"就靠这行看
            try
            {
                var pp = UnityEngine.Object.FindObjectOfType<PreparePanelController>();
                if (pp != null)
                {
                    string D(RectTransform rt) => rt == null ? "缺" : ((rt.gameObject.activeSelf ? "显示" : "隐藏") + " (" + rt.position.x.ToString("0") + "," + rt.position.y.ToString("0") + ")");
                    记("    准备按钮: 开始游戏=" + D(pp.startButton) + "  选塔=" + D(pp.selectButton));
                }
            }
            catch { }
            记("  [界面核对:" + tag + "] 共 " + now.Count + " 个面板字段");
            foreach (var kv in now) 记("    " + kv.Key + " → " + kv.Value);
            if (_panelLast.Count > 0)
            {
                foreach (var kv in _panelLast)
                {
                    if (!now.ContainsKey(kv.Key)) 记("    ✗ 消失: " + kv.Key + "（上次 " + kv.Value + "）");
                    else if (kv.Value != now[kv.Key] && kv.Value.StartsWith("on") && now[kv.Key].StartsWith("OFF"))
                        记("    ✗ 被关掉: " + kv.Key + "（上次 " + kv.Value + " 现在 " + now[kv.Key] + "）");
                }
                foreach (var kv in now) if (!_panelLast.ContainsKey(kv.Key)) 记("    ＋ 新出现: " + kv.Key + " → " + kv.Value);
            }
            _panelLast.Clear();
            foreach (var kv in now) _panelLast[kv.Key] = kv.Value;
            return true;
        }

        static bool DumpLockMode(JObject st)
        {
            string tag = S(st, "名");
            var gm = Singleton<GameManager>.Instance;
            var ld = gm?.currentLevelData;
            var gd = Singleton<GameDataManager>.Instance;
            string mode = ld == null ? "?" : ld.levelGameMode.ToString();
            int lockN = ld?.lockModeTowers == null ? 0 : ld.lockModeTowers.Count;
            int curN = gd?.CurrentTowerList == null ? 0 : gd.CurrentTowerList.Count;
            var names = new StringBuilder();
            if (gd?.CurrentTowerList != null)
                foreach (var t in gd.CurrentTowerList) { if (t == null) continue; names.Append(names.Length > 0 ? "," : "").Append(t.name); }
            var panels = UnityEngine.Object.FindObjectsOfType<PreparePanelController>(true);
            记("  [选卡状态 " + tag + "] 模式=" + mode + " 关卡锁定塔=" + lockN + " 当前可选塔=" + curN
                + " 准备面板=" + panels.Length
                + (names.Length == 0 ? " 清单=空" : " 清单=" + (names.Length > 120 ? names.ToString(0, 120) + "…" : names.ToString())));
            return true;
        }

        /// <summary>从主界面走游戏自己的转场进「地图」场景（MapUIManager 只在那里），
        /// 章节页是按章节懒加载的，不进地图场景就永远看不到 SC 这些章节的关卡组。</summary>
        static bool GotoMapScene(JObject st)
        {
            if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "MainMenu")
            {
                记("  → 进地图：当前场景=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "，不用再进");
                return true;
            }
            try
            {
                int idx = Singleton<ConstManager>.Instance.gameConstConfig.mapSceneIndex;
                记("  → 进地图：SetTranstion(" + idx + ")");
                Singleton<TranstionManager>.Instance.SetTranstion(idx);
            }
            catch (System.Exception e) { 记("  !! 进地图失败: " + e.GetType().Name + " " + e.Message); return true; }
            _waitUntil = _now + 3f;
            return true;
        }

        /// <summary>列出地图界面的章节表（含未激活的页），顺带能用「章节」参数把某一页激活 ——
        /// 选关是按章节页懒加载的，不激活那一页就找不到它下面的关卡组（实测 SC 章节就是这样）。</summary>
        static bool DumpChapters(JObject st)
        {
            string want = st != null && st["章节"] != null ? st["章节"].ToString() : "";
            var uis = UnityEngine.Object.FindObjectsOfType<MapUIManager>(true);
            if (uis.Length == 0) { 记("  !! 章节表：没有 MapUIManager（不在地图场景？）"); return true; }
            foreach (var ui in uis)
            {
                var datas = ui.chapterSelectButtonDatas;
                if (datas == null) { 记("  !! 章节表：chapterSelectButtonDatas 为空"); continue; }
                记("  [章节表] 共 " + datas.Count + " 页（MapUIManager=" + ui.name + "）");
                for (int i = 0; i < datas.Count; i++)
                {
                    var d = datas[i];
                    if (d == null) { 记("    #" + i + " (null)"); continue; }
                    var mc = d.mapContent;
                    var btns = mc == null ? new LevelSelectButton[0] : mc.GetComponentsInChildren<LevelSelectButton>(true);
                    var names = new StringBuilder();
                    foreach (var b in btns)
                    {
                        var g = b == null ? null : b.LevelDatas;
                        if (g == null) continue;
                        names.Append(names.Length > 0 ? "," : "").Append(string.IsNullOrEmpty(g.name) ? "<无名:" + g.levelNameText + ">" : g.name);
                    }
                    记("    #" + i + " 章节=" + d.chapterNameText + " 页=" + (mc == null ? "null" : mc.name)
                        + " 激活=" + (mc != null && mc.activeSelf) + " 按钮=" + btns.Length + " 组=" + (names.Length == 0 ? "-" : names.ToString()));
                }
            }
            if (!string.IsNullOrEmpty(want))
            {
                foreach (var ui in uis)
                {
                    var datas = ui.chapterSelectButtonDatas;
                    if (datas == null) continue;
                    var hit = datas.Find(x => x != null && x.chapterNameText == want);
                    if (hit == null) continue;
                    记("  → 章节表：激活章节页 " + want);
                    try { ui.ClickChapterButtonEvent(want, true); } catch (System.Exception e) { 记("  !! 激活章节页失败: " + e.GetType().Name + " " + e.Message); }
                    break;
                }
            }
            return true;
        }

        /// <summary>测试开关：让读档卡在"等静默载入协程结束"，用来看超时兜底会不会中止 + 撤幕布。</summary>
        static bool StallQuietDone(JObject st)
        {
            bool on = st == null || st["开"] == null || (bool)st["开"];
            SlotLoader.DebugStallQuietDone = on;
            记("  → 卡住静默载入 = " + on + "（Phase2Timeout=" + SlotLoader.Phase2Timeout.ToString("0") + "s）");
            return true;
        }

        /// <summary>按偏移挪主相机（等价于拖视角，但不碰鼠标）：用来验证"相机位置/缩放"有没有被存进档并还原。</summary>
        static bool MoveCamera(JObject st)
        {
            var cam = Camera.main;
            if (cam == null) { 记("  !! 相机移：没有主相机"); return true; }
            float dx = st != null && st["x"] != null ? (float)st["x"] : 3f;
            float dy = st != null && st["y"] != null ? (float)st["y"] : 2f;
            float size = st != null && st["size"] != null ? (float)st["size"] : -1f;
            var p = cam.transform.position;
            记("  → 相机移 前=(" + p.x.ToString("0.000") + "," + p.y.ToString("0.000") + ") size=" + cam.orthographicSize.ToString("0.000")
                + " 偏移=(" + dx.ToString("0.0") + "," + dy.ToString("0.0") + ")" + (size > 0f ? " 目标size=" + size.ToString("0.00") : ""));
            cam.transform.position = new Vector3(p.x + dx, p.y + dy, p.z);
            if (size > 0f) cam.orthographicSize = size;
            LogCamera(st);
            return true;
        }

        static bool LogCamera(JObject st)
        {
            var cam = Camera.main;
            if (cam == null) { 记("  !! 相机位：没有主相机"); return true; }
            var cc = Singleton<CameraController>.Instance;
            string state = "?";
            try { state = cc == null ? "?" : HarmonyLib.AccessTools.FieldRefAccess<CameraController, int>("cameraState")(cc).ToString(); } catch { }
            string mouse = "";
            if (cc != null)
            {
                var f = HarmonyLib.AccessTools.FieldRefAccess<CameraController, Vector3>("lastMousePosition");
                var v = f(cc);
                mouse = " lastMouse=(" + v.x.ToString("0.00") + "," + v.y.ToString("0.00") + ")";
            }
            记("  [相机位 " + S(st, "名") + "] 位=(" + cam.transform.position.x.ToString("0.000")
                + "," + cam.transform.position.y.ToString("0.000") + ") size=" + cam.orthographicSize.ToString("0.000")
                + " 态=" + state + mouse + " 帧=" + Time.frameCount);
            return true;
        }

        // 把塔的"当前状态计时"写成已知值，用来验证存档到底有没有把冷却进度存下来：
        // 存前是 态时=0.500 冷却=0.350，读档后必须还是这两个数，不然就是没存/没还原。
        static bool SetTowerTimer(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            all = System.Array.FindAll(all, x => x != null && !HierarchyBuilder.IsTemplate(x));
            float stateTime = F(st, "时", 0.5f);
            float cd = F(st, "冷", 0f);
            int wantState = I(st, "态", -1);
            int n = 0;
            foreach (var t in all)
            {
                ReflectionCache.SetTowerStateTime(t, stateTime);
                ReflectionCache.Tower_AtkCd(t) = cd;
                if (wantState >= 0) ReflectionCache.Tower_ActiveState(t) = (TowerActiveState)wantState;
                n++;
            }
            记("  → 设塔态 时=" + stateTime.ToString("0.000") + " 冷=" + cd.ToString("0.000")
                + (wantState >= 0 ? " 态=" + wantState : "") + " 改塔=" + n);
            return true;
        }

        static bool DiagnoseTowers(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Tower>();
            all = System.Array.FindAll(all, x => x != null && !HierarchyBuilder.IsTemplate(x));
            var byName = new Dictionary<string, int>();
            var byType = new Dictionary<string, int>();
            var shownNames = new HashSet<string>();   // 每类塔只显示一条样本，别污染名称分布
            var sb = new StringBuilder();
            int shown = 0;
            foreach (var t in all)
            {
                if (t == null) continue;
                string tn = t.TowerData == null ? "?" : t.TowerData.towerName;
                string cn = t.GetType().Name;
                byName.TryGetValue(tn, out int c1); byName[tn] = c1 + 1;
                byType.TryGetValue(cn, out int c2); byType[cn] = c2 + 1;
                if (shown < 8 && shownNames.Add(tn))
                {
                    shown++;
                    sb.Append(Environment.NewLine + "    " + cn + "/" + tn + " 级=" + t.Level
                        + " 形态=" + t.ReapckType + " 状态=" + t.TowerActiveState
                        + " hp=" + t.Health + " 位=(" + t.transform.position.x.ToString("0.00")
                        + "," + t.transform.position.y.ToString("0.00") + ")"
                        + " 子物体=" + t.transform.childCount + " 组件数=" + t.GetComponents<Component>().Length
                        + " canAttack=" + (t.TowerData == null ? "?" : t.TowerData.canAttack.ToString())
                        + " needTarget=" + (t.TowerData == null ? "?" : t.TowerData.needTarget.ToString())
                        + " 射程=" + t.AttackRange.ToString("0.00")
                        + " 攻击层=" + (t.TowerData == null ? "?" : t.TowerData.attackLayer.value.ToString())
                        + " 圈内碰撞体=" + (t.TowerData == null ? "?"
                            : Physics2D.OverlapCircleAll(t.transform.position, t.AttackRange, t.TowerData.attackLayer).Length.ToString())
                        // 分层计数：判断"打不到目标"到底是层没对上还是范围内真没怪。
                        // 7=Enemy 14=EnemyWall 15=EnemyFly（见 ProjectSettings/TagManager.asset）
                        + " 层7=" + Physics2D.OverlapCircleAll(t.transform.position, t.AttackRange, 1 << 7).Length
                        + " 层14=" + Physics2D.OverlapCircleAll(t.transform.position, t.AttackRange, 1 << 14).Length
                        + " 层15=" + Physics2D.OverlapCircleAll(t.transform.position, t.AttackRange, 1 << 15).Length
                        + " 目标=" + (ReflectionCache.Tower_LockTarget(t) == null ? "null" : ReflectionCache.Tower_LockTarget(t).name)
                        + " 冷却=" + ReflectionCache.Tower_AtkCd(t).ToString("0.00"));
                }
            }
            var parts = new List<string>();
            foreach (var kv in byName) parts.Add(kv.Key + "×" + kv.Value);
            // 受损统计：存档/读档前后比"有几座塔不是满血"，比只比某座样本更可靠（样本会按枚举顺序漂）
            int damaged = 0, hpSum = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var t = all[i];
                if (t == null) continue;
                hpSum += t.Health;
                int mh = t.TowerData == null ? 0 : t.MaxHealth;   // TowerData 为空时 MaxHealth 会空引用
                if (mh > 0 && t.Health < mh) damaged++;
            }
            记("  [塔诊断] 总数=" + all.Length + " 名称分布=" + string.Join(",", parts.ToArray())
                + " 类型数=" + byType.Count + " 受损=" + damaged + " 血量合计=" + hpSum + sb);
            return true;
        }

/// <summary>
        /// 子物体调查：把每座塔（可含敌人）的整个层级、每个子物体的局部变换 / 激活状态 /
        /// 以及节点上游戏组件（Assembly-CSharp）的字段值，追加写到文本文件。
        /// 目的：用数据回答"子物体上到底有没有需要存档的状态"——同一对局里采两次，diff 即答案。
        /// </summary>
        static bool SurveyChildren(JObject st)
        {
            string path = S(st, "文件");
            if (string.IsNullOrEmpty(path)) path = @"_子调查.txt";
            string kind = S(st, "种类");
            if (string.IsNullOrEmpty(kind)) kind = "塔";
            int depth = 3, cap = 6000;
            if (st != null && st["深度"] != null) int.TryParse(st["深度"].ToString(), out depth);
            if (st != null && st["上限"] != null) int.TryParse(st["上限"].ToString(), out cap);
            if (depth < 0) depth = 0;
            if (depth > 6) depth = 6;
            if (cap <= 0) cap = 6000;

            var sb = new StringBuilder();
            int nodes = 0;
            sb.AppendLine();
            sb.AppendLine("#### 采样 " + DateTime.Now.ToString("HH:mm:ss.fff") + " 场景="
                + SceneManager.GetActiveScene().name + " 种类=" + kind);

            if (kind == "塔" || kind == "全")
            {
                var towers = UnityEngine.Object.FindObjectsOfType<Tower>();
                sb.AppendLine("塔数=" + towers.Length);
                int idx = 0;
                foreach (var t in towers)
                {
                    if (t == null) continue;
                    string tn = t.TowerData == null ? "?" : t.TowerData.towerName;
                    sb.AppendLine("T" + (idx++) + " " + t.GetType().Name + "/" + tn
                        + " 级=" + t.Level + " 形态=" + t.ReapckType + " 状态=" + t.TowerActiveState
                        + " hp=" + ScF(t.Health) + " 位=" + ScV(t.transform.position)
                        + " 子=" + t.transform.childCount);
                    WalkNode(sb, t.transform, 1, depth, ref nodes, cap);
                    foreach (var c in t.GetComponents<Component>()) DumpGameComp(sb, c, "    ", 80);
                }
            }
            if (kind == "敌")
            {
                var enemies = UnityEngine.Object.FindObjectsOfType<Enemy>();
                sb.AppendLine("敌数=" + enemies.Length);
                int idx = 0;
                foreach (var e in enemies)
                {
                    if (e == null) continue;
                    sb.AppendLine("E" + (idx++) + " " + e.GetType().Name + " " + e.name
                        + " 状态=" + e.EnemyState + " hp=" + ScF(e.Health)
                        + " 位=" + ScV(e.transform.position) + " 子=" + e.transform.childCount);
                    WalkNode(sb, e.transform, 1, depth, ref nodes, cap);
                }
            }

            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                记("  !! 子调查写文件失败：" + ex.Message);
                _fail++;
                return true;
            }
            记("  [子调查] 种类=" + kind + " 节点=" + nodes + " 字节=" + sb.Length + " → " + path);
            return true;
        }

/// <summary>
        /// 塔预设普查：遍历 ConstManager.gameConstConfig.GetAllTowers(true) 的**全部原型 prefab**，
        /// 把每个原型的层级（子物体名 / 局部变换 / 隐藏标志 / 子物体上的游戏组件字段）落到文本文件，
        /// 并统计"有子物体游戏组件的原型数 / 有非常规子变换的原型数"。
        /// 用途：不依赖具体关卡就能回答"88 个塔子类里有多少把状态放在子物体上"。
        /// </summary>
        static bool SurveyTowerPrefabs(JObject st)
        {
            string path = S(st, "文件");
            if (string.IsNullOrEmpty(path)) path = @"_塔预设.txt";
            int dumpDepth = 4;
            if (st != null && st["深度"] != null) int.TryParse(st["深度"].ToString(), out dumpDepth);

            var gm = Singleton<ConstManager>.Instance;
            if (gm == null || gm.gameConstConfig == null)
            {
                记("  !! 塔预设 缺少 ConstManager / gameConstConfig（要先进关卡）");
                _fail++;
                return true;
            }
            var list = gm.gameConstConfig.GetAllTowers(true);
            var sb = new StringBuilder();
            sb.AppendLine();
            sb.AppendLine("#### 塔预设表 " + DateTime.Now.ToString("HH:mm:ss.fff") + " 原型数=" + (list == null ? 0 : list.Count));

            int total = 0, withChildComp = 0, withOdd = 0, maxDepthAll = 0, maxNodes = 0;
            var kinds = new Dictionary<string, int>();
            var oddNames = new List<string>();
            if (list != null)
            {
                foreach (var p in list)
                {
                    if (p == null) continue;
                    total++;
                    var proto = p.GetComponent<Tower>();
                    string tn = proto != null && proto.TowerData != null ? proto.TowerData.towerName : "?";
                    string cn = proto != null ? proto.GetType().Name : p.name;
                    kinds.TryGetValue(cn, out int kc); kinds[cn] = kc + 1;

                    int nodes = 0, comps = 0, odd = 0, maxd = 0;
                    var detail = new StringBuilder();
                    WalkPrefab(detail, p.transform, 1, dumpDepth, ref nodes, ref comps, ref odd, ref maxd);

                    if (comps > 0) withChildComp++;
                    if (odd > 0) { withOdd++; if (oddNames.Count < 30) oddNames.Add(cn + "/" + tn + "(非常规" + odd + ")"); }
                    if (maxd > maxDepthAll) maxDepthAll = maxd;
                    if (nodes > maxNodes) maxNodes = nodes;

                    sb.AppendLine("P " + cn + "/" + tn + " 根子=" + p.transform.childCount
                        + " 节点=" + nodes + " 深度=" + maxd + " 子物体游戏组件=" + comps + " 非常规子=" + odd);
                    sb.Append(detail);
                }
            }
            sb.AppendLine("---- 汇总: 原型=" + total + " 有子物体游戏组件=" + withChildComp
                + " 有非常规子变换/隐藏=" + withOdd + " 最大深度=" + maxDepthAll + " 最大节点数=" + maxNodes);
            if (oddNames.Count > 0) sb.AppendLine("非常规样本: " + string.Join(" | ", oddNames.ToArray()));
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex) { 记("  !! 塔预设写文件失败：" + ex.Message); _fail++; return true; }
            记("  [塔预设] 原型=" + total + " 有子物体游戏组件=" + withChildComp + " 有非常规子=" + withOdd
                + " 最大深度=" + maxDepthAll + " 最大节点数=" + maxNodes + " 字节=" + sb.Length + " → " + path);
            return true;
        }

        static void WalkPrefab(StringBuilder sb, Transform tr, int depth, int dumpDepth,
                               ref int nodes, ref int comps, ref int odd, ref int maxd)
        {
            for (int i = 0; i < tr.childCount; i++)
            {
                var c = tr.GetChild(i);
                nodes++;
                if (depth > maxd) maxd = depth;
                bool ident = c.localPosition == Vector3.zero
                    && Quaternion.Angle(c.localRotation, Quaternion.identity) < 0.5f
                    && (c.localScale - Vector3.one).sqrMagnitude < 1e-6f
                    && c.gameObject.activeSelf;
                if (!ident) odd++;
                int gc = 0;
                foreach (var comp in c.GetComponents<Component>())
                {
                    if (comp == null || !IsGameComp(comp)) continue;
                    gc++;
                    if (depth <= dumpDepth) ScDumpComp(sb, comp, new string(' ', depth * 2 + 2), 12);
                }
                comps += gc;
                sb.AppendLine(new string(' ', depth * 2) + "#" + c.name + (ident ? "" : " !非常规")
                    + " 子=" + c.childCount + " 游戏组件=" + gc
                    + " lpos=" + ScV(c.localPosition) + " lscale=" + ScV(c.localScale)
                    + (c.gameObject.activeSelf ? "" : " 隐藏"));
                if (depth < 8) WalkPrefab(sb, c, depth + 1, dumpDepth, ref nodes, ref comps, ref odd, ref maxd);
            }
        }

        static bool IsGameComp(Component comp)
        {
            var t = comp.GetType();
            string asm = t.Assembly.GetName().Name ?? "";
            string ns = t.Namespace ?? "";
            if (asm.StartsWith("UnityEngine") || asm.StartsWith("Unity.")) return false;
            if (ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro") || ns.StartsWith("DG.Tweening")) return false;
            return true;
        }

        /// <summary>同 DumpGameComp，但用来写 prefab 普查的超长行（字段上限更小）。</summary>
        static void ScDumpComp(StringBuilder sb, Component comp, string indent, int maxFields)
        {
            if (comp == null) return;
            var t = comp.GetType();
            var parts = new List<string>();
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (parts.Count >= maxFields) break;
                string v;
                try { v = ScF(f.GetValue(comp)); } catch { v = "<err>"; }
                if (v == null) continue;
                parts.Add(f.Name + "=" + v);
            }
            sb.AppendLine(indent + "[" + t.Name + "] " + string.Join(" ", parts.ToArray()));
        }

/// <summary>
        /// 故意改动某个塔的**子物体**状态（缩放 / 激活），用来验证"子物体状态能否存下来并还原"。
        /// 不依赖游戏自己会不会改这些子物体——驱动模拟"被游戏改过"的状态。
        /// 参数：塔（TowerData.towerName 包含即可）、子（子物体名，递归找）、缩放、激活。
        /// </summary>
        static bool MutateChild(JObject st)
        {
            string towerWant = S(st, "塔");
            string childName = S(st, "子");
            bool hasScale = st != null && st["缩放"] != null;
            float scale = hasScale ? (float)st["缩放"] : 1f;
            bool active = st == null || st["激活"] == null || (bool)st["激活"];

            var towers = UnityEngine.Object.FindObjectsOfType<Tower>();
            foreach (var t in towers)
            {
                if (t == null || t.TowerData == null) continue;
                if (string.IsNullOrEmpty(towerWant) || !t.TowerData.towerName.Contains(towerWant)) continue;
                var child = FindChildDeep(t.transform, childName);
                if (child == null) continue;
                if (hasScale) child.localScale = new Vector3(scale, scale, 1f);
                child.gameObject.SetActive(active);
                记("  [改子] " + t.TowerData.towerName + " / " + childName
                    + (hasScale ? " 缩放=" + scale.ToString("0.##") : "")
                    + " 激活=" + (active ? 1 : 0)
                    + " → 实测 lscale=" + ScV(child.localScale) + " active=" + (child.gameObject.activeSelf ? 1 : 0));
                return true;
            }
            记("  !! 改子 找不到塔「" + towerWant + "」或子物体「" + childName + "」");
            _fail++;
            return true;
        }

        static Transform FindChildDeep(Transform tr, string name)
        {
            for (int i = 0; i < tr.childCount; i++)
            {
                var c = tr.GetChild(i);
                if (c.name == name) return c;
                var deep = FindChildDeep(c, name);
                if (deep != null) return deep;
            }
            return null;
        }

        static void WalkNode(StringBuilder sb, Transform tr, int depth, int maxDepth, ref int nodes, int cap)
        {
            for (int i = 0; i < tr.childCount && nodes < cap; i++)
            {
                var c = tr.GetChild(i);
                nodes++;
                string ind = new string(' ', depth * 2);
                sb.AppendLine(ind + "#" + c.name
                    + " active=" + (c.gameObject.activeSelf ? 1 : 0)
                    + " lpos=" + ScV(c.localPosition)
                    + " lrotZ=" + c.localEulerAngles.z.ToString("0.0")
                    + " lscale=" + ScV(c.localScale)
                    + " 子=" + c.childCount);
                foreach (var comp in c.GetComponents<Component>())
                    DumpGameComp(sb, comp, ind + "  ", 24);
                if (depth < maxDepth) WalkNode(sb, c, depth + 1, maxDepth, ref nodes, cap);
            }
        }

        /// <summary>只写游戏本体 / mod 程序集上的组件字段；引擎组件（Transform/SpriteRenderer/...）跳过。</summary>
        static void DumpGameComp(StringBuilder sb, Component comp, string indent, int maxFields)
        {
            if (comp == null) return;
            if (!IsGameComp(comp)) return;
            var t = comp.GetType();

            var parts = new List<string>();
            var beh = comp as Behaviour;
            var tt = t;
            while (tt != null && tt != typeof(object) && tt != typeof(MonoBehaviour)
                   && tt != typeof(Behaviour) && tt != typeof(Component) && parts.Count < maxFields)
            {
                if (tt.Assembly.GetName().Name != t.Assembly.GetName().Name) break;
                foreach (var f in tt.GetFields(BindingFlags.Instance | BindingFlags.Public
                                               | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (parts.Count >= maxFields) break;
                    string v;
                    try { v = ScF(f.GetValue(comp)); } catch { v = "<err>"; }
                    if (v == null) continue;
                    parts.Add((f.IsStatic ? "s:" : "") + f.Name + "=" + v);
                }
                tt = tt.BaseType;
            }
            sb.AppendLine(indent + "[" + t.Name + (beh != null ? " enabled=" + (beh.enabled ? 1 : 0) : "")
                + "] " + string.Join(" ", parts.ToArray()));
        }

        static string ScV(Vector3 v)
        {
            return "(" + v.x.ToString("0.###") + "," + v.y.ToString("0.###") + "," + v.z.ToString("0.###") + ")";
        }

        /// <summary>值格式化：返回 null = 该字段不写（引用类型噪声）。</summary>
        static string ScF(object v)
        {
            if (v == null) return "null";
            if (v is string s) return "\"" + (s.Length > 24 ? s.Substring(0, 24) + "…" : s) + "\"";
            if (v is bool b) return b ? "1" : "0";
            if (v is float f) return f.ToString("0.###");
            if (v is double d) return d.ToString("0.###");
            if (v is Vector3 v3) return ScV(v3);
            if (v is Vector2 v2) return "(" + v2.x.ToString("0.###") + "," + v2.y.ToString("0.###") + ")";
            if (v is Color col) return "(r" + col.r.ToString("0.##") + ",g" + col.g.ToString("0.##") + ",b" + col.b.ToString("0.##") + ")";
            if (v is UnityEngine.Object) return null;
            if (v is System.Collections.IList list) return "list[" + list.Count + "]";
            var ty = v.GetType();
            if (ty.IsEnum || ty.IsPrimitive) return v.ToString();
            return null;
        }

        /// <summary>读档后敌人的活体诊断：状态 / 血量 / 位置 / 目标点 / 刚体速度，用数据判断"为什么不动"。</summary>
        static bool DiagnoseEnemies(JObject st)
        {
            var all = UnityEngine.Object.FindObjectsOfType<Enemy>();
            int nullRb = 0, moving = 0, notMovingState = 0;
            // ★ 决定性证据：游戏自己的移动代码用的是私有字段 rigidbody2D（Enemy.cs:10/:111），
            //   不是 GetComponent。字段串到别人身上时，速度永远写不到自己身上。
            var fieldIds = new Dictionary<int, int>();
            int fieldNull = 0, fieldDiffers = 0;
            var sb = new StringBuilder();
            for (int i = 0; i < all.Length; i++)
            {
                var e = all[i];
                if (e == null) continue;
                var rb = e.GetComponent<Rigidbody2D>();
                if (rb == null) nullRb++;
                else if (rb.velocity.magnitude > 0.01f) moving++;
                if (e.EnemyState != EnemyState.Moving) notMovingState++;

                var frb = ReflectionCache.Enemy_RB(e);
                if (frb == null) fieldNull++;
                else
                {
                    int fid = frb.GetInstanceID();
                    fieldIds.TryGetValue(fid, out int fc);
                    fieldIds[fid] = fc + 1;
                    if (rb != null && fid != rb.GetInstanceID()) fieldDiffers++;
                }

                if (i < 2)
                {
                    var rbField = typeof(Enemy).GetField("rigidbody2D",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Public);
                    var rbFiled = rbField == null ? "无字段" : (rbField.GetValue(e) == null ? "null" : "有值");
                    var tgt = ReflectionCache.Enemy_Target(e);
                    sb.Append(Environment.NewLine + "    敌" + i + " 状态=" + e.EnemyState + " hp=" + e.Health + "/" + e.MaxHealth
                        + " 位=(" + e.transform.position.x.ToString("0.00") + "," + e.transform.position.y.ToString("0.00") + ")"
                        + " 目标=(" + tgt.x.ToString("0.00") + "," + tgt.y.ToString("0.00") + ")"
                        + " 路径点=" + ReflectionCache.Enemy_PathIdx(e) + "/" + (ReflectionCache.Enemy_TargetList(e)?.Count ?? -1)
                        + " 速比=" + ReflectionCache.Enemy_SpeedMul(e).ToString("0.00")
                        + " data=" + (e.enemyData == null ? "null" : e.enemyData.name)
                        + " 加速度=" + (e.enemyData == null ? "?" : e.enemyData.acceleration.ToString("0.00"))
                        + " rb=" + (rb == null ? "null" : rb.bodyType + ",sim=" + rb.simulated + ",v=" + rb.velocity.magnitude.ToString("0.000"))
                        + " 休眠=" + (rb == null ? "?" : rb.IsSleeping().ToString())
                        + " 约束=" + (rb == null ? "?" : rb.constraints.ToString())
                        + " 重力=" + (rb == null ? "?" : rb.gravityScale.ToString("0.0"))
                        + " 插值=" + (rb == null ? "?" : rb.interpolation.ToString())
                        + " 休眠模式=" + (rb == null ? "?" : rb.sleepMode.ToString())
                        + " Enemy组件数=" + e.GetComponents<Enemy>().Length + "/" + e.GetComponentsInChildren<Enemy>(true).Length
                        + " 刚体字段=" + rbFiled
                        + " 组件enabled=" + e.enabled + " 物体激活=" + e.gameObject.activeInHierarchy
                        + " 目标向量=" + (tgt - e.transform.position).magnitude.ToString("0.00")
                        + " maxSpeed=" + (e.enemyData == null ? "?" : e.enemyData.maxSpeed.ToString("0.00")));
                }
            }
            int maxShare = 0;
            foreach (var kv in fieldIds) if (kv.Value > maxShare) maxShare = kv.Value;
            记("  [敌人诊断] 物理模式=" + Physics2D.simulationMode + " 固定步=" + Time.fixedDeltaTime
                + " 总数=" + all.Length + " rb缺失=" + nullRb + " 速度>0.01的=" + moving
                + " 非Moving状态=" + notMovingState + " timeScale=" + Time.timeScale
                + " fixedDt=" + Time.fixedDeltaTime.ToString("0.0000")
                + " | 刚体字段: null=" + fieldNull + " 与自身不符=" + fieldDiffers
                + " 不同刚体数=" + fieldIds.Count + " 最多共用=" + maxShare + sb);
            return true;
        }

        static bool WaitSeconds(JObject st)
        {
            ResumeIfPaused();
            float sec = st != null && st["秒"] != null ? (float)st["秒"] : 1f;
            记("  → 等待 " + sec + " 秒");
            _waitUntil = _now + sec;
            return true;
        }

        static bool WaitEnemies(JObject st)
        {
            int need = st != null && st["至少"] != null ? (int)st["至少"] : 3;
            float cap = st != null && st["上限秒"] != null ? (float)st["上限秒"] : 60f;
            ResumeIfPaused();
            int n = Count<Enemy>();
            if (n >= need) { 记("  → 敌人到位 敌=" + n); return true; }
            if (_stepStart <= 0f) _stepStart = _now;
            if (_now - _stepStart > cap) { 记("  !! 等敌人超时（" + cap + " 秒）敌=" + n + " < " + need); return true; }
            return false;
        }

        /// <summary>等场上有子弹（子弹寿命只有零点几秒，单点采样必然漏）。</summary>
        static bool WaitBullets(JObject st)
        {
            int need = st != null && st["至少"] != null ? (int)st["至少"] : 1;
            float cap = st != null && st["上限秒"] != null ? (float)st["上限秒"] : 30f;
            ResumeIfPaused();
            int n = Count<Bullet>();
            if (n >= need) { 记("  → 子弹到位 弹=" + n); return true; }
            if (_stepStart <= 0f) _stepStart = _now;
            if (_now - _stepStart > cap) { 记("  !! 等有弹超时（" + cap + " 秒）弹=" + n + " < " + need); return true; }
            return false;
        }

        static bool _backRequested;
        static float _backDeadline;

        /// <summary>退回主菜单（走游戏自己的 UnloadLevel(false, selfKill=true, restart=false)）。</summary>
        static bool BackToMenu()
        {
            GameManager gm;
            try { gm = Singleton<GameManager>.Instance; } catch { gm = null; }
            if (gm == null) { 记("  !! GameManager 还没建好"); return false; }

            if (!_backRequested)
            {
                if (!SlotLoader.InLevel)
                {
                    记("  → 已在菜单 场景=" + SceneManager.GetActiveScene().name);
                    return true;
                }
                _backRequested = true;
                _backDeadline = _now + 40f;
                SlotLoader.SuppressLevelOver = true;   // 驱动主动退关，不要被记成关卡失败
                记("  → 退出关卡 UnloadLevel(false, selfKill=true, restart=false)");
                gm.UnloadLevel(false, true, false);
                return false;
            }

            if (!SlotLoader.InLevel)
            {
                _backRequested = false;
                SlotLoader.SuppressLevelOver = false;
                记("  → 已回菜单 场景=" + SceneManager.GetActiveScene().name);
                return true;
            }
            if (_now > _backDeadline)
            {
                _backRequested = false;
                记("  !! 回菜单超时（40 秒）当前场景=" + SceneManager.GetActiveScene().name);
                _fail++;
                return true;
            }
            return false;
        }

        static float _loaderIdleAt;

        /// <summary>等跨关卡读档流程走完（退关→载入→还原），再留 1.5 秒让 Destroy 真正生效。</summary>
        static bool WaitSlotRestore()
        {
            if (SlotLoader.Busy)
            {
                if (_loaderIdleAt > 0f) { _loaderIdleAt = 0f; }
                return false;
            }
            if (_loaderIdleAt <= 0f)
            {
                _loaderIdleAt = _now;
                记("  → 跨关卡流程结束，等 1.5 秒让延迟销毁生效 " + Now());
                return false;
            }
            if (_now - _loaderIdleAt < 1.5f) return false;
            _loaderIdleAt = 0f;
            记("  → 还原完成 " + Now());
            return true;
        }

        /// <summary>走窗口那条真实路径存档（打开窗口 → 选中最新一行 → 点"存到此位"的同一个方法）。</summary>
/// <summary>按槽位号选中窗口里那一行（窗口得先开着）。</summary>
        static bool WindowSelect(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : -1;
            bool ok = LevelSaveMod.UI.SlotWindow.SelectSlot(slot);
            记("  [窗选] slot=" + slot + " → " + (ok ? "已选中" : "没找到该行"));
            if (!ok) _fail++;
            return true;
        }

        /// <summary>走窗口自己的读取路径（和点「读取」按钮完全同一条），用来验证版本闸。</summary>
/// <summary>窗口渲染诊断：是否开、根对象在不在层级里、Canvas 排序层、尺寸、行数。</summary>
        static bool WindowState()
        {
            var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
            var sb = new StringBuilder();
            foreach (var c in canvases)
            {
                if (c == null) continue;
                sb.Append(Environment.NewLine + "    canvas " + c.gameObject.name
                    + " order=" + c.sortingOrder + " mode=" + c.renderMode
                    + " activeInHierarchy=" + c.gameObject.activeInHierarchy
                    + " enabled=" + c.enabled
                    + " children=" + c.transform.childCount);
            }
            记("  [窗口状态] IsOpen=" + LevelSaveMod.UI.SlotWindow.IsOpen + " canvas数=" + canvases.Length + sb);
            return true;
        }

        static bool WindowRead(JObject st)
        {
            var r = LevelSaveMod.UI.SlotWindow.ReadSelected();
            记("  [窗读] 结果=" + r);
            if (r == LevelSaveMod.UI.SlotWindow.ReadResult.None
                || r == LevelSaveMod.UI.SlotWindow.ReadResult.Failed) _fail++;
            return true;
        }

        /// <summary>改某个槽位 meta.json 里的 GameVersion，用来模拟"别的版本存的档"。</summary>
        static bool PatchMetaVersion(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : -1;
            if (slot < 0) { 记("  !! 改版本 需要「槽位」"); _fail++; return true; }
            string ver = S(st, "版本");
            if (string.IsNullOrEmpty(ver)) ver = "0.0.1-fake";
            var p = LevelSaveMod.Core.SaveSlot.MetaPath(slot);
            if (!File.Exists(p)) { 记("  !! 改版本 没有 meta: " + p); _fail++; return true; }
            try
            {
                var jo = JObject.Parse(File.ReadAllText(p));
                string old = jo["GameVersion"] == null ? "" : jo["GameVersion"].ToString();
                jo["GameVersion"] = ver;
                File.WriteAllText(p, jo.ToString(), new UTF8Encoding(false));
                记("  [改版本] slot=" + slot + " " + old + " → " + ver);
            }
            catch (Exception ex) { 记("  !! 改版本失败：" + ex.Message); _fail++; }
            return true;
        }

        static bool RowWidths()
        {
            var lines = LevelSaveMod.UI.SlotWindow.RowWidthReport();
            if (lines == null || lines.Count == 0) { 记("  [行宽] 窗口未打开或没有行"); return true; }
            foreach (var l in lines) 记("  [行宽] " + l);
            return true;
        }

        static bool WindowSave()
        {
            LevelSaveMod.UI.SlotWindow.OpenIfClosed();
            bool ok = LevelSaveMod.UI.SlotWindow.SaveSelected();
            if (ok) { _pass++; 记("  [PASS] 窗口存档（选中行） " + Now()); }
            else { _fail++; 记("  [FAIL] 窗口存档 " + Now()); }
            return true;
        }

        /// <summary>把当前画面存成 PNG（自测用：验证窗口有没有真的画出来、字有没有豆腐块）。</summary>
        static bool ShotToFile(JObject st)
        {
            string path = S(st, "路径");
            if (string.IsNullOrEmpty(path)) path = @"slotwin.png";
            Texture2D tex = null;
            try
            {
                tex = ScreenCapture.CaptureScreenshotAsTexture();
                if (tex == null) { _fail++; 记("  [FAIL] 截图失败：ScreenCapture 返回 null"); return true; }
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, tex.EncodeToPNG());
                _pass++;
                记("  [PASS] 截图 " + path + " " + tex.width + "x" + tex.height);
            }
            catch (System.Exception e)
            {
                _fail++;
                记("  [FAIL] 截图异常: " + e.Message);
            }
            finally { if (tex != null) UnityEngine.Object.Destroy(tex); }
            return true;
        }

        /// <summary>
        /// 把能弄到手的关卡组全列出来：内存里已加载的、Resources 里的、以及选关界面按钮上挂着的。
        /// 目的：确认除了 debug 关之外还有哪些真关卡可以用来测存档。
        /// </summary>
        /// <summary>
        /// 开关游戏的"无敌"（GameManager.wudi）。真关卡里等 25 秒不留神就关卡失败，
        /// 存档必然被"只在关卡内可存"挡掉——所以要长时间观察塔/敌状态时先开它。
        /// </summary>
        static bool GodMode(JObject st)
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null) return false;
            bool on = st == null || st["开"] == null || (bool)st["开"];
            gm.wudi = on;
            记("  → 无敌=" + gm.wudi);
            return true;
        }

        /// <summary>把倍速设成指定值（走游戏自己的按钮，时间缩放和 UI 一起对）。</summary>
        /// <summary>
        /// 用游戏自己的暂停入口把时间停住：UIManager.timeScaleController.OnClickButton(0)。
        /// 直接写 Time.timeScale=0 会被 TimeScaleController 每帧刷回去（实测写了 0、下一帧又是 1）。
        /// </summary>
        static bool PauseNow(JObject st)
        {
            int wants = I(st, "档", 0);
            var ctrls = UnityEngine.Object.FindObjectsOfType<TimeScaleController>();
            记("  → 暂停：找到 TimeScaleController " + ctrls.Length + " 个");
            foreach (var c in ctrls)
            {
                var m = c.GetType().GetMethod("OnClickButton", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (m == null) continue;
                try { m.Invoke(c, new object[] { wants }); } catch (System.Exception e) { 记("  !! 暂停调用失败 " + e.GetType().Name + " " + e.Message); }
            }
            Time.timeScale = wants <= 0 ? 0f : wants;
            记("  → 暂停后 timeScale=" + Time.timeScale.ToString("0.##") + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##"));
            return true;
        }

        static string PanelFlag(string typeName, string fieldName)
        {
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb == null || mb.GetType().Name != typeName) continue;
                var f = mb.GetType().GetField(fieldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (f == null) return "?";
                try { return ((bool)f.GetValue(mb)).ToString(); } catch { return "?"; }
            }
            return "-";
        }

        static bool SetSpeed(JObject st)
        {
            float want = st["值"] != null ? (float)st["值"] : 1f;
            // 【实测】直接写 Time.timeScale=0 会被 TimeScaleController 每帧刷回 1（日志「倍速设为 x0，实际 timeScale=1」）。
            // 所以 0 档走游戏自己的暂停入口。
            if (want <= 0f)
            {
                var cc = UnityEngine.Object.FindObjectsOfType<TimeScaleController>();
                foreach (var c in cc)
                {
                    var m = c.GetType().GetMethod("OnClickButton", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (m == null) continue;
                    try { m.Invoke(c, new object[] { 0 }); } catch { }
                }
                Time.timeScale = 0f;
                记("  → 倍速设为 x0（走 OnClickButton(0)），实际 timeScale=" + Time.timeScale.ToString("0.##")
                   + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##"));
                return true;
            }
            SpeedKeeper.Apply(want);
            记("  → 倍速设为 x" + want.ToString("0.##") + "，实际 timeScale=" + Time.timeScale.ToString("0.##")
               + " 按钮档=" + SpeedKeeper.Chosen().ToString("0.##"));
            return true;
        }

        static bool ListLevelGroups()
        {
            var seen = new HashSet<string>();
            var loaded = Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>();
            记("  [关卡组] 内存已加载=" + loaded.Length);
            for (int i = 0; i < loaded.Length; i++) DumpGroup(loaded[i], seen, "已加载");

            var fromRes = Resources.LoadAll<LevelDataGroup_SO>("");
            记("  [关卡组] Resources.LoadAll=" + fromRes.Length);
            for (int i = 0; i < fromRes.Length; i++) DumpGroup(fromRes[i], seen, "Resources");

            var btns = Resources.FindObjectsOfTypeAll<LevelSelectButton>();
            记("  [关卡组] 选关按钮=" + btns.Length);
            for (int i = 0; i < btns.Length; i++)
                if (btns[i] != null && btns[i].LevelDatas != null) DumpGroup(btns[i].LevelDatas, seen, "按钮");
            return true;
        }

        static string GroupNames()
        {
            var sb = new StringBuilder();
            foreach (var g in Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>())
            {
                if (g == null) continue;
                sb.Append(sb.Length > 0 ? "; " : "");
                sb.Append(string.IsNullOrEmpty(g.name) ? "<无名:" + g.levelNameText + ">" : g.name);
                sb.Append("(").Append(g.levelDatas == null ? 0 : g.levelDatas.Length).Append("关)");
            }
            return sb.Length == 0 ? "（一个都没有）" : sb.ToString();
        }

        static void DumpGroup(LevelDataGroup_SO g, HashSet<string> seen, string src)
        {
            if (g == null) return;
            // 去重按实例而不是资源名：mod 造出来的关卡组资源名全是空的，
            // 按名字去重会把 60 多个关卡组挤成一行（实测过，只列出 1 个）。
            if (!seen.Add(g.GetInstanceID().ToString())) return;
            int n = g.levelDatas == null ? 0 : g.levelDatas.Length;
            记("    · " + g.name + "  章节=" + g.levelChapterNameText + "  序号=" + g.levelIndexNameText
                + "  名=" + g.levelNameText + "  类型=" + g.levelType + "  关数=" + n + "  [" + src + "]");
            if (g.levelDatas == null) return;
            for (int i = 0; i < n && i < 6; i++)
            {
                var ld = g.levelDatas[i];
                if (ld == null) { 记("        #" + i + " null"); continue; }
                记("        #" + i + " " + ld.name + "  BOSS=" + ld.bossLevel + "  模式=" + ld.levelGameMode
                    + "  天数=" + ld.TotalDay + "  刷怪组=" + (ld.enemySpawnDataList == null ? 0 : ld.enemySpawnDataList.Count)
                    + "  预制体=" + (ld.levelPrefab == null ? "null" : ld.levelPrefab.name));
            }
        }


        /// <summary>
        /// 模板自检：证明"稳定键 / 形状 / 骨架"三级真的能产出物体，而不只是"编译通过"。
        ///  ① 场上第一座塔：打印模板键的各段（章节/关卡/asset/类型/语义）
        ///  ② 原样重建：应命中稳定键（或形状）
        ///  ③ 把语义段与名字段改坏 —— 模拟"存档来自一个当前没装的 mod"，应命中形状或骨架
        ///  ④ 全局统计：工厂/稳定键/形状/骨架/缺
        /// </summary>

        /// <summary>
        /// 把场上所有塔**立即**删掉（DestroyImmediate，跳过太阳塔与快照模板）。
        /// 用途：制造"对象真的已经不存在"的状态，用来验证读档时不是靠"克隆还没被销毁的旧塔"过关。
        /// 普通的读档里 ClearAll 用的是延迟 Destroy（同一帧内旧塔还活着），
        /// 所以只有先删干净，才能证明「快照当模板」这条路径真的在工作。
        /// </summary>
        static bool DeleteAllTowers()
        {
            int n = 0;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null || t is SunTower) continue;
                if (HierarchyBuilder.IsTemplate(t)) continue;
                try { UnityEngine.Object.DestroyImmediate(t.gameObject); n++; } catch { }
            }
            记("  → 已立即删除塔 " + n + " 座（残留=" + UnityEngine.Object.FindObjectsOfType<Tower>().Length + "）");
            return true;
        }

        static bool TemplateSelfCheck()
        {
            Tower t = null;
            foreach (var x in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (x == null || x is SunTower) continue;
                t = x;
                break;
            }
            if (t == null) { 记("  [模板自检] 场上除太阳塔外没有塔，先造一座再自检"); return false; }

            var sem = t.TowerData != null ? t.TowerData.towerName : null;
            var spec = TemplateRegistry.Capture(t.gameObject, sem);
            记("  [模板自检] 实例=" + t.gameObject.name + " 组件数=" + spec.Components.Count + " 子物体=" + spec.ChildCount);
            记("  [模板自检] 键=" + spec.Key);
            记("  [模板自检] 章节=" + StableId.Chapter() + " 关卡=" + StableId.Level()
                + " asset=" + StableId.AssetOf(t.gameObject)
                + " 类型=" + StableId.TypeKey(t.gameObject.GetType())
                + " 语义=" + StableId.SemanticOf(t.gameObject));

            var r1 = TemplateRegistry.Rebuild(spec, out var how1);
            记("  [模板自检] 原样重建=" + (r1 != null ? "成功" : "失败") + " 途径=" + (how1 ?? "-")
                + (r1 != null ? " 命中=" + r1.name + " 是场景实例=" + r1.scene.IsValid() : ""));

            var broken = new TemplateSpec
            {
                Key = "core" + StableId.Sep + StableId.TypeKey(t.gameObject.GetType())
                      + StableId.Sep + "__缺失的语义__" + StableId.Sep + "__缺失的名字__",
                RootName = spec.RootName,
                ChildCount = spec.ChildCount,
                Components = spec.Components,
            };
            var r2 = TemplateRegistry.Rebuild(broken, out var how2);
            记("  [模板自检] 破坏键重建=" + (r2 != null ? "成功" : "失败") + " 途径=" + (how2 ?? "-")
                + (r2 != null ? " 命中=" + r2.name : ""));
            // 只有骨架是自己造的，才允许销毁；形状命中指向的是真资产，绝不能删
            if (r2 != null && how2 == "skeleton") { try { UnityEngine.Object.DestroyImmediate(r2); } catch { } }   // 必须立即销毁：Destroy 延迟到帧末，会污染同一帧的存档

            // ③ 形状级：把骨架关掉、换一个没被 miss 缓存的假键，看"只按组件形状"能不能命中
            var broken2 = new TemplateSpec
            {
                Key = "core" + StableId.Sep + StableId.TypeKey(t.gameObject.GetType())
                      + StableId.Sep + "__形状测试语义__" + StableId.Sep + "__形状测试名字__",
                RootName = spec.RootName,
                ChildCount = spec.ChildCount,
                Components = spec.Components,
            };
            bool oldSk = TemplateRegistry.SkeletonFallback;
            TemplateRegistry.SkeletonFallback = false;
            var r3 = TemplateRegistry.Rebuild(broken2, out var how3);
            TemplateRegistry.SkeletonFallback = oldSk;
            记("  [模板自检] 形状级(关骨架)=" + (r3 != null ? "成功" : "失败") + " 途径=" + (how3 ?? "-")
                + (r3 != null ? " 命中=" + r3.name + " ← 形状只认组件集合，不保证是同一座塔同名" : ""));


            记("  [模板自检] " + TemplateRegistry.Diag() + "  " + StableId.Diag());
            return r1 != null;
        }

        static bool ReportLevelIdentity()
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm?.currentLevelDataGroup == null)
            {
                记("  [关卡标识] 不在关卡里（组=null）");
                var allMenu = Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>();
                记("  [关卡标识] 已加载关卡组=" + allMenu.Length);
                foreach (var g in allMenu)
                    if (g != null && g.levelDatas != null) 记("    · " + g.name + "  关数=" + g.levelDatas.Length + "  显示名=" + g.levelNameText + "  章节=" + g.levelChapterNameText);
                var btns = Resources.FindObjectsOfTypeAll<LevelSelectButton>();
                记("  [关卡标识] 选关按钮=" + btns.Length);
                foreach (var b in btns)
                    if (b != null && b.LevelDatas != null) 记("    · 按钮 " + b.LevelDatas.name);
                return true;
            }
            int idx = SnapshotCapture.CurrentLevelIndex(gm);
            记("  [关卡标识] 组=" + gm.currentLevelDataGroup.name + " 索引=" + idx
                + " 关数据=" + (gm.currentLevelData != null ? gm.currentLevelData.name : "null")
                + " 显示名=" + gm.currentLevelDataGroup.levelNameText
                + " 章节=" + gm.currentLevelDataGroup.levelChapterNameText
                + " 组内关数=" + (gm.currentLevelDataGroup.levelDatas != null ? gm.currentLevelDataGroup.levelDatas.Length : 0));
            记("  [关卡标识] 存档根=" + SaveSlot.Root);
            return true;
        }

        static bool ListSlots()
        {
            记("  [列位] 根=" + SaveSlot.Root);
            int n = 0;
            for (int i = 0; i < 10; i++)
            {
                if (!SaveSlot.Exists(i)) continue;
                var m = SaveSlot.ReadMeta(i);
                if (m == null) { 记("    slot " + i + " 存在但 meta 读不出"); continue; }
                n++;
                记("    slot " + i + "  " + m.Key + "  " + m.Describe() + "  压缩=" + m.Bytes + "B 缩略图=" + m.HasThumb + (m.IsLegacy ? " [旧格式]" : ""));
            }
            记("  [列位] 共 " + n + " 个存档");
            return true;
        }

        static bool DeleteSlot(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : 0;
            bool ok = SaveSlot.Delete(slot);
            if (!ok) { _fail++; 记("  [FAIL] 删位 slot=" + slot); return true; }
            _pass++;
            记("  [PASS] 删位 slot=" + slot + " 现在存在=" + SaveSlot.Exists(slot));
            return true;
        }

        static bool DoSave(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : 0;
            bool ok = Hotkey.SaveCore(slot);
            SaveSlot.WaitJobs();      // 写盘在后台线程（见 SaveSlot.Write），测试要等它落地才量字节
            long bytes = 0;
            try { if (File.Exists(SaveSlot.SnapPath(slot))) bytes = new FileInfo(SaveSlot.SnapPath(slot)).Length; } catch { }
            _last["存档字节"] = bytes;
            if (!ok || bytes <= 0) { _fail++; 记("  [FAIL] 存档 槽位=" + slot + " 返回=" + ok + " 字节=" + bytes); return true; }
            _pass++;
            记("  [PASS] 存档 槽位=" + slot + " 字节=" + bytes + " " + Now());
            return true;
        }

        static bool DoLoad(JObject st)
        {
            int slot = st != null && st["槽位"] != null ? (int)st["槽位"] : 0;
            // 界面上的两种启动方式：暂停启动 / 预备启动（等价于勾选后按「进入存档」）
            SlotLoader.OptForcePause = st != null && st["暂停启动"] != null && (bool)st["暂停启动"];
            SlotLoader.OptForcePrepare = st != null && st["预备启动"] != null && (bool)st["预备启动"];
            if (SlotLoader.OptForcePause || SlotLoader.OptForcePrepare)
                记("  → 读档启动方式：" + (SlotLoader.OptForcePrepare ? "预备启动" : "暂停启动"));
            bool ok = Hotkey.LoadCore(slot);
            if (!ok) { _fail++; 记("  [FAIL] 读档 槽位=" + slot + " " + Now()); return true; }
            _pass++;
            记("  [PASS] 读档 槽位=" + slot + " " + Now());
            return true;
        }

        static bool _compareStarted;

        static bool DoCompare()
        {
            if (!_compareStarted)
            {
                _compareStarted = true;
                int tw = Count<Tower>(), en = Count<Enemy>();
                记("  → 比对开始（塔=" + tw + " 敌=" + en + " 分帧执行：还原后等两帧再捕获）");
                SelfTest.StartCompare(tw, en);
                return false;                        // 下一拍再看结果
            }
            if (SelfTest.CompareRunning) return false;
            _compareStarted = false;

            var o = SelfTest.Last;
            if (o == null) { _fail++; 记("  [FAIL] 比对 · 无结论"); return true; }

            _last["序列化差异"] = o.SerDiffs;
            _last["还原差异"] = o.ResDiffs;
            _last["幂等差异"] = o.IdemDiffs;
            _last["塔数"] = o.Towers;
            _last["敌数"] = o.Enemies;
            _last["弹数"] = o.Bullets;
            _last["UI条数"] = o.Ui;
            _last["异常数"] = o.Exceptions;
            _last["存档字节"] = o.Bytes;

            if (o.Verdict == "PASS")
            {
                _pass++;
                记("  [PASS] 比对 序列化差异=" + o.SerDiffs + " 还原差异=" + o.ResDiffs + " 幂等差异=" + o.IdemDiffs
                    + " 塔=" + o.Towers + " 敌=" + o.Enemies + " 弹=" + o.Bullets + " UI=" + o.Ui
                    + " 异常=" + o.Exceptions + " 字节=" + o.Bytes);
            }
            else
            {
                _fail++;
                记("  [FAIL] 比对 · " + string.Join("；", o.Fails.ToArray()));
            }
            return true;
        }

        static bool DoBaseline()
        {
            _baseline["塔数"] = Count<Tower>();
            _baseline["敌数"] = Count<Enemy>();
            _baseline["弹数"] = Count<Bullet>();
            记("  → 记基线：塔数=" + _baseline["塔数"] + " 敌数=" + _baseline["敌数"] + " 弹数=" + _baseline["弹数"]);
            return true;
        }

        static bool DoAssert(JObject st)
        {
            var name = S(st, "名");
            var key = S(st, "取值");
            var raw = S(st, "期望");

            if (key == "场景")
            {
                var actual = SceneManager.GetActiveScene().name;
                bool ok2 = string.Equals(actual, raw, StringComparison.OrdinalIgnoreCase);
                if (ok2) { _pass++; 记("  [PASS] " + name + " · 场景=" + actual + " 期望=" + raw); }
                else { _fail++; 记("  [FAIL] " + name + " · 场景=" + actual + " 期望=" + raw); }
                return true;
            }

            float actualNum;
            if (!TryValue(key, out actualNum)) { _fail++; 记("  [FAIL] " + name + " · 未知取值「" + key + "」"); return true; }

            bool known;
            float expect = ParseExpect(raw, key, out known);
            if (!known) { _fail++; 记("  [FAIL] " + name + " · 期望无法解析「" + raw + "」"); return true; }

            bool pass = Math.Abs(actualNum - expect) <= 1e-4f * Math.Max(1f, Math.Abs(expect));
            if (pass) { _pass++; 记("  [PASS] " + name + " · " + key + "=" + actualNum + " 期望=" + raw); }
            else { _fail++; 记("  [FAIL] " + name + " · " + key + "=" + actualNum + " 期望=" + raw + "(" + expect + ")"); }
            return true;
        }

        static bool TryValue(string key, out float v)
        {
            switch (key)
            {
                case "塔数":     v = Count<Tower>(); return true;
                case "敌数":     v = Count<Enemy>(); return true;
                case "弹数":     v = Count<Bullet>(); return true;
                case "帧":       v = Time.frameCount; return true;
                case "timeScale":v = Time.timeScale; return true;
                case "关卡状态":
                {
                    var ls = Singleton<LevelStateManager>.Instance;
                    v = ls == null ? -1f : (int)ls.CurrentLevelState; return true;
                }
                case "存档字节":
                {
                    int slot = 0;
                    long n = 0;
                    try { if (File.Exists(SnapshotIO.SlotPath(slot))) n = new FileInfo(SnapshotIO.SlotPath(slot)).Length; } catch { }
                    v = n; return true;
                }
            }
            if (_last.TryGetValue(key, out v)) return true;
            v = 0f;
            return false;
        }

        static float ParseExpect(string raw, string key, out bool known)
        {
            known = true;
            if (string.IsNullOrEmpty(raw)) { known = false; return 0f; }
            var s = raw.Trim();

            if (s.StartsWith("基线"))
            {
                float b;
                if (!_baseline.TryGetValue(key, out b)) { known = false; return 0f; }
                var tail = s.Substring(2);
                if (tail.Length == 0) return b;
                float delta;
                if (!float.TryParse(tail, out delta)) { known = false; return 0f; }
                return b + delta;
            }

            float val;
            if (float.TryParse(s, out val)) return val;
            known = false;
            return 0f;
        }

        // ---------------- 收尾 ----------------

        static void Finish(string why)
        {
            if (_finished) return;
            _finished = true;
            _finishWhy = why;
            记("== 断言 通过 " + _pass + " / 失败 " + _fail + " ==");
            记("== 结束(" + why + ") · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==");
            try { File.AppendAllText(RecordPath, _rec.ToString(), new UTF8Encoding(false)); }
            catch (Exception e) { ModLog.E("[驱动] 记录写盘失败 " + e.Message); }
            try
            {
                if (File.Exists(FlagPath)) File.Move(FlagPath, FlagPath + ".done_" + DateTime.Now.ToString("HHmmss"));
            }
            catch (Exception e) { ModLog.E("[驱动] 脚本改名失败 " + e.Message); }
            if (_holdAfterDone) { ModLog.I("[驱动] 保活：不退出，现场保留"); return; }
            try { Application.Quit(); } catch { }
        }
    }
}
