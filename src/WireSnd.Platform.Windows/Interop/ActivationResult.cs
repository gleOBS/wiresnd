using System;
using System.Runtime.InteropServices;
using System.Threading;
using WireSnd.Core.Localization;

namespace WireSnd.Platform.Windows.Interop
{
    // The initiating thread owns the event. Parameter buffers must outlive both the
    // native call and any pending callback, including when WaitOne throws.
    internal sealed class ActivationResult : IDisposable
    {
        readonly object gate = new object();
        readonly ManualResetEvent done = new ManualResetEvent(false);
        readonly Action<object> release;
        readonly Action freeBuffers;
        bool started, completed, disposed;
        int result;
        object client;

        public ActivationResult(Action<object> release, Action freeBuffers)
        {
            this.release = release;
            this.freeBuffers = freeBuffers;
        }

        public void Complete(int status, object value)
        {
            lock (gate)
            {
                completed = true;
                if (!disposed)
                {
                    result = status;
                    client = value;
                    done.Set();
                    return;
                }
            }
            try { if (value != null) release(value); }
            finally { freeBuffers(); }
        }

        // Only called after successful submission, once, by the thread that disposes this result.
        public T Wait<T>(int timeoutMs) where T : class
        {
            started = true;
            done.WaitOne(timeoutMs);
            lock (gate)
            {
                if (!completed) throw new TimeoutException(L.T("wasapi.actTimeout", timeoutMs));
                if (result < 0) Marshal.ThrowExceptionForHR(result);
                var value = (T)client;
                client = null;
                return value;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                done.Dispose();
                if (started && !completed) return;
            }
            try { if (client != null) release(client); }
            finally { freeBuffers(); }
        }
    }
}
