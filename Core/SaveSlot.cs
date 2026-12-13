using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>存档位的元数据（存档列表窗口只读这个文件，不用解压整份快照）。</summary>
    [Serializable]
    public class SlotMeta
    {
        public const int CurrentSchema = 1;

        public int SchemaVersion = CurrentSchema;
        public string ModVersion;
        public string SavedAt;          // 本地时间，显示用
        public string SavedAtUtc;       // ISO8601 UTC，排序用
        public string LevelGroup;       // LevelDataGroup_SO.name
        public int LevelIndex = -1;
        public string LevelDataKey;
        /// <summary>这一关需要的地图 mod 文件名（.mapmod）；原版关卡为空。</summary>
        public string MapMod;
        /// <summary>存档那一刻插件目录里的 mod 文件名单（用来算"哪些 mod 不见了"）。</summary>
        public System.Collections.Generic.List<string> Plugins;
        public string LevelName;        // levelNameText（已按语言本地化）
        public string ChapterName;
        public int Day;
        public float Second;
        public int Money;
        public int Rock;
        public int TowerCount;
        public int EnemyCount;
        public string GameVersion;
        public bool HasThumb;

        /// <summary>显示名：列表里给玩家看的那一行，可被玩家改名。与存档位编号（标识符）彻底分离。</summary>
        public string Name;
        /// <summary>true = 玩家自己起的名字，之后存档不再覆盖它。</summary>
        public bool CustomName;
        /// <summary>关卡编号，如 W1-3 / W1-3A（章节-序号[+挑战字母]）。</summary>
        public string LevelNo;
        /// <summary>关卡翻译名（按游戏当前语言）。</summary>
        public string LevelTitle;
        /// <summary>难度（Difficulty 枚举的整数值，-1=None）。</summary>
        public int Difficulty = -1;
        public long Bytes;

        // 组名和关卡身份都没有才是真旧档：地图替换类 mod 的关卡两个资源名都是空的，
        // 身份落在 LevelDataKey（"名:显示名"）上。
        [JsonIgnore] public bool IsLegacy => string.IsNullOrEmpty(LevelGroup) && string.IsNullOrEmpty(LevelDataKey);
        [JsonIgnore] public string Key => IsLegacy ? "?" : (string.IsNullOrEmpty(LevelGroup) ? LevelDataKey : LevelGroup + "#" + LevelIndex);

        /// <summary>
        /// 列表里显示的名字。优先级：玩家/默认生成的 Name → 关卡编号+翻译名 → 旧档的关卡名 → 资源名 → 组#索引。
        /// 注意这只是"显示名"，存档位编号（slot_NN）才是标识符，两者互不影响。
        /// </summary>
        [JsonIgnore]
        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Name)) return Name;
                if (!string.IsNullOrEmpty(LevelNo) || !string.IsNullOrEmpty(LevelTitle))
                    return (LevelNo + " " + LevelTitle).Trim();
                if (!string.IsNullOrEmpty(LevelName)) return LevelName;
                if (!string.IsNullOrEmpty(LevelDataKey)) return LevelDataKey;
                return string.IsNullOrEmpty(LevelGroup) ? "未知关卡" : LevelGroup + "#" + LevelIndex;
            }
        }

        public string Describe()
        {
            var t = string.IsNullOrEmpty(SavedAt) ? "?" : SavedAt;
            var money = Money > 0 ? "  $" + Money : "";
            return DisplayName + "  Day" + (Day + 1) + "  " + t + "  塔" + TowerCount + "/敌" + EnemyCount + money;
        }

        /// <summary>不带金额的短版描述：行尾还要挂「⚠ 版本」标记时用，省下的宽度留给单位数。</summary>
        public string DescribeCompact()
        {
            var t = string.IsNullOrEmpty(SavedAt) ? "?" : SavedAt;
            return DisplayName + "  Day" + (Day + 1) + "  " + t + "  塔" + TowerCount + "/敌" + EnemyCount;
        }
    }

    /// <summary>
    /// 存档位落盘：LevelSaves/slots/slot_NN/{meta.json, snapshot.json.gz, thumb.png}。
    /// meta 单独一份、明文，用来在列表窗口里展示而不解压快照；快照 gzip 压缩，MB 级降到几百 KB。
    /// 旧格式 LevelSaves/slot_N.json 仍可读（迁移见 MigrateLegacy）。
    /// </summary>
    /// <summary>只统计"写了多少字节"的直通流：序列化时顺手记下解压后的大小，日志里照旧能写 原 N B。</summary>
    internal class CountStream : Stream
    {
        readonly Stream _inner;
        public long Written { get; private set; }
        public CountStream(Stream inner) { _inner = inner; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { _inner.Write(buffer, offset, count); Written += count; }
        protected override void Dispose(bool disposing) { if (disposing) _inner.Flush(); base.Dispose(disposing); }
    }

    public static class SaveSlot
    {
        /// <summary>旧版 F5 写死的那一格（meta 迁移还要认它，见 ReadMeta 里的改名分支）。</summary>
        public const int QuickSlot = 999;
        public const string QuickName = "快速存档（F5）";

        /// <summary>编号上限。F5 的位号只增不减，排到这里才回收最前面的空位；
        /// 定在 9999 而不是 999：999 用满就掉回个位数的话，新档会插到列表最前面（用户报过"倒序"）。</summary>
        public const int MaxSlot = 9999;

        /// <summary>F5 该写到哪一格：接在列表现有最大编号后面，让快速存档顺着列表往下排；
        /// 排到 MaxSlot 之后才回收第一个空位。返回 -1 = 一格都不剩。</summary>
        public static int NextQuickSlot()
        {
            // 算"最大编号"时跳过 999：那是旧版写死的快存位，留着它会把序列一下拽到顶。
            int max = -1;
            for (int i = 0; i <= MaxSlot; i++) if (i != QuickSlot && Exists(i)) max = i;
            for (int s = max + 1; s <= MaxSlot; s++) if (!Exists(s)) return s;   // 顺着往下排，被别人占了的跳过
            for (int s = 0; s <= MaxSlot; s++) if (!Exists(s)) return s;         // 排到头了才回收最前面的空位
            return -1;
        }

        /// <summary>把某个槽位整份复制到另一个槽位（快照 + 缩略图 + 新的 meta）。返回是否成功。</summary>
        public static bool CopySlot(int from, int to, string newName = null)
        {
            try
            {
                if (from == to || !File.Exists(SnapPath(from))) return false;
                Directory.CreateDirectory(DirOf(to));
                File.Copy(SnapPath(from), SnapPath(to), true);
                if (File.Exists(ThumbPath(from))) File.Copy(ThumbPath(from), ThumbPath(to), true);
                var meta = ReadMeta(from) ?? new SlotMeta();
                meta.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                meta.SavedAtUtc = DateTime.UtcNow.ToString("o");
                meta.Bytes = new FileInfo(SnapPath(to)).Length;
                meta.HasThumb = File.Exists(ThumbPath(to));
                var baseName = string.IsNullOrEmpty(newName) ? (meta.Name ?? "") : newName;
                meta.Name = string.IsNullOrEmpty(baseName) ? ("SLOT " + to) : ("副本 · " + baseName);
                meta.CustomName = true;
                File.WriteAllText(MetaPath(to), JsonConvert.SerializeObject(meta, Formatting.Indented), new UTF8Encoding(false));
                ModLog.I("[存档位] 已复制 slot " + from + " → " + to + "（" + meta.Name + "）");
                return true;
            }
            catch (Exception e)
            {
                ModLog.E("[存档位] 复制失败 " + from + " → " + to + ": " + e.Message);
                return false;
            }
        }

        public static string Root => Path.Combine(Application.persistentDataPath, "LevelSaves");
        public static string SlotsDir => Path.Combine(Root, "slots");
        public static string DirOf(int slot) => Path.Combine(SlotsDir, "slot_" + slot.ToString("D2"));
        public static string SnapPath(int slot) => Path.Combine(DirOf(slot), "snapshot.json.gz");
        public static string MetaPath(int slot) => Path.Combine(DirOf(slot), "meta.json");
        public static string ThumbPath(int slot) => Path.Combine(DirOf(slot), "thumb.png");
        public static string LegacyPath(int slot) => Path.Combine(Root, "slot_" + slot + ".json");

        public static bool Exists(int slot)
        {
            return File.Exists(SnapPath(slot)) || File.Exists(LegacyPath(slot));
        }

        // ---------------- 写 ----------------

        /// <summary>
        /// 存档落盘。★ 序列化+压缩+写文件丢到后台线程：快照是纯数据（没有 UnityEngine 引用，已核对），
        /// 但它是几十 MB 的对象图 —— 实测 7-8 关（89 塔/159 敌，原始 JSON 5.6 MB）同步写要 343 ms，
        /// 玩家按一下存档就明显顿一下。抓拍必须留在主线程（要读 Unity 对象），写盘不必。
        /// 主线程只做两件轻活：写 meta.json、排一张缩略图，都在 PumpMain 里完成。
        /// </summary>
        public static bool Write(int slot, Snapshot snap, bool thumb = true)
        {
            if (snap == null) { ModLog.W("[存档位] 快照为空，未写入"); return false; }
            try { Directory.CreateDirectory(DirOf(slot)); }
            catch (Exception e) { ModLog.E("[存档位] 建目录失败 " + e.Message); return false; }

            var job = new WriteJob { Slot = slot, Snap = snap, Thumb = thumb, Sw = System.Diagnostics.Stopwatch.StartNew() };
            lock (_jobs) _jobs.Add(job);
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    long raw = 0;
                    var tmp = SnapPath(slot) + ".tmp";
                    CountStream counted = null;
                    using (var fs = File.Create(tmp))
                    using (var gz = new GZipStream(fs, CompressionMode.Compress, false))
                    using (counted = new CountStream(gz))
                    using (var sw = new StreamWriter(counted, new UTF8Encoding(false), 65536))
                    {
                        JsonSerializer.Create(new JsonSerializerSettings
                        {
                            Formatting = Formatting.None,
                            NullValueHandling = NullValueHandling.Ignore,
                            DefaultValueHandling = DefaultValueHandling.Include,
                        }).Serialize(sw, snap);
                        sw.Flush();
                    }
                    if (counted != null) raw = counted.Written;
                    if (File.Exists(SnapPath(slot))) File.Delete(SnapPath(slot));
                    File.Move(tmp, SnapPath(slot));
                    job.RawBytes = raw;
                    job.Bytes = new FileInfo(SnapPath(slot)).Length;
                    job.Ok = true;
                }
                catch (Exception e) { job.Error = e; job.Ok = false; }
                finally { job.Done = true; }
            });
            return true;
        }

        class WriteJob
        {
            public int Slot;
            public Snapshot Snap;
            public bool Thumb;
            public System.Diagnostics.Stopwatch Sw;
            public volatile bool Done;
            public volatile bool Ok;
            public long RawBytes, Bytes;
            public Exception Error;
        }

        static readonly List<WriteJob> _jobs = new List<WriteJob>();

        /// <summary>主线程每帧调：把已经写完的档补上 meta.json / 缩略图 / 日志。很便宜（没有任务时直接返回）。</summary>
        internal static void PumpMain()
        {
            if (_jobs.Count == 0) return;
            List<WriteJob> done = null;
            lock (_jobs)
            {
                for (int i = 0; i < _jobs.Count; i++) if (_jobs[i].Done) (done ??= new List<WriteJob>()).Add(_jobs[i]);
                if (done != null) foreach (var j in done) _jobs.Remove(j);
            }
            if (done == null) return;
            foreach (var j in done)
            {
                j.Sw.Stop();
                if (!j.Ok)
                {
                    ModLog.E("[存档位] 写入失败 slot " + j.Slot + ": " + (j.Error?.ToString() ?? "?"));
                    continue;
                }
                ModLog.I("[性能] 写档耗时 " + j.Sw.ElapsedMilliseconds + "ms（后台线程，不占主线程帧）");
                try
                {
                    var meta = MetaOf(j.Slot, j.Snap);
                    meta.Bytes = j.Bytes;
                    meta.HasThumb = false;
                    // F5 快速存档不再写死名字：和普通档一样用自动名（关卡 + 难度 + 时间），
                    // 只有玩家自己在窗口里改过名才保留自定义名。
                    if (j.Thumb) RequestThumb(j.Slot);
                    try { LevelSaveMod.UI.SlotWindow.NotifySaved(j.Slot); } catch { }   // 窗口开着就自动把这一行加上
                    File.WriteAllText(MetaPath(j.Slot), JsonConvert.SerializeObject(meta, Formatting.Indented), new UTF8Encoding(false));
                    ModLog.Always("[存档位] 已写入 " + DirOf(j.Slot) + "  原 " + j.RawBytes + " B → 压缩 " + meta.Bytes + " B"
                        + "  关卡=" + meta.Key + " 缩略图=" + meta.HasThumb);
                }
                catch (Exception e) { ModLog.E("[存档位] 写 meta 失败 slot " + j.Slot + ": " + e.Message); }
            }
        }

        /// <summary>还有档在后台写吗？读档前要等它落地，否则会读到旧内容。</summary>
        internal static bool WaitJobs(int timeoutMs = 15000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                bool any;
                lock (_jobs) any = _jobs.Count > 0;
                if (!any) return true;
                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    ModLog.W("[存档位] 等待后台写档超时（" + timeoutMs + "ms），仍继续");
                    return false;
                }
                PumpMain();
                System.Threading.Thread.Sleep(10);
            }
        }

        /// <summary>测试用：看清「999 这一格现在读到的名字」和「下一次写入会用的名字」，用来验证 F5 不再写死名字。</summary>
        internal static string NamingRuleForTest(int slot)
        {
            var keep = ReadMetaRaw(slot);
            var s = new Snapshot
            {
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LevelName = keep != null ? keep.LevelName : "",
                ChapterName = keep != null ? keep.ChapterName : "",
                LevelDataKey = keep != null ? keep.LevelDataKey : "",
            };
            var m = MetaOf(slot, s);
            return "读到的旧名=「" + (keep != null ? keep.Name : "（无 meta）") + "」自定义=" + (keep != null && keep.CustomName ? "是" : "否")
                + " ｜ 下次写入会用名=「" + m.Name + "」自定义=" + (m.CustomName ? "是" : "否");
        }

        static SlotMeta MetaOf(int slot, Snapshot s)
        {
            var meta = new SlotMeta
            {
                ModVersion = s.ModVersion,
                SavedAt = s.SavedAt,
                SavedAtUtc = DateTime.UtcNow.ToString("o"),
                LevelGroup = s.LevelGroup,
                LevelIndex = s.LevelIndex,
                LevelDataKey = s.LevelDataKey,
                MapMod = s.MapMod,
                Plugins = s.Plugins,
                LevelName = s.LevelName,
                ChapterName = s.ChapterName,
                Day = s.Day,
                Second = s.Second,
                Money = s.Money,
                Rock = s.Rock,
                TowerCount = s.Towers != null ? s.Towers.Count : 0,
                EnemyCount = s.Enemies != null ? s.Enemies.Count : 0,
                GameVersion = Application.version,
            };
            try
            {
                var keep = ReadMetaRaw(slot);
                bool custom = keep != null && keep.CustomName && !string.IsNullOrEmpty(keep.Name);
                var info = SaveNaming.Capture();
                meta.LevelNo = info.LevelNo;
                meta.LevelTitle = info.LevelTitle;
                meta.Difficulty = info.Difficulty;
                meta.Name = custom ? keep.Name : SaveNaming.BuildDefault(meta);
                meta.CustomName = custom;
            }
            catch (System.Exception e) { ModLog.W("[存档位] 生成显示名失败: " + e.Message); }
            return meta;
        }

        // ---------------- 缩略图（延迟到渲染帧之后） ----------------

        static int _pendingThumb = -1;

        /// <summary>存档后要不要拍缩略图（诊断开关）。缩略图会在 WaitForEndOfFrame 之后做一次原生截屏，
        /// 某些重型模组共存时这条可能踩到原生层，可关掉排查。</summary>
        internal static bool CaptureThumbEnabled = true;

        static void RequestThumb(int slot) { if (CaptureThumbEnabled) _pendingThumb = slot; }

        /// <summary>
        /// 由 Plugin.Update 每帧调用，把挂起的缩略图任务交给协程宿主。
        /// 为什么不当场截图：存档往往是从存档窗口里点的，那一瞬间 D3D 后缓冲还是上一帧
        /// （带着存档窗口），直接截会得到"窗口图"而不是关卡画面。
        /// </summary>
        public static void TickThumb()
        {
            if (_pendingThumb < 0) return;
            int slot = _pendingThumb;
            _pendingThumb = -1;
            var host = Plugin.Instance;
            if (host == null || !host.isActiveAndEnabled) return;
            try { host.StartCoroutine(ThumbRoutine(slot)); }
            catch (Exception e) { ModLog.W("[存档位] 缩略图协程启动失败: " + e.Message); }
        }

        static IEnumerator ThumbRoutine(int slot)
        {
            var hidden = new List<GameObject>();
            bool ok = false;
            try
            {
                var a = LevelSaveMod.UI.SlotWindow.OverlayRoot;
                var b = LevelSaveMod.UI.SlotWindow.EntryRoot;
                if (a != null && a.activeSelf) { a.SetActive(false); hidden.Add(a); }
                if (b != null && b.activeSelf) { b.SetActive(false); hidden.Add(b); }
                if (hidden.Count > 0) yield return null;      // 先让隐藏生效一帧
                yield return new WaitForEndOfFrame();         // 再等这一帧真正渲染完
                ok = CaptureThumb(slot);
                if (ok) MarkThumb(slot);
            }
            finally
            {
                for (int i = 0; i < hidden.Count; i++) if (hidden[i] != null) hidden[i].SetActive(true);
                if (ok) LevelSaveMod.UI.SlotWindow.NotifyThumbReady(slot);
            }
        }

        static void MarkThumb(int slot)
        {
            try
            {
                var meta = ReadMetaRaw(slot);      // 没有真 meta 就不要凭空造一份写回去
                if (meta == null) return;
                meta.HasThumb = true;
                File.WriteAllText(MetaPath(slot), JsonConvert.SerializeObject(meta, Formatting.Indented), new UTF8Encoding(false));
                ModLog.I("[存档位] 缩略图已写入 slot " + slot);
            }
            catch (Exception e) { ModLog.W("[存档位] 写缩略图标记失败: " + e.Message); }
        }

        /// <summary>屏幕截图压到 320 宽存 PNG；任何一步失败都不影响存档本体。</summary>
        static bool CaptureThumb(int slot)
        {
            Texture2D shot = null;
            RenderTexture rt = null;
            Texture2D small = null;
            var prev = RenderTexture.active;
            try
            {
                var __sw = System.Diagnostics.Stopwatch.StartNew();
                shot = ScreenCapture.CaptureScreenshotAsTexture();
                long __shot = __sw.ElapsedMilliseconds;
                if (shot == null) return false;

                int w = 320;
                int h = Mathf.Max(1, Mathf.RoundToInt(shot.height * (320f / Mathf.Max(1, shot.width))));
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(shot, rt);
                RenderTexture.active = rt;

                small = new Texture2D(w, h, TextureFormat.RGB24, false);
                small.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                small.Apply();

                long __blit = __sw.ElapsedMilliseconds;
                var bytes = small.EncodeToPNG();
                long __enc = __sw.ElapsedMilliseconds;
                File.WriteAllBytes(ThumbPath(slot), bytes);
                ModLog.I("[性能] 缩略图 抓屏=" + __shot + "ms 缩放=" + (__blit - __shot) + "ms 编码=" + (__enc - __blit) + "ms 落盘=" + (__sw.ElapsedMilliseconds - __enc) + "ms " + w + "x" + h);
                return true;
            }
            catch (Exception e)
            {
                ModLog.W("[存档位] 缩略图失败: " + e.Message);
                return false;
            }
            finally
            {
                RenderTexture.active = prev;
                if (small != null) UnityEngine.Object.Destroy(small);
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (shot != null) UnityEngine.Object.Destroy(shot);
            }
        }

        // ---------------- 读 ----------------

        /// <summary>单个存档解压后的上限：超过就当坏档处理，宁可读不出来也不要把进程撑死。</summary>
        const long MaxRawBytes = 512L * 1024 * 1024;

        /// <summary>gzip 尾部最后 4 字节 = 解压后大小（mod 2^32）。不解压就能知道这份档有多大。</summary>
        static long RawSizeOf(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Length < 18) return 0;
                    fs.Seek(fs.Length - 4, SeekOrigin.Begin);
                    var b = new byte[4];
                    if (fs.Read(b, 0, 4) < 4) return 0;
                    return BitConverter.ToUInt32(b, 0);
                }
            }
            catch { return 0; }
        }

        public static Snapshot Read(int slot)
        {
            var p = SnapPath(slot);
            if (File.Exists(p))
            {
                try
                {
                    long raw = RawSizeOf(p);
                    if (raw > MaxRawBytes)
                    {
                        ModLog.E("[存档位] slot " + slot + " 解压后 " + (raw / 1048576) + " MB，超过上限，拒绝读取（当坏档处理）");
                        return null;
                    }
                    using (var fs = File.OpenRead(p))
                    using (var gz = new GZipStream(fs, CompressionMode.Decompress, false))
                    using (var sr = new StreamReader(gz, Encoding.UTF8))
                        return JsonConvert.DeserializeObject<Snapshot>(sr.ReadToEnd());
                }
                catch (Exception e)
                {
                    ModLog.E("[存档位] 解压失败 slot " + slot + ": " + e.Message);
                    return null;
                }
            }
            return SnapshotIO.Read(slot);      // 旧格式兜底
        }

        /// <summary>只改 meta（改名用），不动快照本身。</summary>
        public static bool WriteMeta(int slot, SlotMeta meta)
        {
            if (meta == null) return false;
            try
            {
                Directory.CreateDirectory(DirOf(slot));
                File.WriteAllText(MetaPath(slot), JsonConvert.SerializeObject(meta, Formatting.Indented), new UTF8Encoding(false));
                return true;
            }
            catch (System.Exception e) { ModLog.W("[存档位] 写 meta 失败: " + e.Message); return false; }
        }

        public static SlotMeta ReadMeta(int slot)
        {
            var m = ReadMetaRaw(slot);
            if (m != null) return m;
            return LiteMeta(slot);
        }

        /// <summary>
        /// 严格版：只读 meta.json，缺失/损坏一律返回 null，**不拿轻量 meta 顶替**。
        /// 任何"要不要沿用玩家改过的名字"这种判断都必须走这条：轻量 meta 的名字是提示文案
        /// （"SLOT 700（旧档，无描述）"），被当成自定义名沿用下去就写死进新存档了。
        /// </summary>
        public static SlotMeta ReadMetaRaw(int slot)
        {
            var mp = MetaPath(slot);
            if (!File.Exists(mp)) return null;
            try
            {
                var m = JsonConvert.DeserializeObject<SlotMeta>(File.ReadAllText(mp));
                // 旧版把「快速存档（F5）」当存档名写进 999 的 meta：读到就地改成自动名，
                // 老档不用手动改文件（名字会在列表里直接变成 关卡 + 难度 + 时间）。
                if (m != null && slot == QuickSlot && m.CustomName && m.Name == QuickName)
                {
                    m.CustomName = false;
                    m.Name = null;
                    try { m.Name = SaveNaming.BuildDefault(m); } catch { }
                }
                return m;
            }
            catch (Exception e) { ModLog.W("[存档位] meta 解析失败 slot " + slot + ": " + e.Message); return null; }
        }

        /// <summary>
        /// 没有 meta（旧档/写坏的档）时的轻量描述：只读文件大小和修改时间，**绝不在扫描路径里解压快照**。
        /// 列表扫描会把每个槽位都走一遍这条路，一旦在这里解压，几十上百个旧档叠起来就是几百 MB 到几 GB
        /// （2026-11-20 实测：172 个槽位里有 1 个没 meta，扫描当场 OutOfMemory 把游戏进程带走）。
        /// </summary>
        static SlotMeta LiteMeta(int slot)
        {
            try
            {
                var sp = SnapPath(slot);
                var lp = LegacyPath(slot);
                bool hasSnap = File.Exists(sp), hasLegacy = File.Exists(lp);
                if (!hasSnap && !hasLegacy) return null;
                var fi = new FileInfo(hasSnap ? sp : lp);
                var m = new SlotMeta
                {
                    Name = "SLOT " + slot.ToString("D2") + "（旧档，无描述）",
                    CustomName = true,                       // 别让"默认名"把这行提示覆盖掉
                    SavedAtUtc = fi.LastWriteTimeUtc.ToString("o"),
                    SavedAt = fi.LastWriteTime.ToString("yyyy/MM/dd HH:mm:ss"),
                    Bytes = fi.Length,
                    HasThumb = File.Exists(ThumbPath(slot)),
                };
                return m;
            }
            catch (Exception e) { ModLog.W("[存档位] 轻量 meta 失败 slot " + slot + ": " + e.Message); return null; }
        }

        public static bool Delete(int slot)
        {
            try
            {
                var dir = DirOf(slot);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                if (File.Exists(LegacyPath(slot))) File.Delete(LegacyPath(slot));
                return true;
            }
            catch (Exception e) { ModLog.E("[存档位] 删除失败 slot " + slot + ": " + e.Message); return false; }
        }

        public static List<SlotMeta> ListAll(int count = 10)
        {
            var list = new List<SlotMeta>();
            for (int i = 0; i < count; i++)
            {
                if (!Exists(i)) continue;
                var m = ReadMeta(i);
                if (m != null) list.Add(m);
            }
            return list;
        }

        /// <summary>把一个旧格式 slot_N.json 原地转成新目录结构（成功后旧文件改名留底，不删）。</summary>
        public static bool MigrateLegacy(int slot)
        {
            var legacy = LegacyPath(slot);
            if (!File.Exists(legacy)) return false;
            if (File.Exists(SnapPath(slot))) return false;      // 新格式已在，别覆盖
            var s = SnapshotIO.Read(slot);
            if (s == null) return false;
            if (!Write(slot, s, false)) return false;   // 旧档没有当时的截图，不要拿当前画面冒充
            try { File.Move(legacy, legacy + ".migrated"); } catch { }
            ModLog.I("[存档位] 旧档迁移完成 slot " + slot);
            return true;
        }

        /// <summary>启动时跑一遍：旧格式 slot_N.json → 新目录（幂等）。</summary>
        public static int MigrateAllLegacy(int count = 10)
        {
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                try { if (MigrateLegacy(i)) n++; }
                catch (Exception e) { ModLog.W("[存档位] 迁移 slot " + i + " 失败: " + e.Message); }
            }
            if (n > 0) ModLog.I("[存档位] 旧格式迁移完成 " + n + " 个");
            return n;
        }

        // ---------------- 关卡匹配 ----------------

        public static int CurrentLevelIndex(GameManager gm) => SnapshotCapture.CurrentLevelIndex(gm);

        /// <summary>存档是不是"当前正在玩的这一关"。旧档没有 LevelGroup，只能按显示名比。</summary>
        public static bool SameLevel(Snapshot s)
        {
            var gm = Singleton<GameManager>.Instance;
            if (s == null || gm?.currentLevelDataGroup == null) return false;
            if (!string.IsNullOrEmpty(s.LevelGroup))
                return gm.currentLevelDataGroup.name == s.LevelGroup
                    && (s.LevelIndex < 0 || CurrentLevelIndex(gm) == s.LevelIndex);
            // 组资源名可能是空的（分支章节的关卡组就是这样）：改按关卡资源名对，
            // 不要再退到"显示名"上碰运气 —— 显示名相同的一堆关卡会互相误判
            if (!string.IsNullOrEmpty(s.LevelDataKey))
                return gm.currentLevelData != null && gm.currentLevelData.name == s.LevelDataKey;
            // 真·旧档（既没有组也没有关卡资源名）才只能按显示名比
            return !string.IsNullOrEmpty(s.LevelName) && gm.currentLevelDataGroup.levelNameText == s.LevelName;
        }

        /// <summary>
        /// 找关卡组。依次试：① 资源名精确匹配；② 章节显示名（levelNameText）匹配；
        /// ③ 用关卡资源名反查"哪个组里有这一关"——分支章节的组资源名常常是空的，光按名字找永远找不到；
        /// ④ 菜单选关按钮上挂着的组（还没被加载的组只在那儿挂得着）。
        /// </summary>
        public static LevelDataGroup_SO ResolveGroup(string groupName, string levelDataKey = null)
        {
            var all = Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>();
            if (!string.IsNullOrEmpty(groupName))
            {
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].name == groupName) return all[i];
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].levelNameText == groupName) return all[i];
            }
            if (!string.IsNullOrEmpty(levelDataKey))
            {
                // "名:显示名" —— 资源名是空的那种关卡只能按界面显示名找组。
                bool byDisplay = levelDataKey.StartsWith("名:");
                string want = byDisplay ? levelDataKey.Substring(2) : levelDataKey;
                for (int i = 0; i < all.Length; i++)
                {
                    var g = all[i];
                    if (g == null || g.levelDatas == null) continue;
                    if (byDisplay)
                    {
                        if (!string.IsNullOrEmpty(g.levelNameText) && g.levelNameText == want) return g;
                        continue;
                    }
                    for (int k = 0; k < g.levelDatas.Length; k++)
                        if (g.levelDatas[k] != null && g.levelDatas[k].name == levelDataKey) return g;
                }
            }
            foreach (var b in Resources.FindObjectsOfTypeAll<LevelSelectButton>())
                if (b != null && b.LevelDatas != null && !string.IsNullOrEmpty(groupName) && b.LevelDatas.name == groupName)
                    return b.LevelDatas;
            return null;
        }
    }
}
