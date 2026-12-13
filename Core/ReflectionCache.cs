using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class ReflectionCache
    {
        // ===== Tower =====
        public static readonly AccessTools.FieldRef<Tower, int> Tower_Level
            = AccessTools.FieldRefAccess<Tower, int>("level");
        public static readonly AccessTools.FieldRef<Tower, TowerRepackType> Tower_Repack
            = AccessTools.FieldRefAccess<Tower, TowerRepackType>("reapckType");
        public static readonly AccessTools.FieldRef<Tower, int> Tower_Health
            = AccessTools.FieldRefAccess<Tower, int>("health");
        public static readonly AccessTools.FieldRef<Tower, int> Tower_MaxHpBonus
            = AccessTools.FieldRefAccess<Tower, int>("maxHealthEncrease");
        public static readonly AccessTools.FieldRef<Tower, int> Tower_MoneyCost
            = AccessTools.FieldRefAccess<Tower, int>("totalMoneylCost");
        public static readonly AccessTools.FieldRef<Tower, int> Tower_RockCost
            = AccessTools.FieldRefAccess<Tower, int>("totalRocklCost");
        public static readonly AccessTools.FieldRef<Tower, TowerActiveState> Tower_ActiveState
            = AccessTools.FieldRefAccess<Tower, TowerActiveState>("towerActiveState");
        public static readonly AccessTools.FieldRef<Tower, float> Tower_Invincible
            = AccessTools.FieldRefAccess<Tower, float>("invincibleTime");
        public static readonly AccessTools.FieldRef<Tower, float> Tower_AtkCd
            = AccessTools.FieldRefAccess<Tower, float>("attackCooldown");
        public static readonly AccessTools.FieldRef<Tower, float> Tower_StateTime
            = AccessTools.FieldRefAccess<Tower, float>("stateTime");
        public static void SetTowerStateTime(Tower t, float v) { Tower_StateTime(t) = v; }
        public static readonly AccessTools.FieldRef<Tower, Transform> Tower_LockTarget
            = AccessTools.FieldRefAccess<Tower, Transform>("lockTarget");
        public static readonly AccessTools.FieldRef<Tower, List<UpgradeData>> Tower_History
            = AccessTools.FieldRefAccess<Tower, List<UpgradeData>>("historyUpgradeList");
        public static readonly AccessTools.FieldRef<Tower, List<CurrentTowerState>> Tower_States
            = AccessTools.FieldRefAccess<Tower, List<CurrentTowerState>>("currentStateList");

        // ===== Enemy =====
        public static readonly AccessTools.FieldRef<Enemy, int> Enemy_Health
            = AccessTools.FieldRefAccess<Enemy, int>("health");
        public static readonly AccessTools.FieldRef<Enemy, int> Enemy_MaxHp
            = AccessTools.FieldRefAccess<Enemy, int>("maxHealth");
        public static readonly AccessTools.FieldRef<Enemy, float> Enemy_SpeedMul
            = AccessTools.FieldRefAccess<Enemy, float>("speedMulRate");
        public static readonly AccessTools.FieldRef<Enemy, float> Enemy_Invincible
            = AccessTools.FieldRefAccess<Enemy, float>("invincibleTime");
        public static readonly AccessTools.FieldRef<Enemy, int> Enemy_PathIdx
            = AccessTools.FieldRefAccess<Enemy, int>("currentCount");
        public static readonly AccessTools.FieldRef<Enemy, Vector3> Enemy_Target
            = AccessTools.FieldRefAccess<Enemy, Vector3>("targetPosition");
        // targetList / currentCount 是 internal，外部程序集只能用反射访问
        public static readonly AccessTools.FieldRef<Enemy, List<TargetPosition>> Enemy_TargetList
            = AccessTools.FieldRefAccess<Enemy, List<TargetPosition>>("targetList");
        // 游戏代码用的是这个 protected 缓存字段，不是 GetComponent（Enemy.cs:10 / :111）
        public static readonly AccessTools.FieldRef<Enemy, Rigidbody2D> Enemy_RB
            = AccessTools.FieldRefAccess<Enemy, Rigidbody2D>("rigidbody2D");

        // ===== Bullet =====
        public static readonly AccessTools.FieldRef<Bullet, Tower> Bullet_Tower
            = AccessTools.FieldRefAccess<Bullet, Tower>("tower1");
        public static readonly AccessTools.FieldRef<Bullet, EnemyStateData_SO> Bullet_EnemyState
            = AccessTools.FieldRefAccess<Bullet, EnemyStateData_SO>("enemyState");
        public static readonly AccessTools.FieldRef<Bullet, float> Bullet_StateTime
            = AccessTools.FieldRefAccess<Bullet, float>("stateTime");

        // ===== LevelTimeManager =====
        public static readonly AccessTools.FieldRef<LevelTimeManager, int> Time_Day
            = AccessTools.FieldRefAccess<LevelTimeManager, int>("currentDay");
        public static readonly AccessTools.FieldRef<LevelTimeManager, float> Time_Second
            = AccessTools.FieldRefAccess<LevelTimeManager, float>("currentSecond");
        public static readonly AccessTools.FieldRef<LevelTimeManager, TimeState> Time_State
            = AccessTools.FieldRefAccess<LevelTimeManager, TimeState>("timeState");

        // ===== LevelSpawnManager =====
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_PerWave
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("spawnStrengthPerWave");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_Mul
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("spawnStrengthMulRate");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, int> Spawn_WaveCount
            = AccessTools.FieldRefAccess<LevelSpawnManager, int>("eveningWaveCount");
        // 关卡数据：全关敌人 prefab 都在 enemySpawnDataList 里，不依赖当前时间状态
        public static readonly AccessTools.FieldRef<LevelSpawnManager, LevelData_SO> Spawn_LevelData
            = AccessTools.FieldRefAccess<LevelSpawnManager, LevelData_SO>("levelData");

        // ===== 波次刷新状态（v3）=====
        // waveCooldown 是「距下一波还有多久」的倒计时。不存它 ⇒ 读档后从 0 起算，
        // 要等满一个完整冷却间隔才刷下一波，表现就是「敌人等了老半天才出来」。
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_WaveCooldown
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("waveCooldown");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, bool> Spawn_FirstWave
            = AccessTools.FieldRefAccess<LevelSpawnManager, bool>("firstWave");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_Strength
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("spawnStrength");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_LevelStrength
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("levelStrength");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_LevelPerWave
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("levelStrengthPerWave");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, int> Spawn_Day
            = AccessTools.FieldRefAccess<LevelSpawnManager, int>("currentDay");
        public static readonly AccessTools.FieldRef<LevelSpawnManager, TimeState> Spawn_TimeState
            = AccessTools.FieldRefAccess<LevelSpawnManager, TimeState>("currentTimeState");

        // ===== 刷怪开关与血量倍率（v4）=====
        // levelStart=false 时 SpawnEnemyUpdate 直接 return —— 一个敌人都不刷。
        public static readonly AccessTools.FieldRef<LevelSpawnManager, bool> Spawn_LevelStart
            = AccessTools.FieldRefAccess<LevelSpawnManager, bool>("levelStart");
        // hpExtraMulRate 参与敌人血量计算（难度/词条类 mod 会改它）。
        public static readonly AccessTools.FieldRef<LevelSpawnManager, float> Spawn_HpMul
            = AccessTools.FieldRefAccess<LevelSpawnManager, float>("hpExtraMulRate");

        // ===== LevelBuffEventManager =====
        // 直接写这两个字段来还原 buff，绕开 AddNewBuff —— 那个会触发 OnBuffEnter，
        // 天气字幕 / 横幅会被重放一遍。
        public static readonly AccessTools.FieldRef<LevelBuffEventManager, List<BuffType>> Buff_List
            = AccessTools.FieldRefAccess<LevelBuffEventManager, List<BuffType>>("currentBuffList");
        public static readonly AccessTools.FieldRef<LevelBuffEventManager, Dictionary<BuffType, Stack<float>>> Buff_Dict
            = AccessTools.FieldRefAccess<LevelBuffEventManager, Dictionary<BuffType, Stack<float>>>("buffTypeDict");

        // ===== WaitForSeconds =====
        // Unity 里 WaitForSeconds 的私有字段名是 m_Seconds（不是 seconds）
        public static readonly FieldInfo WaitForSeconds_Seconds
            = AccessTools.Field(typeof(WaitForSeconds), "m_Seconds");

        public static float GetWaitSeconds(WaitForSeconds w)
            => (float)(WaitForSeconds_Seconds?.GetValue(w) ?? 0f);
    }
}
