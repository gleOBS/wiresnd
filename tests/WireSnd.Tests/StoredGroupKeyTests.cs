using System;
using System.Collections.Immutable;
using System.Security.Cryptography;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    public class StoredGroupKeyTests
    {
        static readonly ImmutableArray<string> DuplicateSettings =
            ["GroupKeyDpapi=first", "GroupKeyDpapi=second"];
        static readonly ImmutableArray<string> OriginalValues = ["first", "second"];

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void BlankDuplicateCannotOpenAProtectedGroup(bool readable)
        {
            var key = new StoredGroupKey();
            key.LoadSettings(["GroupKeyDpapi=opaque==", "groupkeydpapi =  "],
                _ => readable ? "phrase" : throw new CryptographicException());
            Assert.Equal("opaque==", Assert.Single(key.EncodedValues));
            Assert.Equal(!readable, key.Unreadable);
            Assert.Equal(readable ? "phrase" : "", key.Value);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ConflictingKeysCannotSilentlySelectTheLastGroup(bool firstUnreadable)
        {
            var key = new StoredGroupKey();
            key.LoadSettings(DuplicateSettings,
                x => firstUnreadable && x == "first" ? throw new CryptographicException() : x + "-value");
            Assert.True(key.Unreadable);
            Assert.Empty(key.Value);
            Assert.Equal(OriginalValues, key.EncodedValues);
            Assert.False(key.TryChange("new", false, _ => "protected", _ => false));
            Assert.Equal(OriginalValues, key.EncodedValues);
            Assert.False(key.TryChange("", false, null, _ => throw new InvalidOperationException()));
        }

        [Fact]
        public void TwoProtectedCopiesOfTheSameKeyStillWork()
        {
            var key = new StoredGroupKey();
            key.LoadSettings(DuplicateSettings, _ => "same");
            Assert.False(key.Unreadable);
            Assert.Equal("same", key.Value);
            Assert.Equal("first", Assert.Single(key.EncodedValues));
        }

        [Fact]
        public void LegacyUnkeyedSettingsRemainOpen()
        {
            var key = new StoredGroupKey();
            key.LoadSettings(["Source=1", "GroupKeyDpapi="], _ => throw new InvalidOperationException());
            Assert.Empty(Assert.Single(key.EncodedValues));
            Assert.False(key.Unreadable);
        }

        [Fact]
        public void UnreadableKeySurvivesUntilConfirmedReset()
        {
            var key = new StoredGroupKey();
            key.Load("opaque", _ => throw new CryptographicException());
            Assert.True(key.Unreadable);
            Assert.False(key.TryChange("", false, null, _ => throw new InvalidOperationException()));
            Assert.Equal("opaque", Assert.Single(key.EncodedValues));
            Assert.True(key.TryChange("", true, null, x => x == ""));
            Assert.False(key.Unreadable);
            Assert.Empty(Assert.Single(key.EncodedValues));
        }

        [Fact]
        public void BothProtectionAndFileWriteMustSucceedBeforeChangingTheKey()
        {
            var key = new StoredGroupKey();
            key.Load("original", _ => "old");
            Assert.False(key.TryChange("new", false, _ => throw new CryptographicException(),
                _ => throw new InvalidOperationException()));
            Assert.False(key.TryChange("new", false, _ => "protected", _ => false));
            Assert.Equal("original", Assert.Single(key.EncodedValues));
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
            Assert.Equal("replacement", Assert.Single(key.EncodedValues));
        }
    }
}
