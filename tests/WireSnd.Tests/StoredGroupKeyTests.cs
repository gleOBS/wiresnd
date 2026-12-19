using System;
using System.Security.Cryptography;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    public class StoredGroupKeyTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BlankDuplicateCannotOpenAProtectedGroup(bool readable)
        {
            var key = new StoredGroupKey();
            key.LoadSettings(new[] { "GroupKeyDpapi=opaque==", "groupkeydpapi =  " },
                _ => readable ? "phrase" : throw new CryptographicException());
            Assert.Equal("opaque==", key.Encoded);
            Assert.Equal(!readable, key.Unreadable);
            Assert.Equal(readable ? "phrase" : "", key.Value);
        }

        [Fact]
        public void LegacyUnkeyedSettingsRemainOpen()
        {
            var key = new StoredGroupKey();
            key.LoadSettings(new[] { "Source=1", "GroupKeyDpapi=" }, _ => throw new InvalidOperationException());
            Assert.Empty(key.Encoded);
            Assert.False(key.Unreadable);
        }

        [Fact]
        public void UnreadableKeySurvivesUntilConfirmedReset()
        {
            var key = new StoredGroupKey();
            key.Load("opaque", _ => throw new CryptographicException());
            Assert.True(key.Unreadable);
            Assert.False(key.TryChange("", false, null, _ => throw new InvalidOperationException()));
            Assert.Equal("opaque", key.Encoded);
            Assert.True(key.TryChange("", true, null, x => x == ""));
            Assert.False(key.Unreadable);
            Assert.Empty(key.Encoded);
        }

        [Fact]
        public void BothProtectionAndFileWriteMustSucceedBeforeChangingTheKey()
        {
            var key = new StoredGroupKey();
            key.Load("original", _ => "old");
            Assert.False(key.TryChange("new", false, _ => throw new CryptographicException(),
                _ => throw new InvalidOperationException()));
            Assert.False(key.TryChange("new", false, _ => "protected", _ => false));
            Assert.Equal("original", key.Encoded);
            Assert.Equal("old", key.Value);
        }

        [Fact]
        public void ReplacementRecoversAfterInvalidEncoding()
        {
            var key = new StoredGroupKey();
            key.Load("invalid", _ => throw new FormatException());
            Assert.True(key.Unreadable);
            Assert.True(key.TryChange("new", false, _ => "replacement", x => x == "replacement"));
            Assert.False(key.Unreadable);
            Assert.Equal("new", key.Value);
            Assert.Equal("replacement", key.Encoded);
        }
    }
}
