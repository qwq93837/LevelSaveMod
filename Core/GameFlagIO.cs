using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 游戏管理器上那几个「值类型开关」。它们不在任何塔/敌/子弹身上，
    /// 以前的快照完全没收，于是读档后一律回默认值：
    ///
    /// · <c>GameManager.wudi</c>            无敌（开了在测的关，读档后突然又会失败）
    /// · <c>LevelEventManager.cleared</c>   关卡事件已清
    /// · <c>BuildPanelController.levelStarted</c>  选卡面板认为关卡已开始
    ///
    /// 只收这三个是**刻意**的：<c>ceShiDLC</c>/<c>supporterDLC</c> 是账号级购买开关，
    /// <c>useFastAnime</c> 是玩家偏好，跟存档走反而会让玩家的设置被一张旧档改掉。
    /// </summary>
    public static class GameFlagIO
    {
        [Serializable]
        public class FlagSnap
        {
            public string Owner;     // 类型名
            public string Field;
            public bool Value;
        }

        struct Spec
        {
            public string Owner;
            public string Field;
            public bool SingletonGame;   // true=Singleton<T>.Instance；false=场景里找
        }

        static readonly Spec[] Specs =
        {
            new Spec { Owner = "GameManager",           Field = "wudi",         SingletonGame = true },
            new Spec { Owner = "LevelEventManager",     Field = "cleared",      SingletonGame = true },
            new Spec { Owner = "BuildPanelController",  Field = "levelStarted", SingletonGame = false },
        };

        static object InstanceOf(string typeName, bool viaSingleton)
        {
            try
            {
                if (viaSingleton && typeName == "GameManager")
                {
                    var gm = Singleton<GameManager>.Instance;
                    if (gm != null) return gm;
                }
                if (viaSingleton && typeName == "LevelEventManager")
                {
                    var em = Singleton<LevelEventManager>.Instance;
                    if (em != null) return em;
                }
            }
            catch { }
            // 兜底：按类型名在场景里找（Singleton 没初始化时也能拿到）
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null) continue;
                if (mb.GetType().Name == typeName) return mb;
            }
            return null;
        }

        static FieldInfo FieldOf(object inst, string field)
        {
            if (inst == null) return null;
            return inst.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        public static List<FlagSnap> Capture()
        {
            var list = new List<FlagSnap>();
            foreach (var sp in Specs)
            {
                var inst = InstanceOf(sp.Owner, sp.SingletonGame);
                var f = FieldOf(inst, sp.Field);
                if (inst == null || f == null || f.FieldType != typeof(bool)) continue;
                try
                {
                    list.Add(new FlagSnap { Owner = sp.Owner, Field = sp.Field, Value = (bool)f.GetValue(inst) });
                }
                catch { }
            }
            if (list.Count > 0)
                ModLog.I("[游戏开关] 抓到 " + list.Count + " 个：" +
                    string.Join("，", list.ConvertAll(x => x.Owner + "." + x.Field + "=" + x.Value).ToArray()));
            return list;
        }

        public static void Apply(List<FlagSnap> snaps)
        {
            if (snaps == null || snaps.Count == 0) return;
            int ok = 0;
            var miss = new List<string>();
            foreach (var s in snaps)
            {
                var sp = Array.Find(Specs, x => x.Owner == s.Owner && x.Field == s.Field);
                var inst = InstanceOf(s.Owner, sp.Owner != null ? sp.SingletonGame : true);
                var f = FieldOf(inst, s.Field);
                if (inst == null || f == null) { miss.Add(s.Owner + "." + s.Field); continue; }
                try
                {
                    var cur = (bool)f.GetValue(inst);
                    f.SetValue(inst, s.Value);
                    ok++;
                    if (cur != s.Value)
                        ModLog.I("[游戏开关] " + s.Owner + "." + s.Field + " " + cur + " → " + s.Value);
                }
                catch { miss.Add(s.Owner + "." + s.Field + "(写失败)"); }
            }
            ModLog.I("[游戏开关] 还原 " + ok + "/" + snaps.Count
                + (miss.Count > 0 ? "｜缺：" + string.Join("，", miss.ToArray()) : ""));
        }
    }
}
