using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 音乐收尾看护：游戏自己的 FadeOutLoopMusic 只把音量淡到 0，AudioSource 仍 isPlaying。
    /// 之后只要有人把音量写回来（读档回填、别的插件、游戏重播），那首"应该已经结束"的曲子就会继续响。
    /// 这里只做很小的兜底：不在关卡里、BGM 音量≈0 却还在播 ⇒ 真正 Stop。
    /// 有声的音乐（音量>阈值）一律不动，不会打断地图 BGM 的淡入。
    /// </summary>
    internal static class MusicTailGuard
    {
        const float SilentVolume = 0.02f;
        static int _stopped;
        static float _nextCheck;

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 0.5f;
            try
            {
                if (SlotLoader.InLevel) return;          // 关卡里不管，战斗 BGM 归游戏自己
                var am = Singleton<AudioManager>.Instance;
                if (am == null) return;
                var getSrc = am.GetType().GetMethod("GetAudioSource");
                if (getSrc == null) return;
                object src = null;
                try { src = getSrc.Invoke(am, new object[] { AudioType.BGM }); } catch { return; }
                if (!(src is Object uo) || uo == null) return;
                var t = src.GetType();
                float vol = 1f; bool playing = false; string clip = "-";
                try { vol = System.Convert.ToSingle(t.GetProperty("volume")?.GetValue(src)); } catch { }
                try { playing = t.GetProperty("isPlaying")?.GetValue(src) is bool b && b; } catch { }
                try { var c = t.GetProperty("clip")?.GetValue(src); if (c is Object co && co != null) clip = co.name; } catch { }
                if (!playing || vol > SilentVolume) return;
                var stop = t.GetMethod("Stop", System.Type.EmptyTypes);
                if (stop == null) return;
                stop.Invoke(src, null);
                _stopped++;
                if (_stopped <= 5)
                    ModLog.I("[音乐] 收尾停止 BGM（不在关卡、音量=" + vol.ToString("0.000") + " 仍在播，曲=" + clip + "）");
            }
            catch { }
        }
    }
}
