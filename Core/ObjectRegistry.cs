using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 全局对象 ID 表。
    /// 保存阶段：注册 场景对象 → ID
    /// 读档阶段：注册 ID → 重建的对象
    /// </summary>
    public static class ObjectRegistry
    {
        // Unity 对象的 == 被重载过，必须用引用比较
        class RefComparer : IEqualityComparer<Object>
        {
            public new bool Equals(Object a, Object b) => ReferenceEquals(a, b);
            public int GetHashCode(Object o) => RuntimeHelpers.GetHashCode(o);
        }

        static Dictionary<Object, int> _saveMap;
        // ★ 按"物体"分配 ID：同一个 GameObject 上的 组件 / gameObject / transform 共用同一个 ID。
        //   为什么必须共用：Tower.lockTarget 是 Transform 字段，它指向敌人身上的 transform。
        //   以前组件、gameObject、transform 各拿一个号，而读档时只登记了"组件"那一个号 ⇒
        //   Transform 引用查不到 ⇒ 变成空/错绑（实测 lockTarget 被 RefillComponentRefs 绑成了塔自己，
        //   Tower.Update 里 lockTarget.GetComponent<Enemy>() 拿到 null ⇒ 每帧空引用 + 塔永不开火 + 没有子弹）。
        static Dictionary<GameObject, int> _goMap;
        static Dictionary<int, object> _loadMap;

        /// <summary>
        /// 存档结束后把"对象 → ID"两张表丢掉。它们持有整关的塔/敌/弹/Transform 引用，
        /// 存档后一直挂着就等于把上一关的对象拖过场景卸载 —— 实测装了塔配置编辑器的实例里，
        /// 存过一次档、之后再重载关卡就会 0xC0000005。存档已经写完，这两张表没有用处。
        /// </summary>
        internal static bool ReleaseAfterSave = true;

        public static void ReleaseCaptureMaps()
        {
            _saveMap = null;
            _goMap = null;
        }
        static int _nextId;

        // ---------- 保存阶段 ----------

        public static void BeginCapture()
        {
            _saveMap = new Dictionary<Object, int>(new RefComparer());
            _goMap = new Dictionary<GameObject, int>();
            _nextId = 1;

            // 预扫描：给所有"可被引用"的对象分配 ID
            // 顺序很重要：先父后子，让子弹能引用塔
            PreScan<Tower>();
            PreScan<Enemy>();
            PreScan<EnemyWall>();   // 保险：EnemyWall 继承 Enemy，但可能被单独引用
            PreScan<Bullet>();
            PreScan<EnemySpawnpoint>();
            PreScan<TargetPosition>();
        }

        /// <summary>
        /// 预扫描分配 ID。**按稳定键排序后再分配**：ID 是"第几个被登记"的序号，
        /// 如果按 FindObjectsOfType 的返回顺序（= 场景创建顺序）分配，那么"存档时的场景"和
        /// "还原后的场景"同样内容也会拿到不同 ID，逐字段比对就会出现整片
        /// $.SceneMods[*].Fields.RefId 15→32 这种假差异（实测 301 处）。
        /// 排序键用 名字 + 坐标（两位小数），与创建顺序无关。
        /// </summary>
        static void PreScan<T>() where T : Component
        {
            var list = new List<T>(Object.FindObjectsOfType<T>());
            list.RemoveAll(c => c == null);
            list.Sort((a, b) => string.CompareOrdinal(SortKey(a), SortKey(b)));
            foreach (var c in list)
            {
                Assign(c);
                Assign(c.gameObject);
                Assign(c.transform);
            }
        }

        static string SortKey(Component c)
        {
            try
            {
                var t = c.transform;
                var v = t.position;
                return c.GetType().Name + "|" + c.gameObject.name + "|"
                     + v.x.ToString("0.00") + "|" + v.y.ToString("0.00") + "|" + v.z.ToString("0.00")
                     + "|" + (t.parent != null ? t.GetSiblingIndex().ToString() : "0");
            }
            catch { return c != null ? c.GetType().Name : "?"; }
        }

        static GameObject GoOf(Object obj)
        {
            var go = obj as GameObject;
            if (go != null) return go;
            var c = obj as Component;
            return c != null ? c.gameObject : null;
        }

        public static int Assign(Object obj)
        {
            if (obj == null) return 0;
            if (TryGetId(obj, out int existing)) return existing;

            int id = _nextId++;
            var go = GoOf(obj);
            if (go != null)
            {
                if (_goMap == null) _goMap = new Dictionary<GameObject, int>();
                _goMap[go] = id;
            }
            else
            {
                if (_saveMap == null) _saveMap = new Dictionary<Object, int>(new RefComparer());
                _saveMap[obj] = id;
            }
            return id;
        }

        public static bool TryGetId(Object obj, out int id)
        {
            id = 0;
            if (obj == null) return false;

            var go = GoOf(obj);
            if (go != null && _goMap != null && _goMap.TryGetValue(go, out id)) return true;
            if (_saveMap != null && _saveMap.TryGetValue(obj, out id)) return true;
            return false;
        }

        // ---------- 读档阶段 ----------

        public static void BeginRestore()
        {
            _loadMap = new Dictionary<int, object>();
        }

        public static void RegisterLoaded(int id, object obj)
        {
            if (_loadMap == null || id <= 0 || obj == null) return;
            _loadMap[id] = obj;
        }

        /// <summary>
        /// 按 ID 取回对象；ID 是"按物体"分配的，所以同一个 ID 可以要组件、gameObject 或 transform。
        /// </summary>
        public static object Resolve(int id, System.Type expected = null)
        {
            if (_loadMap == null || id <= 0) return null;
            if (!_loadMap.TryGetValue(id, out var o) || o == null) return null;
            if (expected == null || expected.IsInstanceOfType(o)) return o;

            if (o is Component c)
            {
                if (expected == typeof(Transform)) return c.transform;
                if (expected == typeof(GameObject)) return c.gameObject;
                var same = c.gameObject.GetComponent(expected);
                if (same != null) return same;
            }
            else if (o is GameObject g)
            {
                if (expected == typeof(Transform)) return g.transform;
                if (typeof(Component).IsAssignableFrom(expected)) return g.GetComponent(expected);
            }
            return null;
        }
    }
}
