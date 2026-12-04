using System;
using System.Collections.Generic;
using System.Threading;

namespace WireSnd.Tests
{
    /// <summary>A function on its own thread, joinable with a timeout (tests of blocking calls).</summary>
    sealed class Bg<T>
    {
        readonly Thread thread;
        T result;
        volatile Exception error;

        public Bg(Func<T> f)
        {
            thread = new Thread(() =>
            {
                try { result = f(); }
                catch (Exception e) { error = e; }
            }) { IsBackground = true };
            thread.Start();
        }

        public bool Wait(int ms) => thread.Join(ms);
        public bool IsCompleted => !thread.IsAlive;
        public Exception Error => error;
        public T Result { get { thread.Join(); if (error != null) throw error; return result; } }
    }

    static class Bg
    {
        public static Bg<T> Run<T>(Func<T> f) => new Bg<T>(f);
        public static Bg<bool> Run(Action a) => new Bg<bool>(() => { a(); return true; });

        public static bool WaitAll(IEnumerable<Bg<bool>> all, int ms)
        {
            var end = Environment.TickCount + ms;
            foreach (var b in all)
            {
                int left = unchecked(end - Environment.TickCount);
                if (left < 0 || !b.Wait(left)) return false;
            }
            return true;
        }
    }
}
