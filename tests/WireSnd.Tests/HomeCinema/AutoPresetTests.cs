using System;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    /// <summary>The Auto preset on synthetic signals that have the traits it looks for. Real recordings are not covered.</summary>
    public class AutoPresetTests
    {
        const int Fs = 48000, Block = 480;

        /// <summary>Noise syllables of 180 ms with 120 ms gaps, the same in both channels.</summary>
        static (float, float) Speech(Random rnd, int i)
        {
            float x = i % (Fs * 3 / 10) < Fs * 18 / 100 ? (float)(rnd.NextDouble() - 0.5) * 0.4f : 0;
            return (x, x);
        }

        /// <summary>A sustained chord with a slow beat and some width.</summary>
        static (float, float) Music(Random rnd, int i)
        {
            double t = (double)i / Fs, beat = 0.8 + 0.2 * Math.Sin(2 * Math.PI * 2 * t);
            double m = Math.Sin(2 * Math.PI * 440 * t) + Math.Sin(2 * Math.PI * 660 * t), s = Math.Sin(2 * Math.PI * 554 * t);
            return ((float)(0.1 * beat * (m + s)), (float)(0.1 * beat * (m - s)));
        }

        /// <summary>Wide sound in bursts: neither steady nor in the middle.</summary>
        static (float, float) Film(Random rnd, int i)
        {
            float level = i % Fs < Fs / 3 ? 0.5f : 0.02f;
            return ((float)(rnd.NextDouble() - 0.5) * level, (float)(rnd.NextDouble() - 0.5) * level);
        }

        static float[][] Run(Upmixer u, Func<Random, int, (float, float)> signal, double seconds)
        {
            var rnd = new Random(5);
            int frames = (int)(seconds * Fs) / Block * Block;
            float[] l = new float[frames], r = new float[frames];
            for (int i = 0; i < frames; i++) (l[i], r[i]) = signal(rnd, i);
            var o = Enumerable.Range(0, Upmixer.Channels).Select(_ => new float[frames]).ToArray();
            u.Process(l, r, o, frames);
            return o;
        }

        static Upmixer Auto() => new Upmixer(FactoryPresets.Get(FactoryPresets.Auto).Upmix, Fs);

        /// <summary>Auto as profiles saved before 0.3.4 have it.</summary>
        static Upmixer EarlierAuto()
        {
            var u = FactoryPresets.Get(FactoryPresets.Auto).Upmix;
            u.AllSpeakerMusic = 0;
            u.VoiceInFront = false;
            return new Upmixer(u, Fs);
        }

        static double Rms(float[] b) => Math.Sqrt(b.Skip(b.Length - Fs).Sum(x => (double)x * x) / Fs);

        [Fact]
        public void SpeechMusicAndTheRestAreTold()
        {
            foreach (var (signal, expected) in new (Func<Random, int, (float, float)>, StereoContent)[]
                { (Speech, StereoContent.Speech), (Music, StereoContent.Music), (Film, StereoContent.Mixed) })
            {
                var u = Auto();
                Assert.Equal(StereoContent.Mixed, u.Content);
                Run(u, signal, 12);
                Assert.Equal(expected, u.Content);
            }
        }

        [Fact]
        public void SilenceKeepsTheAnswerAndANewContentReplacesIt()
        {
            var u = Auto();
            Run(u, Speech, 12);
            Run(u, (rnd, i) => (0, 0), 20);
            Assert.Equal(StereoContent.Speech, u.Content);
            Run(u, Music, 15);
            Assert.Equal(StereoContent.Music, u.Content);
            Run(u, (rnd, i) => (0, 0), 20);
            Assert.Equal(StereoContent.Music, u.Content);
        }

        [Fact]
        public void EarlierAutoSendsSpeechToTheCentreAndKeepsMusicWide()
        {
            var speech = Run(EarlierAuto(), Speech, 12);
            Assert.True(Rms(speech[Upmixer.FC]) > 2 * Rms(speech[Upmixer.FL]));
            Assert.True(Rms(speech[Upmixer.SL]) < 0.1 * Rms(speech[Upmixer.FC]));

            var universal = new Upmixer(FactoryPresets.Get(FactoryPresets.Universal).Upmix, Fs);
            var before = Run(universal, Music, 12);
            var music = Run(EarlierAuto(), Music, 12);
            Assert.True(Rms(music[Upmixer.FC]) < 0.8 * Rms(before[Upmixer.FC]));
            Assert.True(Rms(music[Upmixer.FL]) >= Rms(before[Upmixer.FL]));

            var film = Run(EarlierAuto(), Film, 12);
            Assert.True(Rms(film[Upmixer.SL]) > Rms(Run(new Upmixer(universal.Settings, Fs), Film, 12)[Upmixer.SL]));
        }

        [Fact]
        public void MusicPlaysOnEverySpeaker()
        {
            var music = Run(Auto(), Music, 25);
            Assert.InRange(Rms(music[Upmixer.SL]) / Rms(music[Upmixer.FL]), 0.9, 1.1);
            Assert.InRange(Rms(music[Upmixer.SR]) / Rms(music[Upmixer.FR]), 0.9, 1.1);
            Assert.True(Rms(music[Upmixer.FC]) > 0.5 * Rms(music[Upmixer.FL]));
            // the sides stay apart: the left rear plays the left channel, not a mix
            var left = Run(Auto(), (rnd, i) => (Music(rnd, i).Item1, 0), 25);
            Assert.True(Rms(left[Upmixer.SR]) < 0.1 * Rms(left[Upmixer.SL]));
        }

        [Fact]
        public void AVoiceComesFromTheFrontsOnlyAloneAndOverWideSound()
        {
            // the second one is a voice over effects, taken for mixed content: the part common to both channels is the voice
            (float, float) VoiceOverFilm(Random rnd, int i)
            {
                float voice = Speech(rnd, i).Item1, wide = Film(rnd, i).Item1;
                return (voice + wide, voice - wide);
            }
            foreach (var signal in new Func<Random, int, (float, float)>[] { Speech, VoiceOverFilm })
            {
                var o = Run(Auto(), signal, 12);
                Assert.Equal(0, Rms(o[Upmixer.FC]));
                Assert.True(Rms(o[Upmixer.FL]) > 0.01);
                var plain = Run(new Upmixer(new UpmixSettings { Mode = UpmixMode.Direct }, Fs), signal, 12);
                Assert.InRange(Rms(o[Upmixer.FL]) / Rms(plain[Upmixer.FL]), 0.99, 1.01);
            }
            var alone = Run(Auto(), Speech, 12);
            Assert.True(Rms(alone[Upmixer.SL]) < 1e-4 * Rms(alone[Upmixer.FL]));
            var film = Run(Auto(), Film, 12);
            Assert.True(Rms(film[Upmixer.SL]) > 0.1 * Rms(film[Upmixer.FL]));   // the ambience stays
        }

        [Fact]
        public void TheCentreCopyOfMusicHasNoBass()
        {
            (float, float) Tone(Random rnd, int i) { float x = (float)(0.2 * Math.Sin(2 * Math.PI * 60 * i / Fs)); return (x, x); }
            // the detector hears the voice band only, so a steady tone keeps it on music
            var o = Run(Auto(), (rnd, i) => { var (l, r) = Music(rnd, i); var (b, _) = Tone(rnd, i); return (l * 0.01f + b, r * 0.01f + b); }, 25);
            Assert.True(Rms(o[Upmixer.SL]) > 0.9 * Rms(o[Upmixer.FL]));
            Assert.True(Rms(o[Upmixer.FC]) < 0.05 * Rms(o[Upmixer.FL]));
        }

        [Fact]
        public void AllSpeakerMusicIsSavedAndOldProfilesStayAsTheyWere()
        {
            var p = DefaultProfiles.OwnerSetup();
            p.Sound = FactoryPresets.Get(FactoryPresets.Auto);
            string json = ProfileJson.Write(p);
            Assert.Equal(1, ProfileJson.Read(json).Profile.Sound.Upmix.AllSpeakerMusic);
            string old = System.Text.RegularExpressions.Regex.Replace(json, ",\\s*\"(allSpeakerMusic|voiceInFront)\":\\s*(1|true)", "");
            Assert.NotEqual(json, old);
            Assert.Equal(0, ProfileJson.Read(old).Profile.Sound.Upmix.AllSpeakerMusic);
            Assert.True(ProfileJson.Read(json).Profile.Sound.Upmix.VoiceInFront);
            Assert.False(ProfileJson.Read(old).Profile.Sound.Upmix.VoiceInFront);
        }

        [Fact]
        public void ChangesAreGradual()
        {
            // a steady tone in the middle is taken for music in the end: the centre comes in without a jump
            var u = new Upmixer(FactoryPresets.Get(FactoryPresets.Auto).Upmix, Fs, Block);
            var o = Run(u, (rnd, i) => { float x = (float)(0.3 * Math.Sin(2 * Math.PI * 1000 * i / Fs)); return (x, x); }, 12)[Upmixer.FC];
            double previous = o.Skip(Fs / 2 - Block).Take(Block).Max();
            for (int at = Fs / 2; at + Block <= o.Length; at += Block)
            {
                double level = o.Skip(at).Take(Block).Max();
                Assert.InRange(level - previous, -0.005, 0.005);
                previous = level;
            }
            Assert.InRange(previous, 0.35, 0.45);
        }

        [Fact]
        public void AutoAllocatesNothing()
        {
            var u = Auto();
            float[] l = Enumerable.Repeat(0.1f, Block).ToArray(), r = new float[Block];
            var o = Enumerable.Range(0, Upmixer.Channels).Select(_ => new float[Block]).ToArray();
            for (int i = 0; i < 300; i++) u.Process(l, r, o, Block);
            Assert.Equal(0, Hc.AllocatedBytes(() => { for (int i = 0; i < 300; i++) u.Process(l, r, o, Block); }));
        }

        [Fact]
        public void TheEngineReportsTheContentOnlyForStereoSound()
        {
            var p = DefaultProfiles.OwnerSetup();
            Assert.Null(new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo).AutoContent);
            p.Sound = FactoryPresets.Get(FactoryPresets.Auto);
            Assert.Equal(StereoContent.Mixed, new HomeCinemaEngine(p, Fs, ChannelLayout.Stereo).AutoContent);
            var native = new HomeCinemaEngine(p, Fs, ChannelLayout.Surround51Back);
            Assert.Null(native.AutoContent);
            var input = new float[2 * Fs * 6];
            for (int i = 0; i < 2 * Fs; i++) input[i * 6] = (float)(0.1 * Math.Sin(i * 0.1));
            native.Process(input, 2 * Fs, new[] { new float[2 * Fs * 4], new float[2 * Fs * 2] });
            Assert.True(native.StereoInNativeSource);
            Assert.NotNull(native.AutoContent);
            Assert.Equal(UpmixMode.Auto, ProfileJson.Read(ProfileJson.Write(p)).Profile.Sound.Upmix.Mode);
        }
    }
}
