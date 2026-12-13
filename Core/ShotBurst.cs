using System;
using System.Collections;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 揭幕连拍：读档揭幕那一帧起，按帧把画面存成 PNG，用来"看"还原后最初一两秒到底长什么样。
    ///
    /// 为什么要有：伤害数字/爆炸这类短命特效在还原流程末尾的 1.5 秒稳定期里就过期了，
    /// 驱动里的「窗口截图」永远拍不到它们；只能从揭幕瞬间开始逐帧拍。
    ///
    /// 开关是一次性的：`BepInEx\config\_特效连拍.json` 存在才拍，拍之前先把它改名成 .done_时间，
    /// 所以不会在正常游玩时悄悄运行。
    /// </summary>
    public static class ShotBurst
    {
        static bool _checked, _armed;
        static int _count = 90;
        static float _interval;
        static string _dir = @"连拍";

        public static string FlagPath { get { return Path.Combine(BepInEx.Paths.ConfigPath, "_特效连拍.json"); } }
        public static bool Armed { get { return _armed; } }

        static void Check()
        {
            if (_checked) return;
            _checked = true;
            try
            {
                if (!File.Exists(FlagPath)) return;
                var o = JObject.Parse(File.ReadAllText(FlagPath));
                if (o["张数"] != null) _count = (int)o["张数"];
                if (o["间隔毫秒"] != null) _interval = (float)o["间隔毫秒"] / 1000f;
                if (o["目录"] != null) _dir = (string)o["目录"];
                Directory.CreateDirectory(_dir);
                File.Move(FlagPath, FlagPath + ".done_" + DateTime.Now.ToString("HHmmss"));
                _armed = true;
                ModLog.I("[连拍] 已装填： " + _count + " 张，间隔 " + (_interval * 1000f).ToString("0") + "ms，目录 " + _dir);
            }
            catch (Exception e) { ModLog.W("[连拍] 开关读不出来: " + e.Message); }
        }

        public static IEnumerator Run(string tag)
        {
            Check();
            if (!_armed) yield break;
            _armed = false;
            Directory.CreateDirectory(_dir);
            float t0 = Time.realtimeSinceStartup;
            int ok = 0;
            for (int i = 0; i < _count; i++)
            {
                yield return new WaitForEndOfFrame();
                Texture2D tex = null;
                try
                {
                    tex = ScreenCapture.CaptureScreenshotAsTexture();
                    var ms = (Time.realtimeSinceStartup - t0) * 1000f;
                    File.WriteAllBytes(Path.Combine(_dir, tag + "_" + i.ToString("000") + "_" + ms.ToString("0") + "ms.png"),
                        tex.EncodeToPNG());
                    ok++;
                }
                catch (Exception e) { ModLog.W("[连拍] 第 " + i + " 张失败: " + e.Message); }
                finally { if (tex != null) UnityEngine.Object.Destroy(tex); }
                if (i < 60) Trace(i, (Time.realtimeSinceStartup - t0) * 1000f);
                if (_interval > 0f) yield return new WaitForSecondsRealtime(_interval);
            }
            ModLog.I("[连拍] 完成 " + ok + "/" + _count + " 张，用时 " + (Time.realtimeSinceStartup - t0).ToString("0.00") + "s → " + _dir);
        }

        /// <summary>
        /// 逐帧记录场上所有粒子系统的粒子数。
        /// 截图只能证明"看不见爆发"，证明不了短命特效（伤害数字/爆炸）是不是按存档的年龄接上了 ——
        /// 它们的位置经常在镜头外。这条按帧打数：还原对的系统应该"一上来就是半程数量，然后衰减"，
        /// 还原错的会"从 0 起、突然冒一批"。
        /// </summary>
        static void Trace(int i, float ms)
        {
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType<ParticleSystem>();
                int alive = 0, total = 0, sum = 0;
                var parts = new System.Collections.Generic.List<string>();
                foreach (var ps in all)
                {
                    if (ps == null) continue;
                    total++;
                    int c = ps.particleCount;
                    if (c <= 0) continue;
                    alive++;
                    sum += c;
                    var n = ps.transform.parent != null ? ps.transform.parent.name : ps.name;
                    parts.Add(n.Replace("(Clone)", "") + "=" + c);
                }
                ModLog.I("[VFX帧] " + i.ToString("000") + " t=" + ms.ToString("0") + "ms 有粒子 " + alive + "/" + total
                    + " 合计 " + sum + "｜" + (parts.Count == 0 ? "无" : string.Join(",", parts.ToArray())));
            }
            catch (Exception e) { ModLog.W("[VFX帧] 失败: " + e.Message); }
        }
    }
}
