using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace LevelSaveMod.Core
{
    public static class SnapshotIO
    {
        public static string Dir => Path.Combine(Application.persistentDataPath, "LevelSaves");

        public static string SlotPath(int slot) => Path.Combine(Dir, $"slot_{slot}.json");

        public static void Write(int slot, Snapshot s)
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(SlotPath(slot), JsonConvert.SerializeObject(s, Formatting.Indented));
        }

        public static Snapshot Read(int slot)
        {
            var p = SlotPath(slot);
            if (!File.Exists(p)) return null;
            try { return JsonConvert.DeserializeObject<Snapshot>(File.ReadAllText(p)); }
            catch (Exception e) { ModLog.E($"解析失败: {e.Message}"); return null; }
        }

        public static bool Exists(int slot) => File.Exists(SlotPath(slot));

        public static string Summary(int slot)
        {
            var s = Read(slot);
            if (s == null) return "空";
            return $"{s.LevelName}  Day{s.Day + 1}  {s.SavedAt}";
        }
    }
}
