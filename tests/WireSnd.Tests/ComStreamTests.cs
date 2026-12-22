using System;
using System.IO;
using WireSnd.Platform.Windows;
using Xunit;

namespace WireSnd.Tests
{
    public class ComStreamTests
    {
        static void CheckError(uint expected, Action operation)
        {
            var failure = Record.Exception(operation);
            Assert.NotNull(failure);
            Assert.Equal(unchecked((int)expected), failure.HResult);
        }

        [Fact]
        public void ReadAndSeekKeepOriginalFailureAndReportEFail()
        {
            var body = new MemoryStream();
            var stream = new ComStream(body);
            body.Dispose();
            CheckError(0x80004005, () => stream.Read(new byte[1], 1, IntPtr.Zero));
            var read = Assert.IsType<ObjectDisposedException>(stream.LastError);
            CheckError(0x80004005, () => stream.Seek(0, 0, IntPtr.Zero));
            Assert.IsType<ObjectDisposedException>(stream.LastError);
            Assert.NotSame(read, stream.LastError);
        }

        [Fact]
        public void UnsupportedStreamOperationsKeepTheirStorageAndComErrors()
        {
            using var body = new MemoryStream(new byte[] { 7, 9 });
            var stream = new ComStream(body);
            CheckError(0x80030005, () => stream.Write(new byte[1], 1, IntPtr.Zero));
            CheckError(0x80030005, () => stream.SetSize(0));
            CheckError(0x80004001, () => stream.CopyTo(null, 1, IntPtr.Zero, IntPtr.Zero));
            CheckError(0x80004001, stream.Revert);
            CheckError(0x80004001, () => stream.Clone(out _));
            CheckError(0x80030001, () => stream.LockRegion(0, 1, 0));
            CheckError(0x80030001, () => stream.UnlockRegion(0, 1, 0));
            Assert.Null(stream.LastError);
            stream.Stat(out var stat, 0);
            Assert.Equal(2, stat.cbSize);
            stream.Seek(1, 0, IntPtr.Zero);
            var data = new byte[2];
            stream.Read(data, data.Length, IntPtr.Zero);
            Assert.Equal(new byte[] { 9, 0 }, data);
        }
    }
}
