using System;
using System.Globalization;
using System.Reflection;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// UnityEngine.Random 的存档 / 还原。Random.State 就是四个 int（s0..s3），反射读写即可。
    /// 不做这一步，读档之后关卡里的随机（刷怪、掉落、随机事件）会从一条新序列继续，
    /// 和"一直玩下去"的结果不同 —— 制图圈会追问这一点。
    /// </summary>
    internal static class RngState
    {
        static PropertyInfo _propState;
        static Type _tState;
        static FieldInfo _f0, _f1, _f2, _f3;

        static void Resolve()
        {
            if (_propState != null) return;
            var t = typeof(UnityEngine.Random);
            _propState = t.GetProperty("state", BindingFlags.Public | BindingFlags.Static);
            if (_propState == null) return;
            _tState = _propState.PropertyType;
            _f0 = _tState.GetField("s0", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _f1 = _tState.GetField("s1", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _f2 = _tState.GetField("s2", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _f3 = _tState.GetField("s3", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        }

        public static string Capture()
        {
            try
            {
                Resolve();
                if (_propState == null || _f0 == null) return null;
                object st = _propState.GetValue(null, null);
                return _f0.GetValue(st) + "," + _f1.GetValue(st) + "," + _f2.GetValue(st) + "," + _f3.GetValue(st);
            }
            catch (Exception e) { ModLog.W("[随机数] 抓取失败: " + e.Message); return null; }
        }

        /// <summary>读档期间把全局随机换成一条哨兵序列，让重建过程的抽取不落在玩家的序列上。</summary>
        public static void Freeze(string savedState)
        {
            try
            {
                if (string.IsNullOrEmpty(savedState)) return;
                UnityEngine.Random.InitState(0x5EED5EED);
                ModLog.I("[随机数] 重建期间冻结（哨兵序列），揭幕前钉回 " + savedState);
            }
            catch (Exception e) { ModLog.W("[随机数] 冻结失败: " + e.Message); }
        }

        public static void Restore(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                Resolve();
                if (_propState == null || _f0 == null) { ModLog.W("[随机数] 这个 Unity 版本没有 Random.state，跳过"); return; }
                var parts = text.Split(',');
                if (parts.Length != 4) return;
                object st = Activator.CreateInstance(_tState);
                _f0.SetValue(st, int.Parse(parts[0], CultureInfo.InvariantCulture));
                _f1.SetValue(st, int.Parse(parts[1], CultureInfo.InvariantCulture));
                _f2.SetValue(st, int.Parse(parts[2], CultureInfo.InvariantCulture));
                _f3.SetValue(st, int.Parse(parts[3], CultureInfo.InvariantCulture));
                _propState.SetValue(null, st, null);
                ModLog.I("[随机数] 已还原 Random.state=" + text);
            }
            catch (Exception e) { ModLog.W("[随机数] 还原失败: " + e.Message); }
        }

        /// <summary>测试用：连续抽 n 个随机数，返回"状态@序列"，用来比对两条序列是否一致。</summary>
        public static string Sample(int n)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("state=").Append(Capture()).Append(" 值=");
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(UnityEngine.Random.Range(0, 1000000).ToString());
            }
            sb.Append(" 之后state=").Append(Capture());
            return sb.ToString();
        }
    }
}
