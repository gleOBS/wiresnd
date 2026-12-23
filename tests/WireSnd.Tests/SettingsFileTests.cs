using System;
using System.IO;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    public sealed class SettingsFileTests : IDisposable
    {
        readonly string dir = Directory.CreateTempSubdirectory("wiresnd-settings").FullName;

        string Main => Path.Combine(dir, "settings.ini");
        string Backup => Main + ".bak";

        public void Dispose() => Directory.Delete(dir, true);

        [Theory]
        [InlineData("")]
        [InlineData("  \r\n\r\n")]
        [InlineData("\0\0\0\0")]
        [InlineData("Source=1\r\n\0\0")]
        [InlineData("garbage\r\nUnknown=1\r\n=2")]
        public void DamagedTextIsRecognised(string text) => Assert.True(SettingsFile.IsDamaged(text));

        [Theory]
        [InlineData("Source=1")]
        [InlineData("Output0=1|a|2|100|0|0|x")]
        [InlineData("InputRule0=B|id|name")]
        [InlineData("CinemaTestDb=-36")]
        [InlineData("GroupKeyDpapi=")]
        public void AKnownLineMakesTheFileUsable(string text) => Assert.False(SettingsFile.IsDamaged(text));

        [Fact]
        public void NoFilesMeansFirstRun() => Assert.Equal(SettingsSource.Missing, SettingsFile.Read(Main, out _));

        [Fact]
        public void WriteKeepsThePreviousFileAsBackupWithByteOrderMark()
        {
            SettingsFile.Write(Main, ["Volume=1"]);
            Assert.False(File.Exists(Backup));
            SettingsFile.Write(Main, ["Volume=2"]);
            Assert.Equal(SettingsSource.Main, SettingsFile.Read(Main, out var lines));
            Assert.Equal("Volume=2", Assert.Single(lines));
            Assert.Equal("Volume=1", Assert.Single(File.ReadAllLines(Backup)));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(Main)[..3]);
            Assert.False(File.Exists(Main + ".tmp"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DamagedOrMissingFileIsReadFromTheBackup(bool missing)
        {
            File.WriteAllText(Backup, "Volume=7");
            if (!missing) File.WriteAllBytes(Main, new byte[64]);
            Assert.Equal(SettingsSource.Backup, SettingsFile.Read(Main, out var lines));
            Assert.Equal("Volume=7", Assert.Single(lines));
        }

        [Fact]
        public void DamagedFileNeverReplacesAGoodBackup()
        {
            File.WriteAllText(Backup, "Volume=7");
            File.WriteAllBytes(Main, new byte[64]);
            SettingsFile.Write(Main, ["Volume=8"]);
            Assert.Equal("Volume=7", File.ReadAllText(Backup));
            Assert.Equal("Volume=8", Assert.Single(File.ReadAllLines(Main)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void DamagedFileWithoutAGoodBackupIsReported(string backup)
        {
            File.WriteAllText(Main, "");
            if (backup != null) File.WriteAllText(Backup, backup);
            Assert.Equal(SettingsSource.Damaged, SettingsFile.Read(Main, out _));
        }

        [Fact]
        public void FailingBackupDoesNotFailTheSave()
        {
            SettingsFile.Write(Main, ["Volume=1"]);
            Directory.CreateDirectory(Backup);   // nothing can be written under this name
            SettingsFile.Write(Main, ["Volume=2"]);
            SettingsFile.RefreshBackup(Main);
            Assert.Equal("Volume=2", Assert.Single(File.ReadAllLines(Main)));
        }

        [Fact]
        public void RefreshedBackupCannotBringBackARemovedKey()
        {
            SettingsFile.Write(Main, ["GroupKeyDpapi=old"]);
            SettingsFile.Write(Main, ["GroupKeyDpapi="]);
            SettingsFile.RefreshBackup(Main);
            File.WriteAllText(Main, "");
            Assert.Equal(SettingsSource.Backup, SettingsFile.Read(Main, out var lines));
            Assert.Equal("GroupKeyDpapi=", Assert.Single(lines));
        }

        [Fact]
        public void DamagedFileIsKeptAsideAndNoLongerBlocksSaving()
        {
            File.WriteAllText(Main + ".damaged", "older");
            File.WriteAllText(Main, "\0\0");
            Assert.True(SettingsFile.SetAside(Main));
            Assert.Equal("\0\0", File.ReadAllText(Main + ".damaged"));
            SettingsFile.Write(Main, ["Volume=3"]);
            Assert.Equal(SettingsSource.Main, SettingsFile.Read(Main, out _));
        }

        [Fact]
        public void OlderCopyKeepsBlocksButNoPermissions() =>
            Assert.Equal(["B|2|b"], SettingsFile.BlocksOnly(["A|1|a", "B|2|b", "A|3|c"]));

        [Fact]
        public void SliderChangesAreWrittenOnceAfterTheyRest()
        {
            long now = 0;
            var save = new SettledSave(() => now, 500);
            int writes = 0;
            for (; now < 3000; now += 100)
            {
                if (now < 1000) save.Start();
                if (save.Take()) writes++;
            }
            Assert.Equal(1, writes);
            save.Start();
            save.Cancel();   // an immediate save has already written it
            now += 1000;
            Assert.False(save.Take());
        }
    }
}
