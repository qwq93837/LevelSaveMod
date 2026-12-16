using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 探针敌人：继承 Enemy 但不属于原版、也没有任何预制体。
    /// 用它验证"自定义敌人（mod 那种没有预制体的）能不能进存档、能不能读回来"——
    /// 某种敌人本身在这版游戏里构造不出来（缺 EnemyVisual 类型），所以只能用同构替身验机制。
    /// </summary>
    public class ProbeEnemy : Enemy
    {
    }
}
