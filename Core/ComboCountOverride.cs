using System.Runtime.CompilerServices;

namespace LevelSaveMod.Core
{
    public static class ComboCountOverride
    {
        private class Box { public int Value; }
        private static readonly ConditionalWeakTable<Tower, Box> _table = new();

        public static void Set(Tower t, int v)
        {
            if (t == null) return;
            _table.Remove(t);
            _table.Add(t, new Box { Value = v });
        }

        public static void Clear(Tower t)
        {
            if (t == null) return;
            _table.Remove(t);
        }

        public static bool TryGet(Tower t, out int v)
        {
            v = 0;
            if (t == null) return false;
            if (_table.TryGetValue(t, out var b)) { v = b.Value; return true; }
            return false;
        }
    }
}
