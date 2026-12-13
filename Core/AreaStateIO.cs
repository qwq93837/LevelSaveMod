using System;
using System.Collections.Generic;
using System.Reflection;

namespace LevelSaveMod.Core
{
    /// <summary>把"可玩区域/镜头边界"这几个数抓下来、摆回去。区域激活改动它们，读档就必须直接还原。</summary>
    public static class AreaStateIO
    {
        static readonly Dictionary<string, System.Reflection.FieldInfo> _cache = new Dictionary<string, System.Reflection.FieldInfo>();

        static System.Reflection.FieldInfo F(object obj, string name)
        {
            if (obj == null) return null;
            var key = obj.GetType().FullName + "." + name;
            if (_cache.TryGetValue(key, out var f)) return f;
            f = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _cache[key] = f;
            return f;
        }

        static float Get(object obj, string name, float fallback = 0f)
        {
            var f = F(obj, name);
            if (f == null) return fallback;
            try
            {
                var v = f.GetValue(obj);
                return v is float ? (float)v : v is int ? (int)v : fallback;
            }
            catch { return fallback; }
        }

        static void Set(object obj, string name, float value)
        {
            var f = F(obj, name);
            if (f == null) return;
            try
            {
                if (f.FieldType == typeof(float)) f.SetValue(obj, value);
                else if (f.FieldType == typeof(int)) f.SetValue(obj, (int)Math.Round(value));
            }
            catch { }
        }

        static UnityEngine.MonoBehaviour CameraCtrl()
        {
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<UnityEngine.MonoBehaviour>())
            {
                if (mb == null) continue;
                if (mb.GetType().Name == "CameraController") return mb;
            }
            return null;
        }

        public static Snapshot.AreaState Capture()
        {
            var st = new Snapshot.AreaState();
            var md = Singleton<MapDataManager>.Instance;
            if (md != null)
            {
                st.LeftBound = Get(md, "leftBound"); st.UpBound = Get(md, "upBound");
                st.RightBound = Get(md, "rightBound"); st.DownBound = Get(md, "downBound");
                st.LeftMinus = Get(md, "leftBoundMinus"); st.UpMinus = Get(md, "upBoundMinus");
                st.RightMinus = Get(md, "rightBoundMinus"); st.DownMinus = Get(md, "downBoundMinus");
            }
            var cc = CameraCtrl();
            if (cc != null)
            {
                st.CamLeftBound = Get(cc, "leftMoveBound"); st.CamRightBound = Get(cc, "rightMoveBound");
                st.CamUpBound = Get(cc, "upMoveBound"); st.CamDownBound = Get(cc, "downMoveBound");
            }
            var cam = UnityEngine.Camera.main;
            if (cam != null)
            {
                st.CamX = cam.transform.position.x; st.CamY = cam.transform.position.y; st.CamZ = cam.transform.position.z;
                st.OrthoSize = cam.orthographicSize;
            }
            return st;
        }

        /// <summary>把存档里的区域/镜头边界直接摆回去（不播动画）。</summary>
        public static void Apply(Snapshot.AreaState st)
        {
            if (st == null) return;
            var md = Singleton<MapDataManager>.Instance;
            if (md != null)
            {
                // ★ 四个基础边界**不能覆盖**。它们是关卡几何：`MapDataManager.Init` 里
                //   `CalculateTilemapBounds` 算出来之后，四张分类 tilemap 和 `Tilemap_TileType`
                //   都是按这套边界烘焙的（CalculateIntMap 用 `leftBound + j, upBound - i - 1`）。
                //   读档后再改它，等于把 `WorldToArrayPos` / `ArrayToWorldPos` / `CheckIsInMap`
                //   / `CanBuild` 全换了一套坐标系，而画面上的瓦片还是旧坐标 ——
                //   表现就是「地图尺寸不对 + 瓦片错位 + 看着占格的塔格仍可建」。
                //   真正会随游玩改变的是四个 *Minus 增量（区域激活），那些照旧还原。
                float liveL = Get(md, "leftBound"), liveU = Get(md, "upBound");
                float liveR = Get(md, "rightBound"), liveD = Get(md, "downBound");
                if (Math.Abs(liveL - st.LeftBound) > 0.5f || Math.Abs(liveU - st.UpBound) > 0.5f
                    || Math.Abs(liveR - st.RightBound) > 0.5f || Math.Abs(liveD - st.DownBound) > 0.5f)
                {
                    ModLog.W("[区域] 存档边界(" + st.LeftBound + "," + st.UpBound + "," + st.RightBound + "," + st.DownBound
                        + ") ≠ 现关卡(" + liveL + "," + liveU + "," + liveR + "," + liveD + ")：基础边界不覆盖，只还原 Minus 增量");
                }
                Set(md, "leftBoundMinus", st.LeftMinus); Set(md, "upBoundMinus", st.UpMinus);
                Set(md, "rightBoundMinus", st.RightMinus); Set(md, "downBoundMinus", st.DownMinus);
            }
            var cc = CameraCtrl();
            if (cc != null)
            {
                Set(cc, "leftMoveBound", st.CamLeftBound); Set(cc, "rightMoveBound", st.CamRightBound);
                Set(cc, "upMoveBound", st.CamUpBound); Set(cc, "downMoveBound", st.CamDownBound);
            }
            var cam = UnityEngine.Camera.main;
            if (cam != null)
            {
                cam.transform.position = new UnityEngine.Vector3(st.CamX, st.CamY, st.CamZ);
                if (st.OrthoSize > 0f) cam.orthographicSize = st.OrthoSize;
            }
            ModLog.I("[区域] 还原可玩区域 内缩 左=" + st.LeftMinus + " 上=" + st.UpMinus
                + " 右=" + st.RightMinus + " 下=" + st.DownMinus + "｜镜头=" + st.CamX.ToString("0.##") + "," + st.CamY.ToString("0.##") + "/" + st.OrthoSize.ToString("0.##"));
        }
    }
}
