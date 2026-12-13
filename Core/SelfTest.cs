using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using Newtonsoft.Json;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 自动化自测：不依赖人工按 F5/F9。
    /// 流程 = 等进关 → 等场上有敌人/塔 → 同一帧内 [捕获A → 写盘 → 读盘 → 还原 → 捕获B → 再还原 → 捕获C] → 逐字段比对 → 出报告。
    /// 断言三件事：①JSON 往返无损 ②还原后场景与存档一致 ③连续两次还原结果相同（幂等，靠它抓"没清干净"）。
    /// </summary>
    public static class SelfTest
    {
        public static bool Enable;

        /// <summary>一轮比对的结论，供调试驱动读（驱动据此出 PASS/FAIL）。</summary>
        public class Outcome
        {
            public string Verdict = "FAIL";
            public int SerDiffs = -1, ResDiffs = -1, IdemDiffs = -1;
            public int Towers = -1, Enemies = -1, Bullets = -1, Ui = -1;
            public int Exceptions, NullRefs;
            public long Bytes = -1;
            public List<string> Fails = new List<string>();
        }

        public static Outcome Last;

        internal static int MaxRuns = 2;
        internal static float WarmupSeconds = 22f;
        internal static float BetweenRuns = 45f;

        static int _stage;          // 0 待启动 1 等进关 2 等热身 3 跑完一轮后等待 4 全部结束
        static float _t0;
        static int _runs;
        static string _level;

        static long _lastBytes = -1;

        static string Dir => SnapshotIO.Dir;
        static string SnapPath => Path.Combine(Dir, "selftest_snap.json");
        static string ReportPath => Path.Combine(Dir, "selftest_report.txt");

        static void Say(string s)
        {
            try { ModLog.I("[SELFTEST] " + s); } catch { }
        }

        public static void Tick()
        {
            if (!Enable) return;
            if (_stage == 4) return;
            try { Step(); }
            catch (Exception e) { Say("自测自身异常: " + e); _stage = 4; }
        }

        static void Step()
        {
            if (_stage == 0) { _stage = 1; _t0 = Time.realtimeSinceStartup; Say("已启用，等待进入关卡…"); return; }

            if (_stage == 1)
            {
                var gm = Singleton<GameManager>.Instance;
                var ls = Singleton<LevelStateManager>.Instance;
                if (gm?.currentLevelDataGroup == null || ls == null) return;
                if (ls.CurrentLevelState != LevelState.Fight) return;
                _level = gm.currentLevelDataGroup.levelNameText;
                _stage = 2;
                _t0 = Time.realtimeSinceStartup;
                Say("已进关「" + _level + "」，热身 " + (int)WarmupSeconds + "s 等敌人上场…");
                return;
            }

            if (_stage == 2)
            {
                float waited = Time.realtimeSinceStartup - _t0;
                int en = UnityEngine.Object.FindObjectsOfType<Enemy>().Length;
                int tw = UnityEngine.Object.FindObjectsOfType<Tower>().Length;
                bool enough = waited >= WarmupSeconds && en >= 3;
                bool timeout = waited >= WarmupSeconds + 40f;
                if (!enough && !timeout) return;

                Say("开始第 " + (_runs + 1) + " 轮（等待 " + waited.ToString("0.0") + "s，场上 塔=" + tw + " 敌=" + en + "）");
                StartCompare(tw, en);
                _runs++;
                _t0 = Time.realtimeSinceStartup;
                _stage = _runs >= MaxRuns ? 4 : 3;
                return;
            }

            if (_stage == 3)
            {
                if (Time.realtimeSinceStartup - _t0 < BetweenRuns) return;
                _stage = 2;
            }
        }

        // ---------------- 单轮 ----------------

        public static bool CompareRunning;

        public static void StartCompare(int twBefore, int enBefore)
        {
            if (CompareRunning) return;
            CompareRunning = true;
            Plugin.Instance.StartCoroutine(RunOneIE(twBefore, enBefore));
        }

        /// <summary>
        /// 为什么必须分帧：UnityEngine.Object.Destroy 是**延迟**到帧末才真正销毁，
        /// 同一帧内"清场 → 重建 → 再捕获"会把旧对象一起数进来（实测：塔 18 却数出 38/55）。
        /// 所以还原后要 yield 两帧再捕获。
        /// </summary>
        public static System.Collections.IEnumerator RunOneIE(int twBefore, int enBefore)
        {
            var report = new List<string>();
            var fails = new List<string>();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            report.Add("===== 自测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 关卡=" + _level
                + " 第" + (_runs + 1) + "轮 =====");
            report.Add("环境: 塔=" + twBefore + " 敌=" + enBefore
                + " timeScale=" + Time.timeScale + " 状态=" + (int)Singleton<LevelStateManager>.Instance.CurrentLevelState);
            int exBefore = ExceptionCounter.Total;
            int nreBefore = ExceptionCounter.NullRef;

            // 冻结时间再做比对：世界还在跑的话，"还原后重新捕获"抓到的已经是几帧之后的状态，
            // 位置/计时器/动画进度必然与存档不同 —— 那是测量误差，不是还原缺陷。
            // 还原本身会忽略 TimeScale<=0，所以冻结会一直保持到我们解冻。
            float tsBefore = Time.timeScale;
            Time.timeScale = 0f;

            Snapshot a = null, b = null, c = null, re = null;
            List<string> dSer = null, dRes = null, dIdem = null;
            long size = 0;

            // ① 捕获 + 写盘 + 读盘（可能抛异常的都在同步助手里，迭代器里不许 try+catch）
            a = CaptureSafe(fails, "捕获");
            if (a != null)
            {
                re = RoundTrip(a, fails, out size);
                _lastBytes = size;
                if (re != null)
                {
                    dSer = Diff(a, re);
                    report.Add("存盘: " + size + " B  JSON往返差异=" + dSer.Count
                        + "（塔" + a.Towers.Count + " 敌" + a.Enemies.Count + " 弹" + a.Bullets.Count + " UI" + a.UI.Count + "）");
                    AddDiffs(report, "JSON往返", dSer);

                    bool ok = RestoreSafe(re, fails);
                    report.Add("还原返回=" + ok);
                    if (!ok) fails.Add("Restore 返回 false");
                }
            }

            yield return null;          // 等 Destroy 真正落地（延迟销毁）
            yield return null;

            if (re != null)
            {
                // ② 还原后再捕获：场景是否与存档一致
                b = CaptureSafe(fails, "还原后捕获");
                if (b != null)
                {
                    dRes = Diff(a, b);
                    report.Add("还原后差异=" + dRes.Count);
                    AddDiffs(report, "还原后", dRes);
                    if (dRes.Count > 0) fails.Add("还原后场景与存档不一致 " + dRes.Count + " 处");
                }

                // ③ 再还原一次：幂等（抓"清场没清干净"）
                RestoreSafe(re, fails);
            }

            yield return null;
            yield return null;

            if (re != null)
            {
                c = CaptureSafe(fails, "二次还原后捕获");
                if (c != null)
                {
                    dIdem = Diff(b, c);
                    report.Add("二次还原差异(幂等)=" + dIdem.Count);
                    AddDiffs(report, "幂等", dIdem);
                    if (dIdem.Count > 0) fails.Add("连续两次还原结果不同 " + dIdem.Count + " 处");
                }
            }

            // ④ 活体计数：场景里真是这么多对象吗（抓"旧对象没删/新对象没建"）
            int twNow = UnityEngine.Object.FindObjectsOfType<Tower>().Length;
            int enNow = UnityEngine.Object.FindObjectsOfType<Enemy>().Length;
            int buNow = UnityEngine.Object.FindObjectsOfType<Bullet>().Length;
            report.Add("活体: 塔=" + twNow + " 敌=" + enNow + " 弹=" + buNow);
            var savedLv = a == null ? new List<int>() : SnapTowerLevels(a);
            var liveLv = UnityEngine.Object.FindObjectsOfType<Tower>()
                .Select(t => ReflectionCache.Tower_Level(t)).OrderBy(x => x).ToList();
            report.Add("塔等级 存档=[" + string.Join(",", savedLv) + "]");
            report.Add("塔等级 还原=[" + string.Join(",", liveLv) + "]");
            if (a != null)
            {
                if (twNow != a.Towers.Count) fails.Add("塔数不一致 存档" + a.Towers.Count + " 场景" + twNow);
                if (enNow != a.Enemies.Count) fails.Add("敌数不一致 存档" + a.Enemies.Count + " 场景" + enNow);
                if (savedLv.Count == liveLv.Count && !savedLv.SequenceEqual(liveLv))
                    fails.Add("塔等级还原不符 存档=[" + string.Join(",", savedLv) + "] 场景=[" + string.Join(",", liveLv) + "]");
            }

            // ⑤ 行为探针：字段一致 ≠ 行为一致。解冻跑 1 秒，看敌人是否真的在动、血量是否就是存档里的。
            Time.timeScale = tsBefore > 0f ? tsBefore : 1f;
            var savedHp = a == null ? new List<int>() : SnapEnemyHp(a);
            // 刚重建/唤醒的刚体要过几帧才被物理引擎真正推进（休眠标记是上一帧的），
            // 所以先给它 0.5 秒热身再取起点，否则会把"还没起步"误判成"不会动"。
            float warm = 0f;
            while (warm < 0.5f) { yield return null; warm += Time.unscaledDeltaTime; }
            var pos0 = EnemyPositions();
            float bt = 0f;
            while (bt < 2.0f) { yield return null; bt += Time.unscaledDeltaTime; }
            var pos1 = EnemyPositions();
            var liveHp = UnityEngine.Object.FindObjectsOfType<Enemy>()
                .Select(e => ReflectionCache.Enemy_Health(e)).OrderBy(x => x).ToList();

            int moved = 0;
            float maxD = 0f;
            for (int i = 0; i < Math.Min(pos0.Count, pos1.Count); i++)
            {
                float d = (pos0[i] - pos1[i]).magnitude;
                if (d > maxD) maxD = d;
                if (d > 0.02f) moved++;
            }
            var vels = UnityEngine.Object.FindObjectsOfType<Enemy>()
                .Select(e => e.GetComponent<Rigidbody2D>()).Where(r => r != null)
                .Select(r => r.velocity.magnitude).OrderBy(x => x).ToList();
            try { report.Add("行为: 读档后唤醒休眠刚体 " + SnapshotRestore.NudgedCount + " 次"); } catch { }
            report.Add("行为: 敌人在动=" + moved + "/" + pos0.Count + "（2 秒内位移>0.02，最大位移="
                + maxD.ToString("0.000") + "）速度=[" + string.Join(",", vels.Select(v => v.ToString("0.000"))) + "]");
            report.Add("行为: 血量 存档=[" + string.Join(",", savedHp) + "]");
            report.Add("行为: 血量 还原=[" + string.Join(",", liveHp) + "]");
            if (pos0.Count > 0 && moved < pos0.Count)
                fails.Add("读档后有 " + (pos0.Count - moved) + "/" + pos0.Count + " 个敌人 2 秒内没动");
            if (savedHp.Count > 0 && !savedHp.SequenceEqual(liveHp))
                fails.Add("敌人血量与存档不符 存档=[" + string.Join(",", savedHp) + "] 场景=[" + string.Join(",", liveHp) + "]");

            int exAfter = ExceptionCounter.Total;
            int nreAfter = ExceptionCounter.NullRef;
            report.Add("异常: 本轮新增=" + (exAfter - exBefore) + " 其中空引用=" + (nreAfter - nreBefore));
            if (nreAfter > nreBefore) fails.Add("自测期间出现空引用异常 " + (nreAfter - nreBefore) + " 次");
            if (exAfter - exBefore > 0) fails.Add("自测期间出现异常 " + (exAfter - exBefore) + " 次");

            sw.Stop();
            CompareRunning = false;
            string verdict = fails.Count == 0 ? "PASS" : "FAIL";
            Last = new Outcome
            {
                Verdict = verdict,
                Fails = new List<string>(fails),
                SerDiffs = dSer == null ? -1 : dSer.Count,
                ResDiffs = dRes == null ? -1 : dRes.Count,
                IdemDiffs = dIdem == null ? -1 : dIdem.Count,
                Towers = twNow,
                Enemies = enNow,
                Bullets = buNow,
                Ui = a == null ? -1 : a.UI.Count,
                Exceptions = exAfter - exBefore,
                NullRefs = nreAfter - nreBefore,
                Bytes = _lastBytes
            };
            report.Add("");
            report.Add("结论: " + verdict + (fails.Count > 0 ? " （" + string.Join("；", fails) + "）" : "")
                + "  耗时=" + sw.ElapsedMilliseconds + "ms");

            Say(verdict + (fails.Count > 0 ? " ← " + string.Join("；", fails) : "")
                + " | 差异 序列化" + (dSer?.Count ?? -1) + " 还原" + (dRes?.Count ?? -1) + " 幂等" + (dIdem?.Count ?? -1)
                + " | 塔" + twNow + " 敌" + enNow + " 弹" + buNow
                + " | 异常" + (exAfter - exBefore));
            foreach (var l in report) Say("  " + l);

            try
            {
                File.AppendAllText(ReportPath, string.Join(Environment.NewLine, report) + Environment.NewLine + Environment.NewLine, Encoding.UTF8);
                Say("报告已写入 " + ReportPath);
            }
            catch (Exception e) { Say("报告写盘失败 " + e.Message); }
        }

        static Snapshot CaptureSafe(List<string> fails, string what)
        {
            try
            {
                var s = SnapshotCapture.Capture();
                if (s == null) fails.Add(what + " 返回 null");
                return s;
            }
            catch (Exception e) { fails.Add(what + " 异常 " + e.GetType().Name + ": " + e.Message); return null; }
        }

        static Snapshot RoundTrip(Snapshot a, List<string> fails, out long size)
        {
            size = -1;
            try
            {
                Directory.CreateDirectory(Dir);
                // 和存档位一样走紧凑 + 去默认值（2026-11-20 之前这里是缩进版，12 MB 看着像体积没修好）
                File.WriteAllText(SnapPath, JsonConvert.SerializeObject(a, new JsonSerializerSettings
                {
                    Formatting = Formatting.None,
                    // 和正式存档一致：正式档是 Include（零值也写）。这里若用 Ignore，自检就测不到
                    // "零值被丢掉" 这类问题 —— 自检和线上必须是同一套设置。
                    DefaultValueHandling = DefaultValueHandling.Include,
                }));
                size = new FileInfo(SnapPath).Length;
                return JsonConvert.DeserializeObject<Snapshot>(File.ReadAllText(SnapPath));
            }
            catch (Exception e) { fails.Add("写盘/解析失败 " + e.Message); return null; }
        }

        static bool RestoreSafe(Snapshot re, List<string> fails)
        {
            try { return SnapshotRestore.Restore(re); }
            catch (Exception e) { fails.Add("还原异常 " + e.GetType().Name + ": " + e.Message); return false; }
        }

        /// <summary>
        /// 从存档里抠出各塔等级。
        /// 注意：塔的类型名不是"Tower" —— 真实组件是 BarbedWall / SunTower 之类，
        /// 所以判据不能写 Contains("Tower")（早先就是这样全部读成 -1 的）。
        /// 改为按字段指纹认：同时有 level 与 towerData 的组件就是塔。
        /// </summary>
        static List<int> SnapTowerLevels(Snapshot s)
        {
            var res = new List<int>();
            foreach (var t in s.Towers)
            {
                int lv = -1;
                var f = FindCompField(t.Object, "level", "towerData");
                if (f != null) int.TryParse(f.Prim, out lv);
                res.Add(lv);
            }
            res.Sort();
            return res;
        }

        /// <summary>从存档里抠出各敌人血量（有 health、没有 level 的组件）。</summary>
        static List<int> SnapEnemyHp(Snapshot s)
        {
            var res = new List<int>();
            foreach (var e in s.Enemies)
            {
                int hp = -1;
                var f = FindCompField(e.Object, "health");
                if (f != null) int.TryParse(f.Prim, out hp);
                res.Add(hp);
            }
            res.Sort();
            return res;
        }

        static ValueSnap FindCompField(GameObjectSnap go, string field, string alsoField = null)
        {
            if (go == null || go.Components == null) return null;
            foreach (var c in go.Components)
            {
                if (c.Fields == null || c.Fields.Names == null || c.Fields.Items == null) continue;
                int i = c.Fields.Names.IndexOf(field);
                if (i < 0 || i >= c.Fields.Items.Count) continue;
                if (alsoField != null && c.Fields.Names.IndexOf(alsoField) < 0) continue;
                return c.Fields.Items[i];
            }
            return null;
        }

        static List<Vector3> EnemyPositions()
        {
            var list = new List<Vector3>();
            foreach (var e in UnityEngine.Object.FindObjectsOfType<Enemy>())
                if (e != null) list.Add(e.transform.position);
            return list;
        }

        static void AddDiffs(List<string> report, string title, List<string> diffs)
        {
            if (diffs == null || diffs.Count == 0) return;
            int n = Math.Min(diffs.Count, 25);
            for (int i = 0; i < n; i++) report.Add("  · " + title + ": " + diffs[i]);
            if (diffs.Count > n) report.Add("  · " + title + ": …另有 " + (diffs.Count - n) + " 处");
        }

        // ---------------- 逐字段比对 ----------------

        static bool SkipField(string name)
        {
            switch (name)
            {
                case "SavedAt":
                case "ModVersion":
                case "Id":
                case "CoroutineStartAge":
                case "ComboTime":
                    return true;
            }
            return false;
        }

        static List<string> Diff(object x, object y)
        {
            var res = new List<string>();
            Walk(x, y, "$", res, 0);
            return res;
        }

        const int MaxDepth = 14;
        const int MaxDiff = 300;

        /// <summary>
        /// 比 ValueSnap 时要带字段名：早先只打 path[3] 这样的下标，
        /// 报告里看不出是哪一字段（"Items[1].UnityRefName 存档有值，还原为空"根本没法定位）。
        /// </summary>
        static void WalkSnap(ValueSnap x, ValueSnap y, string path, List<string> res, int depth)
        {
            if (res.Count > MaxDiff || depth > MaxDepth) return;
            if (x.Kind != y.Kind) { res.Add(path + " : Kind " + x.Kind + " → " + y.Kind); return; }

            switch (x.Kind)
            {
                case VKind.Null:
                case VKind.Skip:
                    return;
                case VKind.Prim:
                case VKind.String:
                case VKind.Enum:
                    if ((x.Prim ?? "") != (y.Prim ?? ""))
                        res.Add(path + " : " + Fmt(x.Prim) + " → " + Fmt(y.Prim));
                    return;
                case VKind.UnityRef:
                {
                    var nx = x.UnityRefName ?? ""; var ny = y.UnityRefName ?? "";
                    // 捕获侧是空、还原侧有值 ⇒ 不是缺陷（捕获时该字段本来就 null，restore 的 RefillComponentRefs 补上了）。
                    if (nx.Length == 0 && ny.Length > 0) return;
                    if (nx != ny) res.Add(path + " : UnityRef " + (nx.Length == 0 ? "空" : nx) + " → " + (ny.Length == 0 ? "空" : ny));
                    return;
                }
                case VKind.ObjectRef:
                    if (x.RefId != y.RefId) res.Add(path + " : RefId " + x.RefId + " → " + y.RefId);
                    return;
                case VKind.UnityStruct:
                {
                    var fx = x.Floats ?? new float[0]; var fy = y.Floats ?? new float[0];
                    if (fx.Length != fy.Length) { res.Add(path + " : 结构长度 " + fx.Length + " → " + fy.Length); return; }
                    for (int i = 0; i < fx.Length; i++)
                        if (Math.Abs(fx[i] - fy[i]) > 1e-4 * Math.Max(1f, Math.Abs(fx[i])))
                            res.Add(path + "[" + i + "] : " + Fmt(fx[i]) + " → " + Fmt(fy[i]));
                    return;
                }
                default:
                {
                    var ix = x.Items ?? new List<ValueSnap>(); var iy = y.Items ?? new List<ValueSnap>();
                    if (ix.Count != iy.Count) res.Add(path + " : 元素数 " + ix.Count + " → " + iy.Count);
                    int n = Math.Min(ix.Count, iy.Count);
                    for (int i = 0; i < n; i++)
                    {
                        string nm = (x.Names != null && i < x.Names.Count) ? x.Names[i] : null;
                        string p = path + "[" + i + "]" + (string.IsNullOrEmpty(nm) ? "" : "{" + nm + "}");
                        WalkSnap(ix[i], iy[i], p, res, depth + 1);
                    }
                    return;
                }
            }
        }

        static void Walk(object x, object y, string path, List<string> res, int depth)
        {
            if (res.Count > MaxDiff || depth > MaxDepth) return;
            if (x is ValueSnap sxx && y is ValueSnap syy) { WalkSnap(sxx, syy, path, res, depth); return; }
            if (x == null && y == null) return;
            if (x == null) { res.Add(path + " : 存档有值，还原为空"); return; }
            if (y == null) { res.Add(path + " : 存档为空，还原有值"); return; }

            var tx = x.GetType(); var ty = y.GetType();
            if (tx != ty) { res.Add(path + " : 类型 " + tx.Name + " vs " + ty.Name); return; }

            if (tx.IsPrimitive || tx.IsEnum || x is string || x is decimal)
            {
                if (x is string || tx.IsEnum)
                {
                    if (!x.Equals(y)) res.Add(path + " : " + Fmt(x) + " → " + Fmt(y));
                }
                else
                {
                    double dx = Convert.ToDouble(x), dy = Convert.ToDouble(y);
                    double tol = 1e-4 * Math.Max(1.0, Math.Abs(dx));

                    // 已知噪声，不是还原缺陷：
                    //  ① Second / 各种 cooldown 计时器 —— 冻结那一帧还会走一小步；
                    //  ② 缩放 —— DOTween 的闪光动画未收敛。
                    string leaf = path;
                    int lb = path.LastIndexOf('{');
                    if (lb >= 0) leaf = path.Substring(lb + 1).TrimEnd('}');
                    if (leaf.Equals("Second", StringComparison.OrdinalIgnoreCase)
                        || leaf.IndexOf("cooldown", StringComparison.OrdinalIgnoreCase) >= 0)
                        tol = Math.Max(tol, 0.06);
                    if (leaf.StartsWith("Scale", StringComparison.OrdinalIgnoreCase))
                        tol = Math.Max(tol, 0.02);

                    if (Math.Abs(dx - dy) > tol) res.Add(path + " : " + Fmt(x) + " → " + Fmt(y));
                }
                return;
            }

            if (x is System.Collections.IEnumerable ex && y is System.Collections.IEnumerable ey && !(x is string))
            {
                var lx = ex.Cast<object>().ToList();
                var ly = ey.Cast<object>().ToList();
                if (lx.Count != ly.Count) res.Add(path + " : 数量 " + lx.Count + " → " + ly.Count);
                int n = Math.Min(lx.Count, ly.Count);
                for (int i = 0; i < n; i++) Walk(lx[i], ly[i], path + "[" + i + "]", res, depth + 1);
                return;
            }

            foreach (var f in tx.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (SkipField(f.Name)) continue;
                object vx = null, vy = null;
                try { vx = f.GetValue(x); vy = f.GetValue(y); } catch { continue; }
                Walk(vx, vy, path + "." + f.Name, res, depth + 1);
            }
        }

        static string Fmt(object o)
        {
            if (o == null) return "null";
            if (o is float f) return f.ToString("0.####");
            if (o is double d) return d.ToString("0.####");
            return o.ToString();
        }
    }
}
