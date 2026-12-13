using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using LevelSaveMod.Core;
using UnityEngine;

namespace LevelSaveMod.Patches
{
    [HarmonyPatch]
    public static class CoroutineTrackerPatch
    {
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), new[] { typeof(IEnumerator) })]
        [HarmonyPrefix]
        static bool StartCoroutine_Prefix(MonoBehaviour __instance, IEnumerator routine, ref Coroutine __result)
        {
            if (!(__instance is Tower tower)) return true;
            if (routine == null) return true;

            var typeName = routine.GetType().Name;
            // 编译器为迭代器生成的类型名形如 "<Attack>d__47"，含尖括号是常态，
            // 所以只能用"名字里有 Attack"识别；ResumeRoutine 是我们自己的，排除。
            if (!typeName.Contains("Attack")) return true;
            if (typeName.Contains("ResumeRoutine")) return true;

            var tracker = tower.GetComponent<AttackTracker>()
                ?? tower.gameObject.AddComponent<AttackTracker>();
            tracker.Reset();
            tracker.InProgress = true;
            tracker.CoroutineStartTime = Time.time;

            // 读档（尤其是结算态读档）之后，聚光水晶这类塔的目标引用是空的：它的 Attack 协程
            // 每帧被重新 Start、每帧立刻 NRE。实测能把进程 CPU 拖满、日志刷到三千行。
            // 连续炸 3 次就把这门塔的 Attack 断掉（给它一个空协程占位，游戏仍拿到有效 Coroutine），
            // 只记一条日志 —— 塔只是不打人，不会再拖死整局。
            int tid = tower.GetInstanceID();
            int fails;
            if (_broken.Contains(tid))
            {
                __result = __instance.StartCoroutine(Empty());
                return false;
            }
            _failCount.TryGetValue(tid, out fails);
            if (fails >= 3)
            {
                _broken.Add(tid);
                ModLog.W("[协程] 塔 " + tower.GetType().Name + " 的 Attack 连续 " + fails
                    + " 次抛异常，已停止它的攻击协程（读档后目标引用多半是空的）");
                __result = __instance.StartCoroutine(Empty());
                return false;
            }

            __result = __instance.StartCoroutine(Wrap(routine, tracker, tower));
            return false;
        }

        static readonly HashSet<int> _broken = new HashSet<int>();
        static readonly Dictionary<int, int> _failCount = new Dictionary<int, int>();

        /// <summary>调试/驱动用：被断掉攻击的塔数量。</summary>
        internal static int BrokenCount { get { return _broken.Count; } }

        static IEnumerator Empty() { yield break; }

        /// <summary>读档成功时清掉"断开"记录，让塔重新有机会攻击。</summary>
        internal static void ResetBreaker() { _broken.Clear(); _failCount.Clear(); }

        static readonly Dictionary<string, float> _lastLogAt = new Dictionary<string, float>();
        static readonly Dictionary<string, int> _count = new Dictionary<string, int>();

        static IEnumerator Wrap(IEnumerator inner, AttackTracker tracker, Tower tower)
        {
            while (true)
            {
                object current;
                try
                {
                    if (!inner.MoveNext()) break;
                    current = inner.Current;
                }
                catch (System.Exception e)
                {
                    // 同一种协程每帧都炸时不能每帧写一行：实测一个 SpotlightCrystal.Attack 的 NRE
                    // 把日志撑到 2000 行，玩家侧看起来就是"卡住"。按类型名限流：首次即记，之后每 2 秒最多一条。
                    var key = inner.GetType().Name;
                    float now = Time.realtimeSinceStartup, lastAt;
                    int cnt;
                    _lastLogAt.TryGetValue(key, out lastAt);
                    _count.TryGetValue(key, out cnt);
                    cnt++;
                    _count[key] = cnt;
                    if (tower != null)
                    {
                        int tid = tower.GetInstanceID();
                        int fc;
                        _failCount.TryGetValue(tid, out fc);
                        _failCount[tid] = fc + 1;
                    }
                    if (lastAt <= 0f || now - lastAt >= 2f)
                    {
                        _lastLogAt[key] = now;
                        var st = e.StackTrace ?? "";
                        var lines = st.Split('\n');
                        string where = lines.Length > 0 ? lines[0].Trim() : "";
                        if (lines.Length > 1) where += " <- " + lines[1].Trim();
                        ModLog.W("协程异常（累计 " + cnt + " 次）: " + e.GetType().Name + ": " + e.Message + " | " + where);
                    }
                    break;
                }

                tracker.YieldCount++;
                tracker.LastYieldTime = Time.time;

                if (current is WaitForSeconds wfs)
                    tracker.ComboTimeAtYield = ReflectionCache.GetWaitSeconds(wfs);

                yield return current;
            }
            tracker.InProgress = false;
        }
    }
}
