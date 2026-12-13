using System;
using UnityEngine;
using I2.Loc;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 存档显示名：关卡编号 + 关卡翻译名 + 难度翻译名 + 时间点。
    /// 语言跟着游戏走（LocalizationManager.CurrentLanguage），中文/英文之外的返回英文兜底。
    /// 显示名只是一个字符串，存档位编号（slot_NN）才是标识符，两者互不影响。
    /// </summary>
    public static class SaveNaming
    {
        public struct Info
        {
            public string LevelNo;
            public string LevelTitle;
            public int Difficulty;
        }

        static bool Chinese =>
            LocalizationManager.CurrentLanguage != null &&
            LocalizationManager.CurrentLanguage.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// 难度名直接用游戏自己的 DifficultyConfig.nameKey 走 I2 翻译
        /// （关卡信息面板左下角那个按钮用的就是它，所以「传奇」这类译名跟游戏一字不差）。
        /// 配置取不到时才退回内置表。
        /// </summary>
        public static string DifficultyText(int d)
        {
            try
            {
                var cm = Singleton<ConstManager>.Instance;
                var cfg = cm != null ? cm.gameConstConfig : null;
                if (cfg != null && cfg.difficultyConfigs != null && cfg.difficultyConfigs.Length > 0)
                {
                    var dc = cfg.GetDifficultyConfig((Difficulty)d);
                    if (dc != null && !string.IsNullOrEmpty(dc.nameKey))
                    {
                        string text = LocalizationManager.GetTranslation(dc.nameKey, true, 0, true, true);
                        if (!string.IsNullOrEmpty(text) && text != dc.nameKey) return text;
                        return dc.nameKey;
                    }
                }
            }
            catch (Exception e) { ModLog.W("[存档名] 取难度译名失败: " + e.Message); }

            switch (d)
            {
                case 0: return Chinese ? "普通" : "Normal";
                case 1: return Chinese ? "困难" : "Hard";
                case 2: return Chinese ? "专家" : "Expert";
                case 3: return Chinese ? "传奇" : "Legendary";
                default: return Chinese ? "普通" : "Normal";
            }
        }

        static string ChallengeLetter(int idx)
        {
            if (idx <= 0) return "";
            return ((char)('A' + Mathf.Clamp(idx - 1, 0, 25))).ToString();
        }

        /// <summary>当前关卡的编号/翻译名/难度。取不到就退回快照里已有的字段。</summary>
        public static Info Capture()
        {
            var info = new Info { LevelNo = "", LevelTitle = "", Difficulty = -1 };
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var g = gm != null ? gm.currentLevelDataGroup : null;
                if (g != null)
                {
                    string chapter = g.levelChapterNameText ?? "";
                    string index = g.levelIndexNameText ?? "";
                    string no = (chapter.Length > 0 && index.Length > 0) ? chapter + "-" + index : (chapter + index);
                    int ch = gm != null ? gm.currentChallengeIndex : 0;
                    info.LevelNo = no + ChallengeLetter(ch);
                    string key = g.levelNameKey;
                    string title = "";
                    if (!string.IsNullOrEmpty(key))
                    {
                        try
                        {
                            title = LocalizationManager.GetTranslation(key, true, 0, true, true);
                            if (title == key) title = "";
                        }
                        catch { }
                    }
                    if (string.IsNullOrEmpty(title)) title = g.levelNameText ?? "";
                    info.LevelTitle = title;
                }
                var gdm = Singleton<GameDataManager>.Instance;
                if (gdm != null) info.Difficulty = (int)gdm.LevelDifficulty;
            }
            catch (Exception e) { ModLog.W("[存档名] 抓关卡信息失败: " + e.Message); }
            return info;
        }

        /// <summary>默认显示名：关卡编号 + 空格 + 关卡翻译名 + 空格 + 难度翻译名 + 空格 + 时间点。</summary>
        public static string BuildDefault(SlotMeta meta)
        {
            string no = string.IsNullOrEmpty(meta.LevelNo) ? (meta.ChapterName ?? "") : meta.LevelNo;
            string title = string.IsNullOrEmpty(meta.LevelTitle) ? (meta.LevelName ?? "") : meta.LevelTitle;
            string diff = DifficultyText(meta.Difficulty);
            string time = meta.SavedAt ?? "";
            try { if (!string.IsNullOrEmpty(time)) time = DateTime.Parse(time).ToString("yyyy/MM/dd HH:mm:ss"); } catch { }
            var parts = new[] { no, title, diff, time };
            var sb = new System.Text.StringBuilder();
            foreach (var p in parts)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p);
            }
            return sb.ToString();
        }

        /// <summary>按旧档补一个显示名（老存档没有 DisplayName 字段）。</summary>
        public static string FallbackFor(SlotMeta meta)
        {
            // 自动名（玩家没手动改过）且 meta 里字段齐全时按当前翻译重算：
            // 老档缺 LevelNo/LevelTitle/Difficulty，重算反而变差（会退化成 LevelW1-3 这种内部键），所以只对齐全的档重算
            if (!meta.CustomName && !string.IsNullOrEmpty(meta.LevelNo)
                && !string.IsNullOrEmpty(meta.LevelTitle) && meta.Difficulty >= 0)
            {
                var auto = BuildDefault(meta);
                if (!string.IsNullOrEmpty(auto)) return auto;
            }
            if (!string.IsNullOrEmpty(meta.DisplayName)) return meta.DisplayName;
            string no = string.IsNullOrEmpty(meta.LevelNo) ? (meta.ChapterName ?? "") : meta.LevelNo;
            string name = !string.IsNullOrEmpty(meta.LevelTitle) ? meta.LevelTitle : (meta.LevelName ?? "");
            return (no + " " + name).Trim();
        }
    }
}
