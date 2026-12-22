using System;
using WireSnd.Platform.Windows.Interop;
using Xunit;

namespace WireSnd.Tests
{
    public class ActivationResultTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TimedOutOrInterruptedWaitKeepsBuffersUntilLateCompletion(bool timeout)
        {
            int clients = 0, buffers = 0;
            var state = new ActivationResult(_ => clients++, () => buffers++);
            using (state)
            {
                if (timeout) Assert.Throws<TimeoutException>(() => state.Wait<object>(0));
                else Assert.Throws<ArgumentOutOfRangeException>(() => state.Wait<object>(-2));
            }
            Assert.Equal(0, buffers);
            state.Complete(0, new object());
            state.Dispose();
            Assert.Equal(1, clients);
            Assert.Equal(1, buffers);
        }

        [Fact]
        public void OnlySuccessfulWaitTransfersClientOwnership()
        {
            int clients = 0, buffers = 0;
            var client = new object();
            ActivationResult Start() => new ActivationResult(_ => clients++, () => buffers++);
            using (var state = Start())
            {
                state.Complete(0, client);
                Assert.Same(client, state.Wait<object>(0));
            }
            Assert.Equal(0, clients);
            Assert.Equal(1, buffers);
            using (var state = Start())
            {
                state.Complete(0, client);
                Assert.Throws<InvalidCastException>(() => state.Wait<string>(0));
            }
            Assert.Equal(1, clients);
            Assert.Equal(2, buffers);
            using (Start()) { } // synchronous submission failure
            Assert.Equal(3, buffers);
        }
    }
}
