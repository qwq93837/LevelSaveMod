using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 存别的 mod「挂在塔上但不挂在 Tower 组件上」的自定义数据。
    /// 某个第三方 mod 把每座塔的 升级历史 / 冷却 / 范围 放在 某个自定义数据类 里，
    /// 由它自己的静态缓存以 Tower 为键托管 —— 顺着 Tower 的字段是找不到的，实例 ID 跨关卡也会失配。
    /// 所以这里按「预制体名 + 世界位置」存，读档后再用对方提供的
    /// 塔自定义数据恢复类.恢复塔自定义数据(Tower, 数据) 挂回去。
    /// 只存值字段白名单：节点字典（里面有 Sprite / 条件基类引用，且对方会按配置重建）一律不存。
    /// </summary>
    public static class ModTowerDataIO
    {
        internal static bool Enabled = true;

        static readonly string[] FieldWhitelist =
        {
            "升级历史",
            "最小攻击范围",
            "基础最小攻击范围",
            "塔自恢复冷却",
            "金币生产冷却",
            "水晶生产冷却",
            "雷暴等级",
            "雷暴剩余时间",
            "_自定义标记",
        };

        static Type _dataType;
        static MethodInfo _getData;
        static MethodInfo _applyData;
        static bool _probed;

        static void Probe()
        {
            if (_probed) return;
            _probed = true;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var an = asm.GetName().Name ?? "";
                    if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx")
                        || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono") || an.StartsWith("I2") || an.StartsWith("DG.")
                        || an.StartsWith("Assembly-CSharp") || an.StartsWith("LevelSaveMod")) continue;
                    Type[] ts;
                    try { ts = asm.GetTypes(); } catch (Exception) { continue; }
                    foreach (var t in ts)
                    {
                        if (t == null) continue;
                        if (t.Name == "塔预制体类")
                        {
                            var m = t.GetMethod("获取塔自定义数据", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                            if (m != null && m.GetParameters().Length == 1) _getData = m;
                        }
                        else if (t.Name == "塔自定义数据恢复类")
                        {
                            foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                            {
                                if (m.Name != "恢复塔自定义数据") continue;
                                var ps = m.GetParameters();
                                if (ps.Length == 2 && ps[0].ParameterType == typeof(Tower)) { _applyData = m; break; }
                                if (ps.Length == 2 && ps[0].ParameterType == typeof(string)) { _applyData = m; break; }
                            }
                        }
                    }
                }
                if (_getData != null)
                {
                    var ps = _getData.GetParameters();
                    _dataType = ps.Length > 0 ? ps[0].ParameterType.IsGenericType ? null : _getData.ReturnType : _getData.ReturnType;
                }
                ModLog.I("[mod塔数据] 探测 取自定义数据=" + (_getData != null) + " 恢复接口=" + (_applyData != null) + " 数据类=" + (_dataType != null ? _dataType.Name : "-"));
            }
            catch (Exception e) { ModLog.W("[mod塔数据] 探测异常 " + e.GetType().Name + " " + e.Message); }
        }

        internal static bool Available { get { Probe(); return _getData != null && _dataType != null; } }

        static object GetData(Tower t)
        {
            if (_getData == null || t == null) return null;
            try { return _getData.Invoke(null, new object[] { t }); } catch { return null; }
        }

        public static void Capture(Snapshot snap)
        {
            if (!Enabled || snap == null) return;
            if (!Available) return;
            int n = 0, hidden = 0;
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null) continue;
                try
                {
                    var data = GetData(t);
                    if (data == null) continue;
                    var vs = CaptureWhitelisted(data);
                    if (vs == null || vs.Items.Count == 0) continue;
                    var p = t.transform.position;
                    // 隐藏克隆（某个第三方 mod 把太阳塔预制体实例化到 (9999,9999) 当模板）不存：
                    // 那是运行期产物，读档后必然换实例，存下来只会变成"找不到塔"的噪声。
                    if (Mathf.Abs(p.x) > 1000f || Mathf.Abs(p.y) > 1000f) { hidden++; continue; }
                    snap.ModTowerData.Add(new ModTowerDataSnap
                    {
                        PrefabName = t.TowerData != null && !string.IsNullOrEmpty(t.TowerData.towerName) ? t.TowerData.towerName : t.name,
                        X = p.x, Y = p.y, Z = p.z,
                        Data = vs,
                    });
                    n++;
                }
                catch (Exception e) { ModLog.W("[mod塔数据] 采集一座塔失败 " + e.GetType().Name + " " + e.Message); }
            }
            if (n > 0 || hidden > 0) ModLog.I("[mod塔数据] 采集 " + n + " 座塔的自定义数据（跳过隐藏克隆 " + hidden + " 个）");
        }

        static ValueSnap CaptureWhitelisted(object data)
        {
            var vs = new ValueSnap { Kind = VKind.Complex, TypeName = data.GetType().AssemblyQualifiedName };
            var t = data.GetType();
            foreach (var name in FieldWhitelist)
            {
                FieldInfo f = null;
                for (var c = t; c != null && f == null; c = c.BaseType)
                    f = c.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) continue;
                object val;
                try { val = f.GetValue(data); } catch { continue; }
                if (val == null) continue;
                if (f.FieldType.IsValueType && Convert.ToDouble(val) == 0d && name != "_自定义标记") continue;
                ValueSnap sv;
                try { sv = UniversalSerializer.Capture(val); } catch { continue; }
                if (sv == null || sv.Kind == VKind.Skip) continue;
                vs.Names.Add(name);
                vs.Items.Add(sv);
            }
            return vs;
        }

        public static void Apply(List<ModTowerDataSnap> list)
        {
            if (!Enabled || list == null || list.Count == 0) return;
            if (!Available) { ModLog.W("[mod塔数据] 有 " + list.Count + " 条数据，但找不到编辑器的取数接口，跳过"); return; }
            int ok = 0, miss = 0;
            foreach (var e in list)
            {
                try
                {
                    var tower = FindTower(e);
                    if (tower == null)
                    {
                        miss++;
                        ModLog.W("[mod塔数据] 没匹配上: 名=" + e.PrefabName + " 位=(" + e.X.ToString("0.##") + "," + e.Y.ToString("0.##") + ")");
                        var diag = Diagnose(e);
                        if (!string.IsNullOrEmpty(diag)) ModLog.W("[mod塔数据] 诊断定位:\n" + diag);
                        continue;
                    }
                    var data = GetData(tower);
                    if (data == null) { miss++; continue; }
                    UniversalSerializer.Restore(data, e.Data);
                    // 回读校验：写进去了没有（区分「没写进去」和「写进去后被对方清掉」）
                    int back = -1;
                    try
                    {
                        var hf = data.GetType().GetField("升级历史", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (hf != null)
                        {
                            var hv = hf.GetValue(data);
                            var cp = hv != null ? hv.GetType().GetProperty("Count") : null;
                            if (cp != null) back = (int)cp.GetValue(hv);
                            else back = hv == null ? 0 : -2;
                        }
                    }
                    catch { }
                    if (back > 0) ModLog.I("[mod塔数据] 写入回读 " + e.PrefabName + " 升级历史=" + back + " 对象=" + data.GetHashCode());
                    if (_applyData != null)
                    {
                        var ps = _applyData.GetParameters();
                        try
                        {
                            object ret = ps[0].ParameterType == typeof(Tower)
                                ? _applyData.Invoke(null, new object[] { tower, data })
                                : _applyData.Invoke(null, new object[] { e.PrefabName, new Vector3(e.X, e.Y, e.Z), data });
                            if (ret is bool && !(bool)ret) miss++;
                        }
                        catch (Exception ie) { ModLog.W("[mod塔数据] 恢复接口异常 " + (ie.InnerException ?? ie).GetType().Name + " " + (ie.InnerException ?? ie).Message); }
                    }
                    ok++;
                }
                catch (Exception ex) { ModLog.W("[mod塔数据] 还原一条失败 " + ex.GetType().Name + " " + ex.Message); }
            }
            ModLog.I("[mod塔数据] 还原 " + ok + "/" + list.Count + " 条（找不到塔 " + miss + "）");
        }

        static string Diagnose(ModTowerDataSnap e)
        {
            try
            {
                var t = FindTypeByName("塔自定义数据恢复类");
                if (t == null) return null;
                var m = t.GetMethod("诊断定位", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) return null;
                var ret = m.Invoke(null, new object[] { e.PrefabName ?? "", new Vector3(e.X, e.Y, e.Z) });
                return ret as string;
            }
            catch (Exception ex) { return "诊断失败 " + ex.GetType().Name + " " + ex.Message; }
        }

        static Type FindTypeByName(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var an = asm.GetName().Name ?? "";
                if (an.StartsWith("System") || an.StartsWith("Unity") || an.StartsWith("mscorlib") || an.StartsWith("BepInEx") || an.StartsWith("0Harmony") || an.StartsWith("Newtonsoft") || an.StartsWith("Mono")) continue;
                Type[] ts;
                try { ts = asm.GetTypes(); } catch (Exception) { continue; }
                foreach (var tt in ts) if (tt != null && tt.Name == name) return tt;
            }
            return null;
        }

        static Tower FindTower(ModTowerDataSnap e)
        {
            Tower best = null; float bd = 2.0f;
            var want = e.PrefabName ?? "";
            foreach (var t in UnityEngine.Object.FindObjectsOfType<Tower>())
            {
                if (t == null) continue;
                var n = t.TowerData != null && !string.IsNullOrEmpty(t.TowerData.towerName) ? t.TowerData.towerName : t.name;
                if (!string.IsNullOrEmpty(want) && n != want && !n.StartsWith(want) && t.GetType().Name != want) continue;
                var p = t.transform.position;
                float d = Mathf.Abs(p.x - e.X) + Mathf.Abs(p.y - e.Y);
                if (d < bd) { bd = d; best = t; }
            }
            return best;
        }
    }
}