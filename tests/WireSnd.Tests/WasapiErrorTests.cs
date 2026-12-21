using System;
using System.Runtime.InteropServices;
using WireSnd.Platform.Windows;
using Xunit;

namespace WireSnd.Tests
{
    public class WasapiErrorTests
    {
        // .NET turns these HRESULTs of a COM call into ordinary exceptions, not COMException
        [Theory]
        [InlineData(0x80070005u)]
        [InlineData(0x80070057u)]
        [InlineData(0x8007000Eu)]
        [InlineData(0x80004001u)]
        [InlineData(0x80004002u)]
        [InlineData(0x88890004u)]
        public void HResultOfAComCallKeepsItsPlainReason(uint code)
        {
            int hr = unchecked((int)code);
            var thrown = Record.Exception(() => Marshal.ThrowExceptionForHR(hr, new IntPtr(-1)));

            var described = WasapiError.Describe(thrown, "capture", "stage");

            Assert.Equal(hr, described.HResult);
            Assert.Contains(WasapiError.Decode(hr), described.Message);
            Assert.Contains("0x" + code.ToString("X8", System.Globalization.CultureInfo.InvariantCulture), described.Message);
        }

        [Fact]
        public void OwnExceptionKeepsItsMessage()
        {
            var described = WasapiError.Describe(new NotSupportedException("this format"), "capture", "stage");

            Assert.Equal("stage: this format", described.Message);
        }
    }
}
