using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 场上状态体检（F8）。只读，不改任何东西：用来回答"读档后这局到底还在不在打、倍速档位对不对"——
    /// 塔在什么状态、冷却还剩多少、敌人血量总和有没有在掉、时间按钮亮的是哪一档。
    /// </summary>
    public static class LiveDiag
    {
        static readonly FieldInfo _lockTarget = AccessTools.Field(typeof(Tower), "lockTarget");

        static readonly AccessTools.FieldRef<LevelSpawnManager, List<GameObject>> _spawnEnemyList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<GameObject>>("enemySpawnList");
        static readonly AccessTools.FieldRef<LevelSpawnManager, List<EnemySpawnpoint>> _spawnPointList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<EnemySpawnpoint>>("enemySpawnpointList");
        static readonly AccessTools.FieldRef<LevelSpawnManager, List<EnemySpawnpoint>> _levelPointList =
            AccessTools.FieldRefAccess<LevelSpawnManager, List<EnemySpawnpoint>>("levelSpawnpointList");
        static readonly AccessTools.FieldRef<LevelSpawnManager, bool> _spawnLevelStart =
            AccessTools.FieldRefAccess<LevelSpawnManager, bool>("levelStart");

        static readonly List<(float at, string tag)> _queue = new List<(float, string)>();

        /// <summary>过一会儿自动打一次体检（用来抓"还原完几秒后状态被别人改掉"）。</summary>
        public static void After(float delay, string tag)
        {
            _queue.Add((Time.realtimeSinceStartup + delay, tag));
        }

        public static void Tick()
        {
            if (_queue.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (_queue[i].at > now) continue;
                var tag = _queue[i].tag;
                _queue.RemoveAt(i);
                Dump(tag);
            }
        }

        static string AlphaOf(Transform root, string child)
        {
            try
            {
                if (root == null) return "-";
                var tr = child == null ? root : root.Find(child);
                var sr = tr != null ? tr.GetComponent<SpriteRenderer>() : null;
                return sr == null ? "-" : sr.color.a.ToString("0.00");
            }
            catch { return "-"; }
        }

        public static void Dump(string tag)
        {
            var sb = new StringBuilder();
            try
            {
                var ls = Singleton<LevelStateManager>.Instance;
                var towers = UnityEngine.Object.FindObjectsOfType<Tower>();
                var enemies = UnityEngine.Object.FindObjectsOfType<Enemy>();
                var bullets = UnityEngine.Object.FindObjectsOfType<Bullet>();
                int psTotal = 0, psAlive = 0;
                foreach (var ps in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
                {
                    if (ps == null || !ps.gameObject.activeInHierarchy) continue;
                    psTotal++;
                    if (ps.particleCount > 0) psAlive++;
                }

                long hpSum = 0; int hpMin = int.MaxValue;
                foreach (var e in enemies)
                {
                    if (e == null) continue;
                    var h = e.Health;
                    hpSum += h;
                    if (h < hpMin) hpMin = h;
                }
                if (hpMin == int.MaxValue) hpMin = 0;

                sb.Append($"[场上:{tag}] timeScale={Time.timeScale:0.##} 关卡状态={(ls != null ? ls.CurrentLevelState.ToString() : "?")}" +
                          $"｜塔{CountActive(towers)} 敌{CountActive(enemies)} 弹{CountActive(bullets)}｜敌血合计={hpSum} 最低={hpMin}" +
                          $"｜粒子系统 {psAlive}/{psTotal}");

                var sm = Singleton<LevelSpawnManager>.Instance;
                if (sm != null)
                {
                    var spawnEnemies = _spawnEnemyList(sm);
                    var spawnPoints = _spawnPointList(sm);
                    var allPoints = _levelPointList(sm);
                    sb.Append($"\n  刷怪：levelStart={_spawnLevelStart(sm)} 敌人表={spawnEnemies?.Count ?? -1} 出生点表={spawnPoints?.Count ?? -1}" +
                              $" 全关出生点={allPoints?.Count ?? -1} 冷却={ReflectionCache.Spawn_WaveCooldown(sm):0.00}" +
                              $" 第{ReflectionCache.Spawn_Day(sm) + 1}天 {ReflectionCache.Spawn_TimeState(sm)}" +
                              $" 首波={ReflectionCache.Spawn_FirstWave(sm)} 强度={ReflectionCache.Spawn_Strength(sm):0.00}/{ReflectionCache.Spawn_PerWave(sm):0.00}" +
                              $" 傍晚波={ReflectionCache.Spawn_WaveCount(sm)}");
                }
                var tm = Singleton<LevelTimeManager>.Instance;
                if (tm != null)
                    sb.Append($"\n  时间：第{ReflectionCache.Time_Day(tm) + 1}天 {ReflectionCache.Time_State(tm)} 秒={ReflectionCache.Time_Second(tm):0.0}");

                var tsc = UnityEngine.Object.FindObjectOfType<TimeScaleController>();
                if (tsc != null && tsc.buttons != null)
                {
                    var flags = new List<string>();
                    for (int i = 0; i < tsc.buttons.Length; i++)
                        flags.Add(tsc.buttons[i] == null ? "?" : (tsc.buttons[i].interactable ? "可点" : "亮"));
                    sb.Append($"\n  时间按钮：当前档={tsc.GetCurrentIndex()} 常态档={tsc.indexOfNormal}" +
                              $" 档位=[{string.Join(",", tsc.scales?.Select(s => s.ToString("0.##")) ?? new string[0])}]" +
                              $" 按钮=[{string.Join(" ", flags)}]");
                }

                int shown = 0;
                foreach (var t in towers)
                {
                    if (t == null || !t.gameObject.activeInHierarchy) continue;
                    if (shown++ >= 8) break;
                    string target = "-";
                    try
                    {
                        var lt = _lockTarget?.GetValue(t) as Transform;
                        if (lt == null) target = "无";
                        else
                        {
                            // 目标带上层/状态/血量：治疗族按层筛目标，尸体与活塔的差别只在层上，
                            // 光看名字分不出"锁定了一具尸体"还是"锁了同格里的活塔"。
                            string st = "?", hp = "?";
                            var ltw = lt.GetComponent<Tower>();
                            var lte = ltw == null ? lt.GetComponent<Enemy>() : null;
                            if (ltw != null) { st = ltw.TowerActiveState.ToString(); hp = ltw.Health + "/" + ltw.MaxHealth; }
                            else if (lte != null) hp = "敌";
                            target = $"{lt.name}[层={lt.gameObject.layer} 态={st} 血={hp}]";
                        }
                    }
                    catch { }
                    int atkLayer = (t.TowerData != null) ? t.TowerData.attackLayer.value : -1;
                    // 死亡淡出用的是 Tower.Awake 里缓存的 Icon/IconOutline/根三个 SpriteRenderer。
                    // 这里按名字取当前子物体，直接看"玩家看到的那三个"各自是多少 alpha。
                    string icons = AlphaOf(t.transform, "Icon") + "/" + AlphaOf(t.transform, "IconOutline") + "/" + AlphaOf(t.transform, null);
                    sb.Append($"\n  · {t.name} {t.TowerActiveState} 冷却={t.AttackCooldown:0.00}/{t.AttackTime:0.00}" +
                              $" 层={t.gameObject.layer} 血={t.Health}/{t.MaxHealth} 攻层={atkLayer}" +
                              $" 图标={icons} canAttack={(t.TowerData != null && t.TowerData.canAttack)} 目标={target} 位置=({t.transform.position.x:0.##},{t.transform.position.y:0.##})");
                }
            }
            catch (Exception e) { sb.Append("\n  [诊断失败] " + e.Message); }
            ModLog.I(sb.ToString());
        }

        static int CountActive<T>(T[] arr) where T : Component
        {
            int n = 0;
            foreach (var c in arr) if (c != null && c.gameObject.activeInHierarchy) n++;
            return n;
        }
    }
}
