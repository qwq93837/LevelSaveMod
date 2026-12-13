using HarmonyLib;

namespace LevelSaveMod.Patches
{
    /// <summary>
    /// 天气字幕探针：`LevelBuffEventManager.AddNewBuff` → `OnBuffEnter` → `GetLevelBuffInfo().OnWeatherEnter()`
    /// 是天气字幕 / 横幅的**唯一**触发路径。读档时这几条被调用一次，字幕就会重播一遍
    /// （用户报的"天气状态字幕被重新播放"）。
    /// 还原走的是直接写 currentBuffList / buffTypeDict 字段，所以计数应当**不增加**。
    /// </summary>
    public static class WeatherProbe
    {
        public static int AddCalls;
        public static int EnterCalls;
        public static string Last = "-";
        public static string LastEnter = "-";

        public static void Reset()
        {
            AddCalls = 0; EnterCalls = 0; Last = "-"; LastEnter = "-";
        }

        public static string Text()
        {
            return "AddNewBuff=" + AddCalls + " OnBuffEnter=" + EnterCalls
                + " 最近添加=" + Last + " 最近进入=" + LastEnter;
        }
    }

    [HarmonyPatch(typeof(LevelBuffEventManager), "AddNewBuff")]
    public static class Probe_AddNewBuff
    {
        static void Prefix(BuffType weather, float param)
        {
            WeatherProbe.AddCalls++;
            WeatherProbe.Last = weather + "(" + param.ToString("0.00") + ")";
        }
    }

    [HarmonyPatch(typeof(LevelBuffEventManager), "OnBuffEnter")]
    public static class Probe_OnBuffEnter
    {
        static void Prefix(BuffType weather, float param)
        {
            WeatherProbe.EnterCalls++;
            WeatherProbe.LastEnter = weather + "(" + param.ToString("0.00") + ")";
        }
    }
}
