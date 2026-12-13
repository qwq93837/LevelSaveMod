using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 「这台机器上现在到底有哪些关卡」的目录 —— 给**没记录来源的老存档**判断这一关还在不在。
    ///
    /// 只在选关地图场景里抓（那里每个章节的关卡按钮都是场景实例，inactive 也算），按章节名归档，
    /// 跨会话合并、只增不减。判断**保守**：只有"这个章节我确实看见过"，且存档那一关不在这一章目录里，
    /// 才判缺失；章节从没见过的，一律不判 —— 以前按"关卡组解析不出来"猜，把没进过的章节全判成缺 mod 了。
    /// </summary>
    internal static class 地图目录
    {
        public class Chap
        {
            public List<string> Groups = new List<string>();
            public List<string> LevelTexts = new List<string>();
            public List<string> Keys = new List<string>();
            /// <summary>关键标识（组名/关卡名/关卡资源名）→ 提供它的 .mapmod 文件名。</summary>
            public Dictionary<string, string> Providers = new Dictionary<string, string>();
            public string SeenAt;
        }

        public class Store
        {
            public string SavedAt;
            public string GameVersion;
            public Dictionary<string, Chap> Chapters = new Dictionary<string, Chap>();
        }

        static Store _store;
        static string _file;
        static float _nextTry;
        static int _lastReported = -1;
        /// <summary>本次运行里真在内存中出现过的章节（判"这一章现在还有没有"用，和历史目录分开）。</summary>
        static readonly HashSet<string> _liveChapters = new HashSet<string>();
        static bool _sawAnythingThisRun;
        /// <summary>本次运行里进过选关地图场景（那里每个章节的关卡按钮都是场景实例，章节集合才权威）。</summary>
        static bool _mapSceneSeen;

        static string FilePath
        {
            get
            {
                if (_file == null) _file = Path.Combine(SaveSlot.Root, "地图目录.json");
                return _file;
            }
        }

        static void Load()
        {
            if (_store != null) return;
            _store = new Store();
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonConvert.DeserializeObject<Store>(File.ReadAllText(FilePath));
                    if (s != null && s.Chapters != null) _store = s;
                }
            }
            catch (Exception e) { ModLog.W("[地图目录] 读目录失败（当空的用）: " + e.Message); }
            if (_store.Chapters == null) _store.Chapters = new Dictionary<string, Chap>();
        }

        static void Save()
        {
            try
            {
                _store.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                _store.GameVersion = UnityEngine.Application.version;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(_store, Formatting.Indented));
            }
            catch (Exception e) { ModLog.W("[地图目录] 写目录失败: " + e.Message); }
        }

        static bool AddStr(List<string> list, string v)
        {
            if (string.IsNullOrEmpty(v) || list.Contains(v)) return false;
            list.Add(v);
            return true;
        }

        static bool Add(LevelDataGroup_SO g)
        {
            if (g == null) return false;
            string chap = g.levelChapterNameText;
            if (string.IsNullOrEmpty(chap)) return false;
            Chap c;
            bool isNew = false;
            if (!_store.Chapters.TryGetValue(chap, out c)) { c = new Chap(); isNew = true; }
            bool changed = AddStr(c.Groups, g.name);
            changed |= AddStr(c.LevelTexts, g.levelNameText);
            if (g.levelDatas != null)
                foreach (var ld in g.levelDatas)
                    if (ld != null) changed |= AddStr(c.Keys, ld.name);
            // 「哪一章哪一关是哪张 .mapmod 造的」也记下来：以后那张 mod 被删了，红字才能点名
            try
            {
                string provider = MapModProbe.ProviderOfGroup(g);
                if (!string.IsNullOrEmpty(provider))
                {
                    if (c.Providers == null) c.Providers = new Dictionary<string, string>();
                    if (!string.IsNullOrEmpty(g.name)) c.Providers[g.name] = provider;
                    if (!string.IsNullOrEmpty(g.levelNameText)) c.Providers[g.levelNameText] = provider;
                    if (g.levelDatas != null)
                        foreach (var ld in g.levelDatas)
                            if (ld != null && !string.IsNullOrEmpty(ld.name)) c.Providers[ld.name] = provider;
                }
            }
            catch { }
            // 一个条目都没抓到的空组不建章节（否则目录里会冒出一堆"0 组 0 关"的章节，判缺 mod 时会乱）
            if (isNew && c.Groups.Count + c.Keys.Count + c.LevelTexts.Count == 0) return changed;
            if (isNew) _store.Chapters[chap] = c;
            c.SeenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            return changed;
        }

        static void MarkLive(LevelDataGroup_SO g)
        {
            if (g == null) return;
            string chap = g.levelChapterNameText;
            if (string.IsNullOrEmpty(chap)) return;
            // 组的关卡为空**不能**当成"这一章没了"：灰白里程的 R / RY / SP 组里就没有 levelDatas
            // （关卡走别的路子），以前这里直接 return，结果装了 mod 也报「提供 Level R 的 mod 没装」。
            // 只要这一章的组还在内存里，就说明提供它的 mod 还在 —— 算 live，只是不往目录里加条目。
            _liveChapters.Add(chap);
            _sawAnythingThisRun = true;
        }

        /// <summary>把当前场景里能看到的关卡并进目录。返回有没有新增。</summary>
        internal static bool Capture()
        {
            Load();
            bool changed = false;
            try
            {
                var buttons = UnityEngine.Resources.FindObjectsOfTypeAll<LevelSelectButton>();
                if (buttons != null && buttons.Length > 0) _mapSceneSeen = true;
                foreach (var b in buttons)
                {
                    if (b == null) continue;
                    changed |= Add(b.LevelDatas);
                    MarkLive(b.LevelDatas);
                }
                // 在关卡里：当前这一章的组肯定在内存里，顺手也算 live
                try
                {
                    var gmNow = Singleton<GameManager>.Instance;
                    if (gmNow != null && gmNow.currentLevelDataGroup != null) MarkLive(gmNow.currentLevelDataGroup);
                }
                catch { }
                foreach (var g in UnityEngine.Resources.FindObjectsOfTypeAll<LevelDataGroup_SO>())
                {
                    changed |= Add(g);
                    MarkLive(g);
                }
            }
            catch (Exception e) { ModLog.W("[地图目录] 抓取失败: " + e.Message); }
            if (changed)
            {
                Save();
                int n = 0;
                foreach (var kv in _store.Chapters) n += kv.Value.Keys.Count;
                if (n != _lastReported)
                {
                    _lastReported = n;
                    ModLog.I("[地图目录] 已收录 " + _store.Chapters.Count + " 个章节 / " + n + " 关（游戏 v"
                        + UnityEngine.Application.version + "）→ " + FilePath);
                }
            }
            return changed;
        }

        /// <summary>每 8 秒顺手抓一次（只在选关地图场景里有东西可抓，其它场景等于空转）。</summary>
        internal static void Tick()
        {
            if (UnityEngine.Time.realtimeSinceStartup < _nextTry) return;
            _nextTry = UnityEngine.Time.realtimeSinceStartup + 8f;
            // 章节集合只有选关地图里有意义，关卡内抓也拿不到新东西 —— 省掉这一次遍历。
            // （原先这里写着"关卡内抓会原生崩"，是错的：A/B 实验证明崩溃来自塔配置编辑器.dll 同装，
            //   见 文档/已知缺口.md「塔配置编辑器同时装」一条。）
            if (SlotLoader.InLevel) return;
            Capture();
        }

        /// <summary>存档里这一关**现在**还在不在。返回给人看的原因；判不了/在，都返回 null。
        /// 关键概念：历史目录（只增不减，用来认"这一章以前有过"）＋ 本次运行里真出现过的章节（live）。
        /// 章节以前有、这次运行里根本没出现 ⇒ 提供它的 mod 被删了/换了版本 —— 这是"删掉地图 mod"最直接的证据。</summary>
        internal static string MissingReason(SlotMeta m)
        {
            if (m == null) return null;
            string chap = m.ChapterName;
            if (string.IsNullOrEmpty(chap)) return null;      // 连章节都没记：不判
            if (!_sawAnythingThisRun) return null;            // 这一轮还没看到任何关卡（标题画面/刚启动）：不判
            // 只有进过选关地图场景，章节集合才是权威的（在那里每个章节的关卡按钮都在场景里）。
            // 站在主菜单/关卡里时只能看见一小撮章节，那时候判"这一章没了"必然误报 —— 干脆不判。
            if (!_mapSceneSeen) return null;
            Load();
            Chap c;
            bool hist = _store.Chapters.TryGetValue(chap, out c)
                && c != null && (c.Groups.Count + c.Keys.Count + c.LevelTexts.Count) > 0;
            bool live = _liveChapters.Contains(chap);
            string what = !string.IsNullOrEmpty(m.LevelNo) ? m.LevelNo
                : (!string.IsNullOrEmpty(m.LevelName) ? m.LevelName
                : (!string.IsNullOrEmpty(m.LevelDataKey) ? m.LevelDataKey : (m.LevelGroup ?? "?")));
            if (!live)
            {
                if (!hist) return null;                        // 从没见过这一章：不判
                return Tail("", chap, what, m, c, true);
            }
            if (Matches(c, m)) return null;
            return Tail("", chap, what, m, c, false);
        }

        /// <summary>拼一句人能看懂的原因：**先点名 mod 文件**（对任意地图 mod 都管用），再说这一关没了。</summary>
        static string Tail(string _, string chap, string what, SlotMeta m, Chap c, bool chapterGone)
        {
            // ① .mapmod 来源点名（最准，但只对 MapMod 那种格式有效）
            string mod = c != null ? ProviderOf(c, m) : null;
            if (!string.IsNullOrEmpty(mod))
            {
                bool alive;
                try { alive = MapModProbe.FilePresent(mod); } catch { alive = true; }
                if (!alive) return mod + " 不在了";
            }
            // ② 存档时在、现在不在的插件文件点名（任何 mod 都适用）
            string goneTxt = null;
            try
            {
                var gone = PluginFiles.Removed(m.Plugins);
                if (gone != null && gone.Count > 0)
                {
                    var few = gone.GetRange(0, Math.Min(gone.Count, 1));
                    goneTxt = string.Join("、", few.ToArray());
                    if (gone.Count > few.Count) goneTxt += " 等 " + gone.Count + " 个文件";
                }
            }
            catch { }
            if (goneTxt != null) return goneTxt + "不见了";
            if (chapterGone) return "提供 " + what + " 的 mod 没装";
            return what + " 这关现在没有了";
        }

        /// <summary>测试用：本次运行里真出现过的章节。</summary>
        internal static string LiveForTest()
        {
            var list = new List<string>();
            foreach (var s in _liveChapters) list.Add(s);
            list.Sort();
            return "live章节=" + (list.Count == 0 ? "（无）" : string.Join(",", list.ToArray()));
        }

        static string ProviderOf(Chap c, SlotMeta m)
        {
            if (c.Providers == null || c.Providers.Count == 0) return null;
            var keys = new List<string>();
            if (!string.IsNullOrEmpty(m.LevelGroup)) keys.Add(m.LevelGroup);
            string k = m.LevelDataKey ?? "";
            if (k.StartsWith("名:")) k = k.Substring(2);
            if (k.Length > 0) keys.Add(k);
            if (!string.IsNullOrEmpty(m.LevelName)) keys.Add(m.LevelName);
            if (!string.IsNullOrEmpty(m.LevelNo)) keys.Add(m.LevelNo);
            foreach (var key in keys)
            {
                string file;
                if (c.Providers.TryGetValue(key, out file) && !string.IsNullOrEmpty(file)) return file;
            }
            return null;
        }

        /// <summary>关卡名比较用的归一化：大小写、空格都不算差异。
        /// 老档里写的是 Level5-8，资源里的关卡名是 Level 5-8 —— 差一个空格就判成"这关没有了"，
        /// 会把原版关卡误报成缺 mod（2026-11-23 在录像里撞到过）。</summary>
        static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (var ch in s) if (!char.IsWhiteSpace(ch)) sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString();
        }

        static bool HasAny(List<string> list, string v)
        {
            if (list == null || list.Count == 0 || string.IsNullOrEmpty(v)) return false;
            string nv = Norm(v);
            for (int i = 0; i < list.Count; i++) if (Norm(list[i]) == nv) return true;
            return false;
        }

        static bool Matches(Chap c, SlotMeta m)
        {
            if (HasAny(c.Groups, m.LevelGroup)) return true;
            string key = m.LevelDataKey ?? "";
            if (key.StartsWith("名:")) key = key.Substring(2);
            if (key.Length > 0 && (HasAny(c.Keys, key) || HasAny(c.LevelTexts, key))) return true;
            if (HasAny(c.LevelTexts, m.LevelName) || HasAny(c.Groups, m.LevelName)) return true;
            if (HasAny(c.Keys, m.LevelNo) || HasAny(c.LevelTexts, m.LevelNo)) return true;
            return false;
        }

        /// <summary>测试用：把目录现状串出来。</summary>
        internal static string DumpForTest()
        {
            Load();
            var sb = new System.Text.StringBuilder();
            sb.Append("章节=" + _store.Chapters.Count);
            sb.Append(" 关卡数=");
            int n = 0;
            foreach (var kv in _store.Chapters) n += kv.Value.Keys.Count;
            sb.Append(n);
            sb.Append(" 文件=" + (File.Exists(FilePath) ? FilePath : "（还没写过）"));
            foreach (var kv in _store.Chapters)
                sb.Append(" | " + kv.Key + ":" + kv.Value.Groups.Count + "组/" + kv.Value.Keys.Count + "关");
            return sb.ToString();
        }
    }
}
