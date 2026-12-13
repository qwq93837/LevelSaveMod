using System;
using System.Collections.Generic;

namespace LevelSaveMod.Core
{
    /// <summary>
    /// 异常计数器：自测期间用它替代"人工看日志里有没有 NullReferenceException"。
    /// 只计数、不吞异常（finalizer 原样返回），也不改变游戏行为。
    /// </summary>
    public static class ExceptionCounter
    {
        public static int Total;
        public static int NullRef;
        static readonly List<string> _first = new List<string>();

        public static void Hit(string where, Exception e)
        {
            Total++;
            if (e is NullReferenceException) NullRef++;
            if (_first.Count < 8 && where != null)
            {
                _first.Add(where + " : " + e.GetType().Name + " " + e.Message);
                try { ModLog.E("[EXC] " + where + " : " + e.GetType().Name + " " + e.Message); } catch { }
            }
        }

        /// <summary>记录一次"按设计跳过"（不是异常），用于核对守卫是否被用到。</summary>
        public static void Note(string what)
        {
            Skips++;
            if (_notes.Count < 8 && what != null) _notes.Add(what);
        }

        public static int Skips;
        static readonly List<string> _notes = new List<string>();

        public static string NotesText()
        {
            return _notes.Count == 0 ? "无" : string.Join(" | ", _notes);
        }

        public static string FirstFew()
        {
            return _first.Count == 0 ? "无" : string.Join(" | ", _first);
        }
    }
}
