using UnityEngine;
using UnityEngine.UI;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 读档期间自己的一块黑幕（sortingOrder 比游戏所有 UI 都高）。
    ///
    /// 为什么不用游戏自己的 FadeUI：它的 FadeOut 是关卡载入协程的最后几步之一
    /// （GameManager.LoadLevelIE:261），我们拦不住它在该黑的时候把画面对亮；
    /// 于是玩家读档会先看到"空场景 → 关卡物体一件件长出来 → 塔的升级特效"，
    /// 那都是半成品，不该给玩家看。这块幕布从按下读档一直盖到揭幕那一帧。
    /// </summary>
    internal static class CurtainKeeper
    {
        static GameObject _root;
        static CanvasGroup _group;
        static float _hideAt = -1f;
        static float _shownAt = -1f;
        /// <summary>保险丝：幕布拉起后这么久还没人叫它淡出，就自己撤。
        /// 没有这条时，一旦读档流程卡住（实测 W 系列：拉幕布后没走到揭幕），画面就永远黑着，
        /// 而且我这边截图也全黑——排了半天才发现是我们自己的幕布，不是 Unity 的问题。</summary>
        const float FuseSeconds = 25f;
        static float _fadeDur;
        internal static bool MuteAudio = false;   // 由配置 Advanced/CurtainMuteAudio 决定，默认不动主音量

        /// <summary>黑幕期间是否丢掉一次性音效（配置 Advanced/CurtainMuteEffects，默认开）。
        /// 读档是重建：游戏会在还原过程中给塔补升级/建造音效，那时画面还全黑，
        /// 玩家听到的就是「黑幕里冒出一声塔升级音」（cris 说的"上本的声音"）。</summary>
        internal static bool BlockSfxDuringCurtain = true;
        static int _blockedSfx;
        static float _blockedLogAt = -1f;

        internal static void CountBlockedSfx(AudioType type)
        {
            _blockedSfx++;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _blockedLogAt < 1f) return;
            _blockedLogAt = now;
            ModLog.I("[幕布] 黑幕期间丢掉音效 " + _blockedSfx + " 次（最近一次 " + type + "）");
        }

        internal static void ResetBlockedSfx()
        {
            if (_blockedSfx > 0) ModLog.I("[幕布] 黑幕期间共丢掉音效 " + _blockedSfx + " 次");
            _blockedSfx = 0;
            _blockedLogAt = -1f;
        }
        static float _prevVolume = -1f;

        internal static bool Visible { get { return _root != null; } }

        // AudioListener 在 UnityEngine.AudioModule 里，工程没引那个程序集，走反射最省事。
        static System.Reflection.PropertyInfo _volProp;
        static System.Reflection.PropertyInfo VolProp
        {
            get
            {
                if (_volProp == null)
                {
                    var t = System.Type.GetType("UnityEngine.AudioListener, UnityEngine.AudioModule");
                    if (t != null) _volProp = t.GetProperty("volume", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                }
                return _volProp;
            }
        }

        static float GetVolume()
        {
            var p = VolProp;
            if (p == null) return -1f;
            try { return (float)p.GetValue(null, null); } catch { return -1f; }
        }

        static void SetVolume(float v)
        {
            // ★ 配置里没开"读档静音"就一根手指都别碰主音量。
            //   以前这里没有这道闸，Tick 在"等淡出/保持"期间无条件 SetVolume(0)，
            //   而 _prevVolume 只有在 MuteAudio=true 时才记 —— 于是主音量被压到 0 之后永远没人恢复，
            //   玩家听到的就是「音乐音效全没了、相当于完全静音」（cris 报的那条）。
            if (!MuteAudio) return;
            var p = VolProp;
            if (p == null) return;
            try { p.SetValue(null, v, null); } catch { }
        }

        static void RestoreVolumeAndSfx() { RestoreVolume(); ResetBlockedSfx(); }

        static void RestoreVolume()
        {
            if (_prevVolume < 0f) return;
            // 恢复这条不走 MuteAudio 闸：即使中途把配置关了，也得把之前压下去的音量还回去
            var p = VolProp;
            if (p != null) { try { p.SetValue(null, _prevVolume, null); } catch { } }
            ModLog.I("[幕布] 音量恢复 → " + _prevVolume.ToString("0.##"));
            _prevVolume = -1f;
        }

        /// <summary>主音量自愈：我们没开静音、幕布也没拉起来，但主音量是 0 ⇒ 说明被别人（旧版本或别的插件）压过，恢复成 1。
        /// 已经在外面被静音的玩家，更新后进一次关卡就自动有声。</summary>
        internal static bool RepairMasterVolumeIfSilent()
        {
            if (MuteAudio || _root != null) return false;
            float v = GetVolume();
            if (v < 0f || v > 0.01f) return false;
            SetVolume(1f);
            try
            {
                var p = VolProp;
                if (p != null) p.SetValue(null, 1f, null);   // SetVolume 现在带 MuteAudio 闸，这里直接写
            }
            catch { }
            ModLog.W("[音频] 主音量(AudioListener.volume)是 0 而我们没开静音 ⇒ 恢复成 1（否则整盘无声）");
            return true;
        }

        static void Ensure()
        {
            if (_root != null) return;
            ModLog.I("[幕布] 建立 (sortingOrder=32000)");
            _root = new GameObject("LevelSaveCurtain");
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            _group = _root.AddComponent<CanvasGroup>();
            _group.blocksRaycasts = true;
            _group.interactable = false;

            var img = new GameObject("black");
            img.transform.SetParent(_root.transform, false);
            var image = img.AddComponent<Image>();
            image.color = new Color(0.106f, 0.106f, 0.106f, 1f);   // 跟游戏 defaultFadeColor(27,27,27) 一致
            var rt = img.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            // 读档要 2 秒多（大部分是游戏自己重载关卡），纯黑幕看起来像卡死。
            // 给一句话当"还活着"的证据：文字用游戏自带字体，字号按屏幕高度算。
            try
            {
                var tgo = new GameObject("hint");
                tgo.transform.SetParent(_root.transform, false);
                var tmp = tgo.AddComponent<TMPro.TextMeshProUGUI>();
                tmp.text = "读档中…";
                tmp.alignment = TMPro.TextAlignmentOptions.Center;
                tmp.color = new Color(0.72f, 0.72f, 0.72f, 1f);
                tmp.fontSize = 34f;
                tmp.raycastTarget = false;
                var trt = tgo.GetComponent<RectTransform>();
                trt.anchorMin = new Vector2(0.5f, 0.5f);
                trt.anchorMax = new Vector2(0.5f, 0.5f);
                trt.pivot = new Vector2(0.5f, 0.5f);
                trt.sizeDelta = new Vector2(600f, 60f);
                trt.anchoredPosition = new Vector2(0f, -40f);
                _hint = tmp;
                ModLog.I("[幕布] 提示文字「读档中…」已建");
            }
            catch (System.Exception e) { ModLog.W("[幕布] 提示文字建不出来: " + e.Message); }
        }

        static TMPro.TextMeshProUGUI _hint;

        internal static void Show()
        {
            Ensure();
            _hideAt = -1f;
            _shownAt = Time.realtimeSinceStartup;
            _group.alpha = 1f;
            _group.blocksRaycasts = true;
            if (MuteAudio && _prevVolume < 0f)
            {
                _prevVolume = GetVolume();
                SetVolume(0f);      // 读档期间的建造音/升级音/揭幕音一律掐掉
                ModLog.I("[幕布] 拉起（音量 " + _prevVolume.ToString("0.##") + " → 0）");
            }
        }

        /// <summary>推迟一点再撤幕：给"读档后头一两秒游戏会把时间条拉满"留出遮盖，
        /// 玩家看不到那一下闪；代价只是多黑 1 秒多。</summary>
        internal static void HideLater(float delay, float duration)
        {
            if (_root == null) { RestoreVolume(); return; }
            _pendingHideAt = Time.realtimeSinceStartup + Mathf.Max(0f, delay);
            _pendingFadeDur = Mathf.Max(0.01f, duration);
            ModLog.I($"[幕布] 保持 {delay:0.##}s 再淡出 {duration:0.##}s");
        }

        static float _pendingHideAt = -1f;
        static float _pendingFadeDur = 0.15f;

        internal static void Hide(float duration)
        {
            if (_root == null) { RestoreVolume(); return; }
            _fadeDur = Mathf.Max(0.01f, duration);
            _hideAt = Time.realtimeSinceStartup;
            ModLog.I("[幕布] 淡出开始 (" + _fadeDur.ToString("0.##") + "s)");
            _group.blocksRaycasts = false;
        }

        internal static void Tick()
        {
            if (_root == null) return;
            if (_pendingHideAt > 0f && Time.realtimeSinceStartup >= _pendingHideAt)
            {
                _pendingHideAt = -1f;
                Hide(_pendingFadeDur);
            }
            if (_hideAt < 0f)
            {
                if (_pendingHideAt > 0f) { SetVolume(0f); return; }   // 正在"故意多盖一会儿"，别让保险丝抢
                if (_shownAt > 0f && Time.realtimeSinceStartup - _shownAt > FuseSeconds)
                {
                    ModLog.W($"[幕布] 保险丝：拉起 {FuseSeconds:0}s 还没淡出（读档流程可能卡住），强制撤幕");
                    Hide(0.4f);
                    return;
                }
                SetVolume(0f);   // 游戏载入途中会自己把音量调回来，一直按住
                return;
            }
            float t = (Time.realtimeSinceStartup - _hideAt) / _fadeDur;
            if (t >= 1f)
            {
                Object.Destroy(_root);
                _root = null;
                _group = null;
                _hideAt = -1f;
                _shownAt = -1f;
                RestoreVolumeAndSfx();
                return;
            }
            if (_group != null) _group.alpha = 1f - t;
        }
    }
}
