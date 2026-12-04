using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace WireSnd.Core.Inputs
{
    /// <summary>Carries out <see cref="BluetoothCommand"/>s (the WinRT layer, or a fake in tests).</summary>
    public interface IBluetoothTarget
    {
        /// <summary>Creates a connection for this attempt. Must be safe against a Close of the same attempt that arrived first (see <see cref="BluetoothAttemptLedger"/>).</summary>
        void Open(string key, long attempt);
        /// <summary>Closes the connection of <paramref name="key"/> if its attempt is not newer than <paramref name="upToAttempt"/>.</summary>
        void Close(string key, long upToAttempt);
    }

    /// <summary>
    /// Remembers which attempts may still run, per device. A Close that finds no connection leaves a "tombstone"
    /// (the highest attempt closed), so an Open of that attempt that arrives later is thrown away instead of creating a
    /// connection for a device that was already revoked. Thread-safe.
    /// </summary>
    public sealed class BluetoothAttemptLedger
    {
        readonly object l = new object();
        readonly Dictionary<string, long> active = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, long> closedUpTo = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// An Open begins. False: it was closed already (tombstone), or a newer attempt exists — do nothing.
        /// <paramref name="replaced"/> is the older attempt that this one supersedes, or 0.
        /// </summary>
        public bool TryBegin(string key, long attempt, out long replaced)
        {
            replaced = 0;
            lock (l)
            {
                if (closedUpTo.TryGetValue(key, out long t) && t >= attempt) return false;
                if (active.TryGetValue(key, out long a))
                {
                    if (a >= attempt) return false;
                    replaced = a;
                }
                active[key] = attempt;
                return true;
            }
        }

        /// <summary>The attempt has begun and was not closed or superseded since.</summary>
        public bool IsActive(string key, long attempt)
        {
            lock (l) return active.TryGetValue(key, out long a) && a == attempt;
        }

        /// <summary>
        /// A Close: records the tombstone and removes the active attempt if it is not newer than <paramref name="upTo"/>.
        /// True when an active attempt was removed.
        /// </summary>
        public bool Close(string key, long upTo)
        {
            lock (l)
            {
                if (!closedUpTo.TryGetValue(key, out long t) || t < upTo) closedUpTo[key] = upTo;
                if (active.TryGetValue(key, out long a) && a <= upTo) { active.Remove(key); return true; }
                return false;
            }
        }

        /// <summary>The attempt ended by itself (failed, dropped): no tombstone, the next attempt may begin.</summary>
        public void End(string key, long attempt)
        {
            lock (l) if (active.TryGetValue(key, out long a) && a == attempt) active.Remove(key);
        }

        public void Clear() { lock (l) { active.Clear(); closedUpTo.Clear(); } }
    }

    /// <summary>
    /// A <see cref="BluetoothPeerSet"/> whose commands are executed strictly in the order they were decided, one at a
    /// time, by whichever thread gets there. The set puts each command in a queue at the moment of the decision (under
    /// its lock); <see cref="Pump"/> drains it. So a Close can never overtake the Open it follows, and before an
    /// Open is passed on it is checked again that this attempt is still wanted.
    /// </summary>
    public sealed class BluetoothDriver
    {
        readonly ConcurrentQueue<BluetoothCommand> queue = new ConcurrentQueue<BluetoothCommand>();
        readonly Action<string> onError;
        int pumping;
        volatile IBluetoothTarget target;

        public BluetoothPeerSet Set { get; }

        public BluetoothDriver(Func<InputDevice, bool> isAllowed, Func<DateTime> utcNow, Action<string> onError)
        {
            this.onError = onError ?? (_ => { });
            Set = new BluetoothPeerSet(isAllowed, utcNow, queue.Enqueue);
        }

        /// <summary>Where commands go. Without a target they are dropped (nothing can be open without one).</summary>
        public IBluetoothTarget Target { get => target; set => target = value; }

        /// <summary>Executes the queued commands. Call after every event given to <see cref="Set"/>; any thread, never throws.</summary>
        public void Pump()
        {
            for (; ; )
            {
                if (Interlocked.CompareExchange(ref pumping, 1, 0) != 0) return;   // the running pump will also take ours
                try
                {
                    while (queue.TryDequeue(out var c)) Run(c);
                }
                finally { Volatile.Write(ref pumping, 0); }
                if (queue.IsEmpty) return;                                           // something arrived while we were leaving
            }
        }

        void Run(BluetoothCommand c)
        {
            try
            {
                var t = target;
                if (t == null) return;
                if (c.Kind == BluetoothCommandKind.Open)
                {
                    if (!Set.IsCurrent(c.Id, c.Attempt)) return;    // revoked or replaced in the meantime
                    t.Open(c.Id, c.Attempt);
                }
                else t.Close(c.Id, c.Attempt);
            }
            catch (Exception ex) { try { onError(c.Kind + " " + c.Id + ": " + ex.Message); } catch (Exception) { } }
        }

        /// <summary>Closes everything the set knows (through the queue, in order) and refuses everything after.</summary>
        public void Shutdown()
        {
            Set.Dispose();
            Pump();
        }
    }
}
