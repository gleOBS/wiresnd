using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace WireSnd.Core.HomeCinema
{
    /// <summary>Integer-sample delay line (ring buffer). Delay 0 = pass-through.</summary>
    public sealed class DelayLine
    {
        readonly float[] ring;
        int pos;

        public DelayLine(int samples) { ring = samples > 0 ? new float[samples] : null; }
        public int Samples => ring?.Length ?? 0;

        public void Process(float[] buf, int count)
        {
            if (ring == null) return;
            for (int i = 0; i < count; i++)
            {
                float x = buf[i];
                buf[i] = ring[pos];
                ring[pos] = x;
                if (++pos == ring.Length) pos = 0;
            }
        }

        public void Reset() { if (ring != null) Array.Clear(ring, 0, ring.Length); pos = 0; }
    }

    /// <summary>
    /// A compiled <see cref="RouteGraph"/> for one sample rate. All buffers and filter states are allocated here;
    /// <see cref="Process"/> allocates nothing. Not thread-safe: one audio thread. Use <see cref="RouteProcessor"/> to
    /// change the graph while audio runs.
    /// </summary>
    public sealed class RouteEngine
    {
        public double SampleRate { get; }
        public int MaxBlock { get; }
        public IReadOnlyList<string> InputIds { get; }
        public IReadOnlyList<string> OutputIds { get; }
        public GraphValidation Validation { get; }

        sealed class Proc
        {
            public BiquadCascade Filters;
            public float Gain = 1;
            public DelayLine Delay;

            public void Run(float[] b, int n)
            {
                if (Filters != null) Filters.Process(b, 0, n);
                if (Gain != 1) for (int i = 0; i < n; i++) b[i] *= Gain;
                Delay?.Process(b, n);
            }
        }

        sealed class Edge
        {
            public int Target;
            public int[] Bands;         // Redirect: crossover bands taken; null = the node's rest
            public Proc Proc;
            public bool Silent;
        }

        sealed class Node
        {
            public float[] Buf;
            public Proc Proc;
            public Crossover.Splitter Splitter;
            public float[][] BandBufs;
            public int[] RestBands;
            public float[] Rest;
            public Edge[] Edges;
        }

        readonly Node[] nodes;          // processing order
        readonly int[] inputSlots, outputSlots;
        readonly float[] scratch;

        RouteEngine(double fs, int maxBlock, GraphValidation v, Node[] nodes, int[] inSlots, int[] outSlots, string[] inIds, string[] outIds)
        {
            SampleRate = fs; MaxBlock = maxBlock; Validation = v;
            this.nodes = nodes; inputSlots = inSlots; outputSlots = outSlots;
            InputIds = inIds; OutputIds = outIds;
            scratch = new float[maxBlock];
        }

        /// <summary>Compile; throws <see cref="ArgumentException"/> with every error when the graph is invalid.</summary>
        public static RouteEngine Compile(RouteGraph graph, double sampleRate, int maxBlock = 1024)
        {
            var v = graph.Validate(sampleRate);
            if (!v.Ok) throw new ArgumentException(string.Join("; ", v.Errors));
            var order = graph.TopologicalOrder();
            var index = new Dictionary<string, int>();
            for (int i = 0; i < order.Count; i++) index[order[i].Id] = i;
            var splits = graph.SplitsByNode(sampleRate);
            bool solo = graph.AnySolo;

            var nodes = new Node[order.Count];
            for (int i = 0; i < order.Count; i++)
            {
                var rn = order[i];
                var n = new Node { Buf = new float[maxBlock], Proc = MakeProc(rn.Filters, RouteGraph.NodeGain(rn), rn.DelayMs, sampleRate) };
                if (splits.TryGetValue(rn.Id, out var sp))
                {
                    n.Splitter = sp.Crossover.CreateSplitter();
                    n.BandBufs = Enumerable.Range(0, sp.Crossover.BandCount).Select(_ => new float[maxBlock]).ToArray();
                    n.RestBands = Enumerable.Range(0, sp.Owner.Length).Where(k => sp.Owner[k] == null).ToArray();
                    n.Rest = new float[maxBlock];
                }
                var edges = new List<Edge>();
                foreach (var l in graph.Active.Where(x => x.From == rn.Id && x.Action != LinkAction.Suppress))
                {
                    float g = (float)RouteGraph.LinkGain(l, solo);
                    var e = new Edge { Target = index[l.To], Proc = MakeProc(l.Filters, g, l.DelayMs, sampleRate), Silent = g == 0 };
                    if (l.Action == LinkAction.Redirect)
                        e.Bands = Enumerable.Range(0, sp.Owner.Length).Where(k => sp.Owner[k] == l).ToArray();
                    edges.Add(e);
                }
                n.Edges = edges.ToArray();
                nodes[i] = n;
            }
            var inputs = order.Where(n => n.Kind == NodeKind.Input).ToArray();
            var outputs = order.Where(n => n.Kind == NodeKind.Output).ToArray();
            return new RouteEngine(sampleRate, maxBlock, v, nodes,
                inputs.Select(n => index[n.Id]).ToArray(), outputs.Select(n => index[n.Id]).ToArray(),
                inputs.Select(n => n.Id).ToArray(), outputs.Select(n => n.Id).ToArray());
        }

        static Proc MakeProc(List<FilterSpec> filters, double gain, double delayMs, double fs)
        {
            var sections = filters.SelectMany(f => FilterDesign.Design(f, fs)).ToArray();
            int d = RouteGraph.DelaySamples(delayMs, fs);
            return new Proc { Filters = sections.Length > 0 ? new BiquadCascade(sections) : null, Gain = (float)gain, Delay = d > 0 ? new DelayLine(d) : null };
        }

        public int InputIndex(string id) { for (int i = 0; i < InputIds.Count; i++) if (InputIds[i] == id) return i; return -1; }
        public int OutputIndex(string id) { for (int i = 0; i < OutputIds.Count; i++) if (OutputIds[i] == id) return i; return -1; }

        /// <summary>
        /// Process planar audio. inputs[i] follows <see cref="InputIds"/> (null = silence), outputs[o] follows
        /// <see cref="OutputIds"/>. Any frame count; internally chunked by <see cref="MaxBlock"/>.
        /// </summary>
        public void Process(float[][] inputs, float[][] outputs, int frames)
        {
            for (int done = 0; done < frames;)
            {
                int n = Math.Min(MaxBlock, frames - done);
                Block(inputs, outputs, done, n);
                done += n;
            }
        }

        void Block(float[][] inputs, float[][] outputs, int offset, int n)
        {
            foreach (var node in nodes) Array.Clear(node.Buf, 0, n);
            for (int i = 0; i < inputSlots.Length; i++)
            {
                var src = i < inputs.Length ? inputs[i] : null;
                if (src == null) continue;
                var dst = nodes[inputSlots[i]].Buf;
                for (int k = 0; k < n; k++)
                {
                    float x = src[offset + k];
                    dst[k] = float.IsNaN(x) || float.IsInfinity(x) ? 0 : x;   // never let a bad sample into filter state
                }
            }

            foreach (var node in nodes)
            {
                node.Proc.Run(node.Buf, n);
                float[] rest = node.Buf;
                if (node.Splitter != null)
                {
                    node.Splitter.Process(node.Buf, n, node.BandBufs);
                    rest = node.Rest;
                    Array.Clear(rest, 0, n);
                    foreach (int k in node.RestBands) Add(rest, node.BandBufs[k], n);
                }
                foreach (var e in node.Edges)
                {
                    if (e.Bands == null) Array.Copy(rest, scratch, n);
                    else { Array.Clear(scratch, 0, n); foreach (int k in e.Bands) Add(scratch, node.BandBufs[k], n); }
                    e.Proc.Run(scratch, n);                // keep filter/delay state running even when muted
                    if (!e.Silent) Add(nodes[e.Target].Buf, scratch, n);
                }
            }

            for (int o = 0; o < outputSlots.Length; o++)
                if (o < outputs.Length && outputs[o] != null) Array.Copy(nodes[outputSlots[o]].Buf, 0, outputs[o], offset, n);
        }

        static void Add(float[] dst, float[] src, int n) { for (int i = 0; i < n; i++) dst[i] += src[i]; }
    }

    /// <summary>
    /// Holds the running engine and swaps in a newly compiled one without blocking the audio thread: the new engine is
    /// compiled off the audio thread, then the audio thread crossfades from the old output to the new one over
    /// <see cref="CrossfadeFrames"/> frames (equal-gain linear fade, both engines run during the fade). This gives click-free
    /// changes of filters, routes and delays (§12.4: moving a slider must not block or click).
    /// </summary>
    public sealed class RouteProcessor
    {
        public int CrossfadeFrames { get; }
        RouteEngine current, pending, fading;
        int fadePos;

        public RouteProcessor(RouteEngine initial, int crossfadeFrames = 480)
        {
            current = initial ?? throw new ArgumentNullException(nameof(initial));
            CrossfadeFrames = Math.Max(1, crossfadeFrames);
            // everything the audio thread needs during a swap is allocated here, not on the audio thread
            int b = initial.MaxBlock;
            fadeOut = Enumerable.Range(0, initial.OutputIds.Count).Select(_ => new float[b]).ToArray();
            sliceIn = Enumerable.Range(0, initial.InputIds.Count).Select(_ => new float[b]).ToArray();
            sliceOut = Enumerable.Range(0, initial.OutputIds.Count).Select(_ => new float[b]).ToArray();
        }

        public RouteEngine Current => Volatile.Read(ref current);

        /// <summary>Called from any non-audio thread. Inputs and outputs must keep the same ids and order.</summary>
        public void Submit(RouteEngine next)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));
            var c = Volatile.Read(ref current);
            if (!next.InputIds.SequenceEqual(c.InputIds) || !next.OutputIds.SequenceEqual(c.OutputIds))
                throw new ArgumentException("the new graph must keep the same inputs and outputs; rebuild the processor instead");
            if (next.MaxBlock != c.MaxBlock) throw new ArgumentException("the new engine must use the same block size");
            if (next.SampleRate != c.SampleRate) throw new ArgumentException("sample rate changed");
            Interlocked.Exchange(ref pending, next);
        }

        public bool Fading => fading != null;

        /// <summary>Audio thread only.</summary>
        public void Process(float[][] inputs, float[][] outputs, int frames)
        {
            var p = Interlocked.Exchange(ref pending, null);
            if (p != null)
            {
                fading = p;
                fadePos = 0;
            }
            if (fading == null) { current.Process(inputs, outputs, frames); return; }

            for (int done = 0; done < frames;)
            {
                int n = Math.Min(current.MaxBlock, frames - done);
                SliceProcess(current, inputs, outputs, done, n, null);
                SliceProcess(fading, inputs, fadeOut, done, n, outputs);
                for (int i = 0; i < n; i++)
                {
                    float t = Math.Min(1f, (fadePos + i) / (float)CrossfadeFrames);
                    for (int o = 0; o < outputs.Length && o < fadeOut.Length; o++)
                        if (outputs[o] != null) outputs[o][done + i] = outputs[o][done + i] * (1 - t) + fadeOut[o][i] * t;
                }
                fadePos += n;
                done += n;
                if (fadePos >= CrossfadeFrames && fading != null)
                {
                    Volatile.Write(ref current, fading);
                    fading = null;
                    while (done < frames)
                    {
                        int tail = Math.Min(current.MaxBlock, frames - done);
                        SliceProcess(current, inputs, outputs, done, tail, null);
                        done += tail;
                    }
                }
            }
        }

        // Runs an engine on frames [offset, offset+n) of the inputs; writes to outputs at the same offset, or to
        // the start of the temporary buffers when 'shape' is given.
        readonly float[][] sliceIn;
        readonly float[][] sliceOut;
        readonly float[][] fadeOut;

        void SliceProcess(RouteEngine e, float[][] inputs, float[][] outputs, int offset, int n, float[][] shape)
        {
            if (offset == 0 && shape == null) { e.Process(inputs, outputs, n); return; }
            for (int i = 0; i < sliceIn.Length; i++)
                if (i < inputs.Length && inputs[i] != null) Array.Copy(inputs[i], offset, sliceIn[i], 0, n); else Array.Clear(sliceIn[i], 0, n);
            if (shape != null) { e.Process(sliceIn, outputs, n); return; }
            e.Process(sliceIn, sliceOut, n);
            for (int o = 0; o < outputs.Length && o < sliceOut.Length; o++) if (outputs[o] != null) Array.Copy(sliceOut[o], 0, outputs[o], offset, n);
        }
    }
}
