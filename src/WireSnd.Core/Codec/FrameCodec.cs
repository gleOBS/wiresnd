using System;
using Concentus;
using Concentus.Enums;
using WireSnd.Core.Audio;

namespace WireSnd.Core.Codec
{
    /// <summary>Encodes one 10 ms frame of interleaved stereo float at 48 kHz.</summary>
    public interface IFrameEncoder
    {
        /// <returns>bytes written</returns>
        int Encode(float[] stereo, Span<byte> dst);
        void Reset();
    }

    public interface IFrameDecoder
    {
        void Decode(ReadOnlySpan<byte> src, float[] dst, int offset);
        /// <summary>Synthesises a replacement for a lost frame from the decoder's state (PLC).</summary>
        void Conceal(float[] dst, int offset);
        void Reset();
    }

    /// <summary>
    /// Opus in CELT-only low-delay mode: 10 ms frames, 2.5 ms look-ahead. CELT has no in-band FEC, so loss
    /// protection is done one level up (RED copies + NACK); the decoder's PLC covers what is still missing.
    /// </summary>
    public sealed class OpusFrameEncoder : IFrameEncoder
    {
        public const int MaxBytes = 1275;
        /// <summary>Decoded audio lags the encoder's input by this many samples (CELT look-ahead, 2.5 ms).</summary>
        public const int LookaheadSamples = 120;
        const int Frame = PcmFrameBuffer.FrameSamples;

        readonly IOpusEncoder enc;

        public OpusFrameEncoder(int bitrate)
        {
            enc = OpusCodecFactory.CreateEncoder(SampleTimeline.SampleRate, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
            enc.Bitrate = bitrate;
            enc.Complexity = 6;
            enc.UseVBR = true;
            enc.UseConstrainedVBR = true;
            enc.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
        }

        public int Encode(float[] stereo, Span<byte> dst)
        {
            int max = Math.Min(dst.Length, MaxBytes);
            return enc.Encode(new ReadOnlySpan<float>(stereo, 0, Frame * 2), Frame, dst, max);
        }

        public void Reset() => enc.ResetState();
    }

    public sealed class OpusFrameDecoder : IFrameDecoder
    {
        const int Frame = PcmFrameBuffer.FrameSamples;

        readonly IOpusDecoder dec = OpusCodecFactory.CreateDecoder(SampleTimeline.SampleRate, 2);

        public void Decode(ReadOnlySpan<byte> src, float[] dst, int offset)
        {
            dec.Decode(src, new Span<float>(dst, offset, Frame * 2), Frame, false);
        }

        public void Conceal(float[] dst, int offset)
        {
            dec.Decode(ReadOnlySpan<byte>.Empty, new Span<float>(dst, offset, Frame * 2), Frame, false);
        }

        public void Reset() => dec.ResetState();
    }
}
