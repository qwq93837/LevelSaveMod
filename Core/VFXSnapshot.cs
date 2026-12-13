using System;
using System.Collections.Generic;

namespace LevelSaveMod.Core
{
    [Serializable]
    public class VFXInstance
    {
        public string PrefabName;

        /// <summary>这个 prefab 在 VFXConfig 里的位置（字段名 + 下标）。
        /// 读档时优先按它取 prefab —— 关卡重载后场景里的池子会整体重建，按名字找并不可靠。</summary>
        public string ConfigField;
        public int ConfigIndex = -1;

        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float ScaleX, ScaleY, ScaleZ;

        // ParticleSystem 状态
        public float Time;             // 播到第几秒
        public bool IsPlaying;
        public bool IsPaused;

        // 诊断：存档那一刻这个系统里有多少粒子、主模块时长多少
        public int ParticleCount;
        public float Duration;

        // AutoPushIntoPool 的剩余时间
        public float RemainingLife;
        public bool HasAutoPush;
    }

    [Serializable]
    public class LineVFXInstance
    {
        /// <summary>是哪一个连线 prefab（lineVFX / lineVFX2 / lineVFXEnemy …）。旧档为空 → 退回 lineVFX。</summary>
        public string PrefabName;

        public float StartX, StartY, StartZ;
        public float EndX, EndY, EndZ;
        public int Phrase;
        public float StartDelay;
        public float DisplayDuration;
        public float FadeInDuration;
        public float FadeOutDuration;
        // LineRenderer 当前的渐变颜色（进行到一半时）
        public float R1, G1, B1, A1;
        public float R2, G2, B2, A2;
    }

    [Serializable]
    public class ScreenVFXState
    {
        public float FadeAlpha;
        public float FadeR, FadeG, FadeB, FadeA;

        public float FlashAlpha;
        public float FlashR, FlashG, FlashB, FlashA;

        public float FairyAlpha;
    }
}
