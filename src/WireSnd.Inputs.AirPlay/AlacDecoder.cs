using System;

namespace WireSnd.Inputs.AirPlay
{
    /// <summary>
    /// Apple Lossless (ALAC) decoder, managed port of David Hammerton's open reference decoder
    /// (alac.c, Copyright (c) 2005 David Hammerton, MIT licence) as it is used by shairport-sync.
    /// Supports what AirPlay 1 sends: 16-bit, one or two channels per frame, compressed (adaptive FIR + Rice)
    /// and uncompressed ("escape") frames. Not thread safe: one instance per stream.
    /// </summary>
    internal sealed class AlacDecoder
    {
        readonly int maxSamples;
        readonly int sampleSize;
        readonly int riceHistoryMult, riceInitialHistory, riceKModifier;
        readonly int numChannels;

        readonly int[] predErrA, predErrB, outA, outB, uncA, uncB;

        // bit reader state
        byte[] buf;
        int pos, end, acc;

        /// <summary>Creates the decoder from the ANNOUNCE "a=fmtp" numbers: 96 352 0 16 40 10 14 2 255 0 0 44100.</summary>
        /// <exception cref="ArgumentException">The parameters describe something other than 16-bit stereo ALAC.</exception>
        public AlacDecoder(int[] fmtp)
        {
            if (fmtp == null || fmtp.Length < 12) throw new ArgumentException("Expected twelve ALAC format fields", nameof(fmtp));
            maxSamples = fmtp[1];
            sampleSize = fmtp[3];
            riceHistoryMult = fmtp[4];
            riceInitialHistory = fmtp[5];
            riceKModifier = fmtp[6];
            numChannels = fmtp[7];
            if (maxSamples < 1 || maxSamples > 4096) throw new ArgumentException("frame size");
            if (sampleSize != 16) throw new ArgumentException("only 16-bit audio is supported");
            if (numChannels != 2) throw new ArgumentException("only stereo is supported");
            if (riceKModifier < 0 || riceKModifier > 24 || riceHistoryMult < 0 || riceHistoryMult > 255
                || riceInitialHistory < 0 || riceInitialHistory > 65535) throw new ArgumentException("rice parameters");
            predErrA = new int[maxSamples]; predErrB = new int[maxSamples];
            outA = new int[maxSamples]; outB = new int[maxSamples];
            uncA = new int[maxSamples]; uncB = new int[maxSamples];
        }

        /// <summary>Frames in one packet.</summary>
        public int FramesPerPacket => maxSamples;

        /// <summary>
        /// Decodes one frame into interleaved 16-bit stereo. Returns the number of frames written, 0 when the
        /// data is not a valid frame (nothing usable is left in <paramref name="pcm"/> then).
        /// </summary>
        public int Decode(byte[] data, int offset, int length, short[] pcm)
        {
            if (data == null || length < 2 || offset < 0 || offset + length > data.Length) return 0;
            if (pcm == null || pcm.Length < maxSamples * 2) return 0;
            buf = data; pos = offset; end = offset + length; acc = 0;
            // No exceptions in the hot path: every size, count and shift read from the stream is checked where it is
            // read, a frame that reads past its end is rejected, and the caller plays silence for a 0.
            try { return DecodeFrame(pcm) && !Overrun ? outputSamplesDone : 0; }
            finally { buf = null; }
        }

        int outputSamplesDone;

        /// <summary>More bits were consumed than the frame holds (the reader supplies zeros past the end).</summary>
        bool Overrun => pos > end || (pos == end && acc > 0);

        bool DecodeFrame(short[] pcm)
        {
            outputSamplesDone = 0;
            int outputsamples = maxSamples;
            int channels = (int)ReadBits(3);
            switch (channels)
            {
                case 0:
                {
                    ReadBits(4);
                    ReadBits(12);
                    int hassize = (int)ReadBits(1);
                    int uncompressedBytes = (int)ReadBits(2);
                    int notCompressed = (int)ReadBits(1);
                    if (hassize != 0)
                    {
                        outputsamples = (int)ReadBits(32);
                        if (outputsamples < 1 || outputsamples > maxSamples) return false;
                    }
                    int readSampleSize = sampleSize - uncompressedBytes * 8;
                    if (readSampleSize < 1 || Overrun) return false;
                    if (notCompressed == 0)
                    {
                        var coef = new short[32];
                        ReadBits(8);
                        ReadBits(8);
                        int predType = (int)ReadBits(4);
                        int quant = (int)ReadBits(4);
                        int riceModifier = (int)ReadBits(3);
                        int coefNum = (int)ReadBits(5);
                        for (int i = 0; i < coefNum; i++) coef[i] = (short)ReadBits(16);
                        if (Overrun || !PredictorParamsOk(predType, quant, coefNum)) return false;
                        if (uncompressedBytes != 0)
                            for (int i = 0; i < outputsamples; i++) uncA[i] = (int)ReadBits(uncompressedBytes * 8);
                        if (!EntropyRiceDecode(predErrA, outputsamples, readSampleSize, riceInitialHistory, riceKModifier,
                            riceModifier * riceHistoryMult / 4, (1 << riceKModifier) - 1)) return false;
                        PredictorDecompress(predErrA, outA, outputsamples, readSampleSize, coef, coefNum, quant);
                    }
                    else
                    {
                        for (int i = 0; i < outputsamples; i++)
                            outA[i] = SignExtend((int)ReadBits(sampleSize), sampleSize);
                        if (Overrun) return false;
                        uncompressedBytes = 0;
                    }
                    for (int i = 0; i < outputsamples; i++)
                    {
                        short s = (short)outA[i];
                        pcm[2 * i] = s;
                        pcm[2 * i + 1] = s;
                    }
                    break;
                }
                case 1:
                {
                    ReadBits(4);
                    ReadBits(12);
                    int hassize = (int)ReadBits(1);
                    int uncompressedBytes = (int)ReadBits(2);
                    int notCompressed = (int)ReadBits(1);
                    if (hassize != 0)
                    {
                        outputsamples = (int)ReadBits(32);
                        if (outputsamples < 1 || outputsamples > maxSamples) return false;
                    }
                    int readSampleSize = sampleSize - uncompressedBytes * 8 + 1;
                    if (readSampleSize < 1 || Overrun) return false;
                    int shift = 0, leftWeight = 0;
                    if (notCompressed == 0)
                    {
                        var coefA = new short[32];
                        var coefB = new short[32];
                        shift = (int)ReadBits(8);
                        leftWeight = (int)ReadBits(8);

                        int predTypeA = (int)ReadBits(4);
                        int quantA = (int)ReadBits(4);
                        int riceModA = (int)ReadBits(3);
                        int numA = (int)ReadBits(5);
                        for (int i = 0; i < numA; i++) coefA[i] = (short)ReadBits(16);

                        int predTypeB = (int)ReadBits(4);
                        int quantB = (int)ReadBits(4);
                        int riceModB = (int)ReadBits(3);
                        int numB = (int)ReadBits(5);
                        for (int i = 0; i < numB; i++) coefB[i] = (short)ReadBits(16);
                        if (Overrun || shift > 31 || !PredictorParamsOk(predTypeA, quantA, numA) || !PredictorParamsOk(predTypeB, quantB, numB))
                            return false;

                        if (uncompressedBytes != 0)
                            for (int i = 0; i < outputsamples; i++)
                            {
                                uncA[i] = (int)ReadBits(uncompressedBytes * 8);
                                uncB[i] = (int)ReadBits(uncompressedBytes * 8);
                            }

                        if (!EntropyRiceDecode(predErrA, outputsamples, readSampleSize, riceInitialHistory, riceKModifier,
                            riceModA * riceHistoryMult / 4, (1 << riceKModifier) - 1)) return false;
                        PredictorDecompress(predErrA, outA, outputsamples, readSampleSize, coefA, numA, quantA);

                        if (!EntropyRiceDecode(predErrB, outputsamples, readSampleSize, riceInitialHistory, riceKModifier,
                            riceModB * riceHistoryMult / 4, (1 << riceKModifier) - 1)) return false;
                        PredictorDecompress(predErrB, outB, outputsamples, readSampleSize, coefB, numB, quantB);
                    }
                    else
                    {
                        for (int i = 0; i < outputsamples; i++)
                        {
                            outA[i] = SignExtend((int)ReadBits(sampleSize), sampleSize);
                            outB[i] = SignExtend((int)ReadBits(sampleSize), sampleSize);
                        }
                        if (Overrun) return false;
                    }
                    // deinterlace_16
                    if (leftWeight != 0)
                    {
                        for (int i = 0; i < outputsamples; i++)
                        {
                            int midRight = outA[i];
                            int difference = outB[i];
                            short right = (short)(midRight - ((difference * leftWeight) >> shift));
                            short left = (short)(right + difference);
                            pcm[2 * i] = left;
                            pcm[2 * i + 1] = right;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < outputsamples; i++)
                        {
                            pcm[2 * i] = (short)outA[i];
                            pcm[2 * i + 1] = (short)outB[i];
                        }
                    }
                    break;
                }
                default:
                    return false;
            }
            outputSamplesDone = outputsamples;
            return true;
        }

        /// <summary>Predictor type 0 only; a non-zero coefficient count needs a shift of at least 1 (the rounding term is 1 &lt;&lt; (quant - 1)).</summary>
        static bool PredictorParamsOk(int predType, int quant, int coefNum) =>
            predType == 0 && coefNum >= 0 && coefNum <= 31 && (coefNum == 0 || coefNum == 0x1f || quant >= 1);

        // ---- bit reader (big endian) ------------------------------------------------------------------

        int At(int i) => i < end ? buf[i] : 0;   // reading past the end yields zeros, the caller checks for overrun

        uint ReadBits16(int bits)
        {
            uint result = (uint)((At(pos) << 16) | (At(pos + 1) << 8) | At(pos + 2));
            result <<= acc;
            result &= 0x00ffffff;
            result >>= 24 - bits;
            int na = acc + bits;
            pos += na >> 3;
            acc = na & 7;
            return result;
        }

        uint ReadBits(int bits)
        {
            uint result = 0;
            if (bits > 16)
            {
                bits -= 16;
                result = ReadBits16(16) << bits;
            }
            result |= ReadBits16(bits);
            return result;
        }

        int ReadBit()
        {
            int result = At(pos);
            result <<= acc;
            result = (result >> 7) & 1;
            int na = acc + 1;
            pos += na / 8;
            acc = na % 8;
            return result;
        }

        void UnreadBits(int bits)
        {
            int na = acc - bits;
            pos += na >> 3;
            acc = na & 7;
        }

        static int Clz(int input)
        {
            uint v = (uint)input;
            if (v == 0) return 32;
            int n = 0;
            if ((v & 0xFFFF0000) == 0) { n += 16; v <<= 16; }
            if ((v & 0xFF000000) == 0) { n += 8; v <<= 8; }
            if ((v & 0xF0000000) == 0) { n += 4; v <<= 4; }
            if ((v & 0xC0000000) == 0) { n += 2; v <<= 2; }
            if ((v & 0x80000000) == 0) n += 1;
            return n;
        }

        // ---- entropy ------------------------------------------------------------------------------------

        const int RiceThreshold = 8;

        int EntropyDecodeValue(int readSampleSize, int k, int riceKModifierMask)
        {
            int x = 0;
            while (x <= RiceThreshold && ReadBit() != 0) x++;
            if (x > RiceThreshold)
            {
                int value = (int)ReadBits(readSampleSize);
                value &= (int)(0xffffffffu >> (32 - readSampleSize));
                x = value;
            }
            else if (k != 1)
            {
                int extraBits = (int)ReadBits(k);
                x *= ((1 << k) - 1) & riceKModifierMask;
                if (extraBits > 1) x += extraBits - 1;
                else UnreadBits(1);
            }
            return x;
        }

        /// <summary>False when the data is not a valid Rice stream (bad k, or it ran past the end of the frame).</summary>
        bool EntropyRiceDecode(int[] output, int outputSize, int readSampleSize, int initialHistory, int kModifier,
            int historyMult, int kModifierMask)
        {
            int history = initialHistory;
            int signModifier = 0;
            for (int outputCount = 0; outputCount < outputSize; outputCount++)
            {
                if (pos > end) return false;                 // ran past the frame: stop, do not decode zeros forever
                int k = 31 - kModifier - Clz((history >> 9) + 3);
                if (k < 0) k += kModifier; else k = kModifier;
                if (k < 0 || k > 32) return false;            // a bad history left a nonsense bit count

                int decoded = EntropyDecodeValue(readSampleSize, k, -1);
                decoded += signModifier;
                int final = (decoded + 1) / 2;
                if ((decoded & 1) != 0) final = -final;
                output[outputCount] = final;
                signModifier = 0;

                history += decoded * historyMult - ((history * historyMult) >> 9);
                if (decoded > 0xFFFF) history = 0xFFFF;

                if (history < 128 && outputCount + 1 < outputSize)
                {
                    signModifier = 1;
                    k = Clz(history) + ((history + 16) / 64) - 24;
                    if (k < 0 || k > 32) return false;
                    int blockSize = EntropyDecodeValue(16, k, kModifierMask);
                    if (blockSize > 0)
                    {
                        int room = outputSize - outputCount - 1;
                        if (blockSize > room) blockSize = room;   // the reference would overrun its buffer here
                        Array.Clear(output, outputCount + 1, blockSize);
                        outputCount += blockSize;
                    }
                    if (blockSize > 0xFFFF) signModifier = 0;
                    history = 0;
                }
            }
            return !Overrun;
        }

        // ---- prediction ---------------------------------------------------------------------------------

        static int SignExtend(int val, int bits) => (val << (32 - bits)) >> (32 - bits);

        static int SignOnly(int v) => v < 0 ? -1 : (v > 0 ? 1 : 0);

        static void PredictorDecompress(int[] err, int[] o, int size, int readSampleSize, short[] coef, int num, int quant)
        {
            o[0] = err[0];
            if (num == 0)
            {
                if (size > 1) Array.Copy(err, 1, o, 1, size - 1);
                return;
            }
            if (num == 0x1f)
            {
                for (int i = 0; i < size - 1; i++)
                    o[i + 1] = SignExtend(o[i] + err[i + 1], readSampleSize);
                return;
            }
            for (int li = 0; li < num && li + 1 < size; li++)
                o[li + 1] = SignExtend(o[li] + err[li + 1], readSampleSize);

            int bo = 0;
            for (int i = num + 1; i < size; i++)
            {
                int sum = 0;
                int errorVal = err[i];
                for (int j = 0; j < num; j++)
                    sum += (o[bo + num - j] - o[bo]) * coef[j];

                int outval = (1 << (quant - 1)) + sum;
                outval >>= quant;
                outval = outval + o[bo] + errorVal;
                outval = SignExtend(outval, readSampleSize);
                o[bo + num + 1] = outval;

                if (errorVal > 0)
                {
                    int pn = num - 1;
                    while (pn >= 0 && errorVal > 0)
                    {
                        int val = o[bo] - o[bo + num - pn];
                        int sign = SignOnly(val);
                        coef[pn] -= (short)sign;
                        val *= sign;
                        errorVal -= (val >> quant) * (num - pn);
                        pn--;
                    }
                }
                else if (errorVal < 0)
                {
                    int pn = num - 1;
                    while (pn >= 0 && errorVal < 0)
                    {
                        int val = o[bo] - o[bo + num - pn];
                        int sign = -SignOnly(val);
                        coef[pn] -= (short)sign;
                        val *= sign;
                        errorVal -= (val >> quant) * (num - pn);
                        pn--;
                    }
                }
                bo++;
            }
        }
    }
}
