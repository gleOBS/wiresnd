using System;
using System.IO;
using WireSnd.Inputs.Dlna;
using Xunit;

namespace WireSnd.Tests
{
    public class StreamSpoolerTests
    {
        const long Limit = 64L * 1024 * 1024;

        /// <summary>Every read delivers <c>chunk</c> bytes and takes one second of the fake clock.</summary>
        sealed class Paced : Stream
        {
            readonly int chunk;
            readonly int reads;
            public int Seconds;

            public Paced(int chunk, int reads = int.MaxValue) { this.chunk = chunk; this.reads = reads; }
            public TimeSpan Elapsed => TimeSpan.FromSeconds(Seconds);

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Seconds >= reads) return 0;
                if (Seconds > 100_000) throw new InvalidOperationException("never refused");
                Seconds++;
                return Math.Min(chunk, count);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public void EndlessRealTimeStreamIsRefusedAfterAMinute()
        {
            var radio = new Paced(16_000);       // 128 kbit/s
            Assert.Throws<NotSupportedException>(() => StreamSpooler.ReadAll(radio, Limit, () => radio.Elapsed));
            Assert.InRange(radio.Seconds, 61, 62);
        }

        [Fact]
        public void EndlessFastStreamIsRefusedBySize()
        {
            var fast = new Paced(65536);
            Assert.Throws<NotSupportedException>(() => StreamSpooler.ReadAll(fast, 1024 * 1024, () => TimeSpan.Zero));
            Assert.Equal(17, fast.Seconds);
        }

        [Fact]
        public void FiniteStreamsAreReadWholeAlsoWhenADownloadTakesLong()
        {
            var shortOne = new Paced(16_000, 30);
            Assert.Equal(480_000, StreamSpooler.ReadAll(shortOne, Limit, () => shortOne.Elapsed).Length);
            var slowFile = new Paced(65536, 200);      // 128 KB/s for 100 s: well above real time
            var data = StreamSpooler.ReadAll(slowFile, Limit, () => slowFile.Elapsed / 2);
            Assert.Equal(200L * 65536, data.Length);
            Assert.Equal(0, data.Position);
        }
    }
}
