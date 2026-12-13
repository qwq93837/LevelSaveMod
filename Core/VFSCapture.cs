using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class VFSCapture
    {
        static readonly FieldInfo _linePhrase = AccessTools.Field(typeof(LineVFX), "phrase");
        static readonly FieldInfo _lineStartDelay = AccessTools.Field(typeof(LineVFX), "startDelay");
        static readonly FieldInfo _lineDisplay = AccessTools.Field(typeof(LineVFX), "displayDuration");
        static readonly FieldInfo _lineFadeIn = AccessTools.Field(typeof(LineVFX), "fadeInDuration");
        static readonly FieldInfo _lineFadeOut = AccessTools.Field(typeof(LineVFX), "fadeOutDuration");

        static readonly FieldInfo _autoPushDuration = AccessTools.Field(typeof(AutoPushIntoPool), "duration");

        static VFXConfig Cfg => Singleton<VFXManager>.Instance != null ? Singleton<VFXManager>.Instance.VFXData : null;

        /// <summary>
        /// 在 VFXConfig 里定位一个 prefab。存档时把"位置"记下来，读档就按位置取，
        /// 不再靠"场景里还留着一个叫 XXXPool 的东西"——关卡重载后池子会整体重建。
        /// </summary>
        public static void FindConfigSlot(string prefabName, out string field, out int index)
        {
            field = null;
            index = -1;
            var cfg = Cfg;
            if (cfg == null || string.IsNullOrEmpty(prefabName)) return;

            foreach (var f in typeof(VFXConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (f.FieldType == typeof(GameObject))
                {
                    var g = f.GetValue(cfg) as GameObject;
                    if (g != null && g.name == prefabName) { field = f.Name; index = 0; return; }
                }
                else if (f.FieldType == typeof(GameObject[]))
                {
                    var arr = f.GetValue(cfg) as GameObject[];
                    if (arr == null) continue;
                    for (int i = 0; i < arr.Length; i++)
                        if (arr[i] != null && arr[i].name == prefabName) { field = f.Name; index = i; return; }
                }
            }
        }

        /// <summary>VFXConfig 里登记过的全部 prefab 名字（诊断用）。</summary>
        public static List<string> ConfigNames()
        {
            var names = new List<string>();
            var cfg = Cfg;
            if (cfg == null) return names;
            foreach (var f in typeof(VFXConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (f.FieldType == typeof(GameObject))
                {
                    var g = f.GetValue(cfg) as GameObject;
                    if (g != null) names.Add(g.name);
                }
                else if (f.FieldType == typeof(GameObject[]))
                {
                    var arr = f.GetValue(cfg) as GameObject[];
                    if (arr == null) continue;
                    foreach (var g in arr) if (g != null) names.Add(g.name);
                }
            }
            return names;
        }

        // ---------- 粒子 ----------

        public static List<VFXInstance> CaptureParticles()
        {
            var list = new List<VFXInstance>();
            var tally = new Dictionary<string, int>();
            int noCfg = 0, weatherSkipped = 0;

            foreach (var ps in Object.FindObjectsOfType<ParticleSystem>())
            {
                if (ps == null) continue;
                if (!ps.gameObject.activeInHierarchy) continue;
                // 只捕获"看起来还活着"的
                if (ps.isStopped && ps.particleCount == 0) continue;
                // 天气/环境粒子（雪、风、暴风雨）跳过：天气系统自己会持续生成，
                // 存下来还原只会变成一片停在原地不动的粒子（实测过，玩家一眼就看得出）。
                if (VFSRestore.IsWeatherParticle(ps)) { weatherSkipped++; continue; }

                var go = ps.gameObject;
                var prefabName = go.name.Replace("(Clone)", "");

                FindConfigSlot(prefabName, out var field, out var idx);
                if (field == null) noCfg++;

                var v = new VFXInstance
                {
                    PrefabName = prefabName,
                    ConfigField = field,
                    ConfigIndex = idx,
                    PosX = go.transform.position.x,
                    PosY = go.transform.position.y,
                    PosZ = go.transform.position.z,
                    RotX = go.transform.rotation.x,
                    RotY = go.transform.rotation.y,
                    RotZ = go.transform.rotation.z,
                    RotW = go.transform.rotation.w,
                    ScaleX = go.transform.localScale.x,
                    ScaleY = go.transform.localScale.y,
                    ScaleZ = go.transform.localScale.z,
                    Time = ps.time,
                    IsPlaying = ps.isPlaying,
                    IsPaused = ps.isPaused,
                    ParticleCount = ps.particleCount,
                    Duration = ps.main.duration,
                };

                var ap = go.GetComponent<AutoPushIntoPool>();
                if (ap != null)
                {
                    v.HasAutoPush = true;
                    v.RemainingLife = (float)(_autoPushDuration?.GetValue(ap) ?? 0f);
                }

                tally.TryGetValue(prefabName, out var n);
                tally[prefabName] = n + 1;
                list.Add(v);
            }

            if (list.Count > 0)
            {
                var top = string.Join("，", tally.OrderByDescending(kv => kv.Value).Take(8).Select(kv => kv.Key + "x" + kv.Value));
                ModLog.I($"[Capture] 粒子明细 {list.Count}：{top}" + (noCfg > 0 ? $"｜VFXConfig 里找不到 {noCfg}" : "") + (weatherSkipped > 0 ? $"｜跳过天气粒子 {weatherSkipped}" : ""));
            }
            return list;
        }

        // ---------- 连线 ----------

        public static List<LineVFXInstance> CaptureLines()
        {
            var list = new List<LineVFXInstance>();
            foreach (var lv in Object.FindObjectsOfType<LineVFX>())
            {
                if (lv == null) continue;
                if (!lv.gameObject.activeInHierarchy) continue;

                var lr = lv.GetComponent<LineRenderer>();
                if (lr == null || lr.positionCount < 2) continue;

                var s = lr.GetPosition(0);
                var e = lr.GetPosition(1);

                var instance = new LineVFXInstance
                {
                    PrefabName = lv.gameObject.name.Replace("(Clone)", ""),
                    StartX = s.x, StartY = s.y, StartZ = s.z,
                    EndX = e.x, EndY = e.y, EndZ = e.z,
                    Phrase = (int)(_linePhrase?.GetValue(lv) ?? 0),
                    StartDelay = (float)(_lineStartDelay?.GetValue(lv) ?? 0f),
                    DisplayDuration = (float)(_lineDisplay?.GetValue(lv) ?? 0f),
                    FadeInDuration = (float)(_lineFadeIn?.GetValue(lv) ?? 0f),
                    FadeOutDuration = (float)(_lineFadeOut?.GetValue(lv) ?? 0f),
                };

                var c1 = lr.startColor;
                var c2 = lr.endColor;
                instance.R1 = c1.r; instance.G1 = c1.g; instance.B1 = c1.b; instance.A1 = c1.a;
                instance.R2 = c2.r; instance.G2 = c2.g; instance.B2 = c2.b; instance.A2 = c2.a;

                list.Add(instance);
            }
            if (list.Count > 0) ModLog.I($"[Capture] 连线 {list.Count}");
            return list;
        }

        // ---------- 屏幕特效 ----------

        public static ScreenVFXState CaptureScreen()
        {
            var s = new ScreenVFXState();
            try
            {
                var cam = Singleton<ScreenVFXManager>.Instance?.cameraVFX;
                var fade = Singleton<ScreenVFXManager>.Instance?.fadeVFX;
                if (fade == null) return s;

                var fadeGroup = fade.fadeUI?.GetComponent<CanvasGroup>();
                if (fadeGroup != null)
                {
                    s.FadeAlpha = fadeGroup.alpha;
                    var c = fade.fadeUI.color;
                    s.FadeR = c.r; s.FadeG = c.g; s.FadeB = c.b; s.FadeA = c.a;
                }

                var flashGroup = fade.flashUI?.GetComponent<CanvasGroup>();
                if (flashGroup != null)
                {
                    s.FlashAlpha = flashGroup.alpha;
                    var c = fade.flashUI.color;
                    s.FlashR = c.r; s.FlashG = c.g; s.FlashB = c.b; s.FlashA = c.a;
                }

                var fairyGroup = fade.fairyUI?.GetComponent<CanvasGroup>();
                if (fairyGroup != null) s.FairyAlpha = fairyGroup.alpha;
            }
            catch { }
            return s;
        }
    }
}
