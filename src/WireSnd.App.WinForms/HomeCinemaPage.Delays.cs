using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using WireSnd.Core.HomeCinema;
using WireSnd.Core.Localization;

namespace WireSnd.App.WinForms
{
    /// <summary>Around the delay measurement: how loud it is, a question before a doubtful result is used, and the way back.</summary>
    sealed partial class HomeCinemaPage
    {
        const int MeasureRounds = 3;
        /// <summary>The profile as it was before the last measured (or restored) delays; only its delays are read back.</summary>
        static string EarlierDelaysPath => Path.Combine(Path.GetDirectoryName(ProfilePath), "homecinema-delays.json");

        readonly Label lblTestLevel = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        readonly NumericUpDown testLevel = new NumericUpDown { Minimum = -60, Maximum = -12, Value = -36 };
        readonly Button btnTrial = new Button { AutoSize = true };
        readonly Button useDelays = new Button { AutoSize = true, Tag = "primary" }, keepDelays = new Button { AutoSize = true };
        readonly Button undoDelays = new Button { AutoSize = true };
        readonly FlowLayoutPanel question = Column();
        readonly Label changes = new Label { AutoSize = true, UseMnemonic = false };
        // the chosen speaker's own delay; here, not beside the map, so that it is not changed by accident
        readonly Label lblTrimDelay = new Label { AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false };
        readonly NumericUpDown trimDelay = Number(0, 2000);
        FlowLayoutPanel trimDelayRow;
        // Delays need a restart: once, after the last change.
        readonly Timer delayTimer = new Timer { Interval = 700 };
        LatencyCalibration trial;
        LatencyCalibration askedCalibration;
        List<DeviceLatencyResult> askedResults;

        /// <summary>The sweeps never play louder than the volume slider.</summary>
        double TestLevelDb => Math.Min((double)testLevel.Value, Volume);

        void InitDelays(Settings settings)
        {
            testLevel.Width = ScaleWidth(70);
            testLevel.Value = settings.CinemaTestDb;
            testLevel.ValueChanged += (s, e) =>
            {
                settings.CinemaTestDb = (int)testLevel.Value;
                settings.SaveSoon();
            };
            btnTrial.Click += (s, e) => PlayTrial();
            useDelays.Click += (s, e) => AnswerDelays(true);
            keepDelays.Click += (s, e) => AnswerDelays(false);
            undoDelays.Click += (s, e) => RestoreDelays();
            changes.MaximumSize = new Size(ScaleWidth(560), 0);
            question.Controls.AddRange(new Control[] { changes, Row(useDelays, keepDelays) });
            question.Visible = false;
            lblMic.MaximumSize = new Size(ScaleWidth(560), 0);
            trimDelayRow = Row(lblTrimDelay, trimDelay);
            trimDelay.ValueChanged += (s, e) => EditDelay();
            delayTimer.Tick += (s, e) => RestartForDelays();
            delays.Controls.AddRange(new Control[] { lblMic, Row(cmbMic, btnMeasure), Row(lblTestLevel, testLevel, btnTrial), perChannel, trimDelayRow, question, undoDelays });
        }

        /// <summary>The typed delay goes to the chosen speaker. The other of a pair moves by as much, so that a measured
        /// difference between the two stays.</summary>
        void EditDelay()
        {
            if (editing || step != 0 || Choice == null) return;
            double value = (double)trimDelay.Value, moved = value - TrimOf(Choice).DelayMs;
            if (moved == 0) return;
            OwnTrim(Choice).DelayMs = value;
            if (Other != null)
            {
                var trim = OwnTrim(Other);
                trim.DelayMs = Math.Max(0, Math.Min(2000, trim.DelayMs + moved));
            }
            Save();
            DropStaleAttempt();
            ShowQuestion();   // an open question compares with these
            delayTimer.Stop();
            delayTimer.Start();
        }

        void RestartForDelays(Action afterStart = null)
        {
            delayTimer.Stop();
            if (step != 0 || !Running) return;
            StopRuntime(null);
            StartRuntime(afterStart: afterStart);
        }

        void DelayTexts()
        {
            lblTestLevel.Text = testLevel.AccessibleName = L.T("hc.testLevel");
            btnTrial.Text = L.T("hc.trial");
            useDelays.Text = L.T("hc.delaysUse");
            keepDelays.Text = L.T("hc.delaysKeep");
            undoDelays.Text = L.T("hc.delaysUndo");
            bool free = calibration == null && trial == null && !CinemaRefresh.Busy(Starting, waitingForDevice);
            testLevel.Enabled = calibration == null;
            // In the wizard nothing plays yet: the trial starts Home Cinema by itself, as the measurement does.
            btnTrial.Enabled = free && selected && !chkMute.Checked && (Running ? runtime.Test == null : step == 4 && !Active);
            // A start in progress works on a copy of the profile made before the answer.
            useDelays.Enabled = keepDelays.Enabled = free;
            ShowQuestion();
            undoDelays.Visible = step == 0 && File.Exists(EarlierDelaysPath);
            undoDelays.Enabled = free;
        }

        void ShowQuestion()
        {
            question.Visible = askedResults != null;
            if (askedResults == null) return;
            var next = profile.Hardware.Clone();
            if (!askedCalibration.Apply(next, askedResults)) { ForgetQuestion(); return; }   // the devices are others now
            var lines = new List<string> { L.T("hc.delaysList") };
            foreach (var x in DelayChange.Compare(profile.Hardware, next, askedCalibration.PerChannel))
                lines.Add((x.Moved ? "! " : "") + L.T("hc.delaysChange", SpeakerName(x.Device, x.Channel), x.BeforeMs, x.AfterMs));
            changes.Text = string.Join(Environment.NewLine, lines);
        }

        /// <summary>One short sweep on every device at the chosen level, so that the loudness is no surprise.</summary>
        void PlayTrial()
        {
            if (step == 4 && !Active) { StartRuntime(afterStart: PlayTrial); return; }
            if (!Running || runtime.Test != null || calibration != null || chkMute.Checked) return;
            if (delayTimer.Enabled) { RestartForDelays(PlayTrial); return; }
            try
            {
                trial = new LatencyCalibration(profile.Hardware, 48000, 0, TestLevelDb, spacingSeconds: 0.6, leadSeconds: 0.1);
                trial.Record(new float[1], 1, 1);   // the runtime waits for the first microphone sample; there is none here
                runtime.Test = trial;
            }
            catch (Exception e) { trial = null; Status(DeviceError(e)); }
            ApplyTexts();
            ShowTest();
        }

        void EndTrialWhenDone()
        {
            if (trial == null || runtime?.Test == trial && !trial.Done) return;
            if (runtime?.Test == trial) runtime.Test = null;
            trial = null;
            ApplyTexts();
        }

        void ForgetQuestion()
        {
            askedCalibration = null;
            askedResults = null;
            question.Visible = false;
        }

        string SpeakerName(int d, int c)
        {
            var device = profile.Hardware.Devices[d];
            return device.Name + " · " + (c + 1) + " · " + Speakers.Describe(profile, device)[c];
        }

        /// <summary>Uses the result, or shows what would change and waits for an answer. Returns true when it was applied.</summary>
        bool ReviewDelays(LatencyCalibration cal, List<DeviceLatencyResult> results, List<string> lines)
        {
            var next = profile.Hardware.Clone();
            if (!cal.Apply(next, results))
            {
                if (cal.SpreadTooLarge(results)) lines.Insert(0, L.T("hc.measureSpread", LatencyCalibration.MaxChannelSpreadMs));
                else if (results.Exists(r => !r.Steady)) lines.Insert(0, L.T("hc.delaysUnsteady"));
                return false;
            }
            if (DelayChange.NeedsQuestion(profile.Hardware, next, cal.PerChannel))
            {
                askedCalibration = cal;
                askedResults = results;
                lines.Clear();
                lines.Add(L.T("hc.delaysAsk"));
                return false;
            }
            return UseDelays(cal, results, lines);
        }

        bool UseDelays(LatencyCalibration cal, List<DeviceLatencyResult> results, List<string> lines)
        {
            string before = ProfileJson.Write(profile);
            bool had = DelayChange.HasDelays(profile.Hardware);
            // Checks the devices again: they may have changed while the question was open.
            if (!cal.Apply(profile.Hardware, results)) { lines.Insert(0, L.T("hc.setup.changed")); return false; }
            if (had) KeepEarlier(before);
            ShowDelays(cal.PerChannel);
            Save();
            lines.Insert(0, L.T("hc.measureApplied"));
            if (results.Exists(r => r.Confidence < LatencyCalibration.WeakConfidence)) lines.Insert(1, L.T("hc.delaysWeak"));
            return true;
        }

        void AnswerDelays(bool use)
        {
            var cal = askedCalibration;
            var results = askedResults;
            ForgetQuestion();
            if (results == null) return;
            var lines = new List<string>();
            bool applied = use && UseDelays(cal, results, lines);
            if (!use) lines.Add(L.T("hc.delaysKept"));
            ApplyTexts();
            Status(string.Join(Environment.NewLine, lines));
            if (applied) RestartWithDelays();
        }

        /// <summary>Swaps the current delays with the earlier ones, so a second press brings the first ones back.</summary>
        void RestoreDelays()
        {
            if (step != 0 || calibration != null) return;
            ForgetQuestion();
            HomeCinemaProfile earlier = null;
            try { earlier = ProfileJson.Read(File.ReadAllText(EarlierDelaysPath)).Profile; }
            catch (Exception e) { journal(e.Message); }
            string now = ProfileJson.Write(profile);
            if (earlier == null) { Status(L.T("hc.invalid")); return; }
            if (!DelayChange.Copy(earlier.Hardware, profile.Hardware)) { Status(L.T("hc.delaysOther")); ApplyTexts(); return; }
            KeepEarlier(now);
            ShowDelays(true);
            Save();
            ApplyTexts();
            Status(L.T("hc.delaysRestored"));
            RestartWithDelays();
        }

        void KeepEarlier(string json)
        {
            if (step != 0 || protectOriginal) return;   // the wizard's draft is not the saved profile
            try { File.WriteAllText(EarlierDelaysPath, json); }
            catch (Exception e) { journal(e.Message); }
        }

        /// <summary>Puts the profile's delays into the fields; the chosen speaker's too when <paramref name="channels"/>
        /// says that the channel delays were replaced.</summary>
        void ShowDelays(bool channels)
        {
            settingLatency = true;
            try
            {
                for (int d = 0; d < numLatency.Count; d++)
                    numLatency[d].Value = (decimal)Math.Max(0, Math.Min(2000, profile.Hardware.Devices[d].LatencyMs));
                if (channels) ChooseSpeaker();
            }
            finally { settingLatency = false; }
        }

        void RestartWithDelays()
        {
            if (step != 0) return;
            delayTimer.Stop();
            DropStaleAttempt();
            if (!Running) return;
            StopRuntime(null);
            StartRuntime(keepMeasurement: true);
        }
    }
}
