using UnityEngine;

namespace LevelSaveMod.Core
{
    public class AttackTracker : MonoBehaviour
    {
        public float CoroutineStartTime;
        public float LastYieldTime;
        public float ComboTimeAtYield;
        public int YieldCount;
        public bool InProgress;

        public void Reset()
        {
            CoroutineStartTime = Time.time;
            LastYieldTime = Time.time;
            ComboTimeAtYield = 0f;
            YieldCount = 0;
            InProgress = false;
        }
    }
}
