using System;
using System.Collections.Generic;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>Opens a decoder for a media URL that a controller asked the renderer to play.</summary>
    public interface IMediaDecoderFactory
    {
        /// <summary>
        /// Opens <paramref name="url"/> and positions it at <paramref name="startPositionMs"/> (seeking is done by opening again).
        /// Returns null (or throws <see cref="NotSupportedException"/>) when the format is not supported; any other
        /// exception means the source is unreachable or broken. Runs on the playback thread and may block on the network.
        /// </summary>
        IMediaDecoder Open(Uri url, string mimeHint, long startPositionMs);
    }

    /// <summary>A decoder that produces interleaved stereo float audio.</summary>
    public interface IMediaDecoder : IDisposable
    {
        /// <summary>Sample rate of the produced audio.</summary>
        int SampleRate { get; }
        /// <summary>Duration in milliseconds, −1 when unknown.</summary>
        long DurationMs { get; }
        /// <summary>Fills <paramref name="interleavedStereo"/> with up to <paramref name="maxFrames"/> frames; returns 0 at the end.</summary>
        int Read(float[] interleavedStereo, int maxFrames);
    }

    /// <summary>
    /// Optional: a factory tells which MIME types it really decodes, so the renderer advertises only those
    /// in ConnectionManager.GetProtocolInfo. Dispose of a decoder may be called from another thread while
    /// <see cref="IMediaDecoder.Read"/> is blocked and must make it return or throw promptly.
    /// </summary>
    public interface IMediaFormatSupport
    {
        /// <summary>MIME types (with parameters when they matter, e.g. "audio/L16;rate=44100;channels=2").</summary>
        IReadOnlyList<string> MimeTypes { get; }
    }

    /// <summary>Tries factories in order: the first that returns a decoder wins.</summary>
    public sealed class CompositeMediaDecoderFactory : IMediaDecoderFactory, IMediaFormatSupport
    {
        readonly IMediaDecoderFactory[] items;
        readonly List<string> mimes = new List<string>();

        /// <summary>Creates the composite; null entries are skipped.</summary>
        public CompositeMediaDecoderFactory(params IMediaDecoderFactory[] factories)
        {
            items = factories ?? Array.Empty<IMediaDecoderFactory>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in items)
            {
                var s = f as IMediaFormatSupport;
                if (s == null) continue;
                foreach (var m in s.MimeTypes) if (seen.Add(m)) mimes.Add(m);
            }
        }

        /// <summary>Union of the MIME types of the inner factories.</summary>
        public IReadOnlyList<string> MimeTypes => mimes;

        /// <summary>A factory that says "not supported" passes the URL on; a network error stops the search.</summary>
        public IMediaDecoder Open(Uri url, string mimeHint, long startPositionMs)
        {
            NotSupportedException last = null;
            foreach (var f in items)
            {
                if (f == null) continue;
                try
                {
                    var d = f.Open(url, mimeHint, startPositionMs);
                    if (d != null) return d;
                }
                catch (NotSupportedException e) { last = e; }
            }
            if (last != null) throw last;
            return null;
        }
    }
}
