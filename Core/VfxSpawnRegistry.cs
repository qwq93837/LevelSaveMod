using System.Collections.Generic;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 记住"哪些物体是游戏通过 <c>VFXManager.InitVFX</c> 生成的一次性特效"。
    ///
    /// 为什么要记而不是靠名字猜：法术塔那个旋转十字架的 prefab 恰好和塔同名（damageVFX = 一个叫
    /// "WitchTower" 的 prefab），按名字做白名单会把场上的真塔一起算进来，也会漏掉其它同名特效。
    /// 于是在取池子对象 / 放特效这两个入口上打标记，只有真正由特效入口产生的实例才被存档收。
    /// </summary>
    public static class VfxSpawnRegistry
    {
        /// <summary>最近一次从池子里取出的对象（GetObject 的 Postfix 写，InitVFX 的 Postfix 读）。</summary>
        public static GameObject LastHooked;

        static readonly HashSet<int> _ids = new HashSet<int>();

        public static void Mark(GameObject go)
        {
            if (go == null) return;
            _ids.Add(go.GetInstanceID());
        }

        public static bool IsMarked(GameObject go)
        {
            return go != null && _ids.Contains(go.GetInstanceID());
        }

        /// <summary>场上被标记的"特效根"：自己带标记、父物体没标记的那些。</summary>
        public static List<GameObject> MarkedRoots()
        {
            var list = new List<GameObject>();
            if (_ids.Count == 0) return list;
            foreach (var t in Object.FindObjectsOfType<Transform>())
            {
                if (t == null) continue;
                var go = t.gameObject;
                if (!IsMarked(go)) continue;
                if (!go.activeInHierarchy) continue;
                var p = t.parent;
                if (p != null && IsMarked(p.gameObject)) continue;   // 只收根
                list.Add(go);
            }
            return list;
        }

        public static void Forget(GameObject go)
        {
            if (go != null) _ids.Remove(go.GetInstanceID());
        }
    }
}
