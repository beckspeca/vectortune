using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace VectorTune
{
    // Regression checks for the device-confirmation gate and the arena geometry helpers.
    public static class MainWindowTests
    {
        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("MainWindow test failed: " + name);
        }

        public static void Run()
        {
            IntPtr a = new IntPtr(11), b = new IntPtr(22), c = new IntPtr(33);

            // Fixed device: move then click from the same handle confirms.
            DeviceGate g = new DeviceGate(a, null);
            Check(g.Feed(a, 0, 0, true) == GateResult.Ignored && !g.Confirmed, "click without movement is not a confirmation");
            Check(g.Feed(b, 3, 0, false) == GateResult.Rejected, "other device movement rejected");
            Check(g.Feed(b, 0, 0, true) == GateResult.Rejected, "other device click rejected");
            Check(g.Feed(b, 0, 0, false) == GateResult.Ignored, "idle packet from other device ignored");
            Check(g.Feed(a, 2, 1, false) == GateResult.Moved, "selected device movement");
            Check(g.Feed(b, 0, 0, true) == GateResult.Rejected && !g.Confirmed, "other device cannot confirm after movement");
            Check(g.Feed(a, 0, 0, true) == GateResult.Confirmed && g.Confirmed, "same device click confirms");
            Check(g.Feed(a, 0, 0, true) == GateResult.Ignored, "confirming click is consumed; later packets ignored");
            Check(g.Selected == a, "selected handle stays the same");

            // Movement and click in one packet confirm.
            g = new DeviceGate(a, null);
            Check(g.Feed(a, 1, 0, true) == GateResult.Confirmed, "move+click packet");

            // Auto selection: only the first moving candidate locks, others are rejected.
            HashSet<IntPtr> pulsar = new HashSet<IntPtr>(); pulsar.Add(a); pulsar.Add(b);
            g = new DeviceGate(IntPtr.Zero, pulsar);
            Check(g.Feed(c, 4, 4, false) == GateResult.Rejected, "non-candidate rejected in auto");
            Check(g.Feed(a, 0, 0, false) == GateResult.Ignored, "candidate without movement does not lock");
            Check(g.Feed(a, 0, 0, true) == GateResult.Ignored && g.Selected == IntPtr.Zero, "candidate click before movement does not lock");
            Check(g.Feed(a, 5, 0, false) == GateResult.Locked && g.Selected == a, "first moving candidate locks");
            Check(g.Feed(b, 5, 0, false) == GateResult.Rejected, "second candidate rejected after lock");
            Check(g.Feed(b, 0, 0, true) == GateResult.Rejected && !g.Confirmed, "second candidate click rejected");
            Check(g.Feed(a, 0, 0, true) == GateResult.Confirmed, "locked candidate click confirms");
            Check(g.Feed(IntPtr.Zero, 1, 1, true) == GateResult.Ignored, "zero handle ignored");

            // Geometry: two distances at the true ratio, hit radius exactly 8% of own distance.
            List<Trial> trials = new List<Trial>();
            double reach = 1200;
            for (int d = 0; d < 8; d++)
                foreach (double f in new double[] { 0.65, 1.15 })
                {
                    double angle = d * Math.PI / 4;
                    trials.Add(new Trial { Direction = d, TargetX = Math.Cos(angle) * reach * f, TargetY = Math.Sin(angle) * reach * f });
                }
            List<double> distances = ArenaMath.DistinctDistances(trials);
            Check(distances.Count == 2, "two distinct distances");
            Check(Math.Abs(distances[0] - 780) < 1e-6 && Math.Abs(distances[1] - 1380) < 1e-6, "0.65x and 1.15x distances");
            Check(Math.Abs(ArenaMath.MaxDistance(trials) - 1380) < 1e-6, "max distance");
            double scale = 300 / ArenaMath.MaxDistance(trials);
            Check(Math.Abs(ArenaMath.HitRadius(distances[0]) * scale - 0.08 * 780 * scale) < 1e-9, "near hit radius is 8%");
            Check(Math.Abs(ArenaMath.HitRadius(distances[1]) * scale - 24) < 1e-9, "far hit radius is 8% of 300px = 24px");
            Check(ArenaMath.HitRadius(distances[0]) < ArenaMath.HitRadius(distances[1]), "radius differs by distance");
        }
    }

    // Compiled only into SessionTests.exe. Use the real buttons, session and profile pipeline in a
    // hidden form. Synthetic packets and a fake filter child never change the system pointer.
    public sealed partial class MainWindow
    {
        // This override exists only in SessionTests.exe. Layout the idle results view without activating it.
        protected override bool ShowWithoutActivation { get { return true; } }

        static void PressTestButton(Button button)
        {
            if (!button.Enabled) throw new InvalidOperationException("Disabled button: " + button.Text);
            typeof(Button).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(button, new object[] { EventArgs.Empty });
        }

        void ArmTestTrial()
        {
            var key = Message.Create(IntPtr.Zero, 0x100, (IntPtr)Keys.Space, IntPtr.Zero);
            if (!ProcessCmdKey(ref key, Keys.Space) || !armed) throw new InvalidOperationException("Space did not arm the target");
        }

        void CompleteTestTrial(IntPtr handle)
        {
            ArmTestTrial();
            Trial t = run.Trials[run.Index];
            double scale = t.Direction == 0 ? 1.12 : 1;
            HandleMeasurePacket(new MousePacket { Device = handle, LeftDown = true,
                Dx = (int)Math.Round(t.TargetX * scale), Dy = (int)Math.Round(t.TargetY * scale) });
        }

        sealed class TestFilterChild : IFilterChild
        {
            public event Action<string> Output;
            public event Action<string> Error;
            public event Action<int> Exited;
            public void Begin() { if (Error != null) Error(""); }
            public void Ready() { Output("READY\t14"); }
            public void RequestStop() { }
            public void End() { Exited(0); }
            public void Kill() { End(); }
            public bool WaitForExit(int milliseconds) { return true; }
            public void Dispose() { }
        }

        internal void CheckIntegratedFlow()
        {
            IntPtr handle = new IntPtr(99);
            var device = new MouseSource { Handle = handle, DevicePath = "test-device", Label = "test" };
            sources.Add(device);
            devices.Items.Add(device);
            devices.SelectedItem = device;
            registered = true;
            SyncButtons();
            var confirmation = new MousePacket { Device = handle, Dx = 1, LeftDown = true };
            PressTestButton(practice);
            HandleConfirmPacket(confirmation);
            while (run != null) CompleteTestTrial(handle);
            if (hasProfile || flickReport != null || !status.Text.Contains("워밍업 완료"))
                throw new InvalidOperationException("Practice published a calibration");
            CheckPersonalFlow(device, confirmation);
            PressTestButton(start);
            HandleConfirmPacket(confirmation);
            if (!run.Trials.Any() || run.Index != 0) throw new InvalidOperationException("Confirmation became a trial");
            CompleteTestTrial(handle);
            ArmTestTrial();
            HandleMeasurePacket(new MousePacket { Device = handle, Dx = 81 });
            OnWindowDeactivated();
            if (!paused || run.Index != 1 || captured) throw new InvalidOperationException("Lost completed trial on pause");
            if (!resumeButton.TabStop || !cancelButton.TabStop || pauseHelp.Bottom + 16 != resumeButton.Top ||
                start.BackColor != System.Drawing.SystemColors.Control)
                throw new InvalidOperationException("Pause navigation, help or disabled state missing");
            var resumeKey = Message.Create(IntPtr.Zero, 0x100, (IntPtr)Keys.Enter, IntPtr.Zero);
            if (!ProcessCmdKey(ref resumeKey, Keys.Enter)) throw new InvalidOperationException("Enter did not resume");
            if (paused || armed || run.Index != 1 || run.X != 0) throw new InvalidOperationException("Incomplete target was not reset");
            while (run != null) CompleteTestTrial(handle);
            if (!hasProfile || candidate.Gains[0] != 0.95 || candidate.Gains.Count(g => g != 1) != 1)
                throw new InvalidOperationException("Confirmed directional fit not used by form");
            if (!resultTabs.TabPages.Contains(flickTab) || flickReport.Before.Length != 64 || flickReport.After != null)
                throw new InvalidOperationException("First measurement includes repeat samples or fabricated corrected data");
            foreach (var button in new[] { compareSame, compare })
            {
                PressTestButton(button);
                HandleConfirmPacket(confirmation);
                while (run != null) CompleteTestTrial(handle);
                if (button == compareSame && flickReport.After != null)
                    throw new InvalidOperationException("Control presented as after calibration");
                if (button == compare && (flickReport.Before.Length != 16 || flickReport.After.Length != 16))
                    throw new InvalidOperationException("Blind comparison endpoints missing");
                var labels = overviewScroll.Controls[0].Controls.OfType<Label>().Select(label => label.Text).ToArray();
                if (!labels.Contains("가까운 표적") || !labels.Contains("먼 표적") || resultTabs.SelectedTab != overview || gainList.Rows.Count != 8)
                    throw new InvalidOperationException("Distance summaries missing from results");
            }
            if (!spreadText.Contains("직전 같은 감도 대조")) throw new InvalidOperationException("Same-device control missing");
            device.DevicePath = "second-device";
            PressTestButton(compare);
            HandleConfirmPacket(confirmation);
            while (run != null) CompleteTestTrial(handle);
            if (!decisionText.StartsWith("대조 필요")) throw new InvalidOperationException("Control leaked across devices");
            device.DevicePath = "test-device";
            PressTestButton(start);
            if (apply.Enabled) throw new InvalidOperationException("Filter available during confirmation");
            HandleConfirmPacket(confirmation);
            CompleteTestTrial(handle);
            OnDeviceChange(2, handle);
            if (!paused || !deviceLost || run.Index != 1) throw new InvalidOperationException("Disconnect lost progress");
            var escapeKey = Message.Create(IntPtr.Zero, 0x100, (IntPtr)Keys.Escape, IntPtr.Zero);
            if (!ProcessCmdKey(ref escapeKey, Keys.Escape) || !Idle) throw new InvalidOperationException("Escape did not cancel");
            var child = new TestFilterChild();
            winFilter = new FilterSupervisor(delegate { return child; }, null, null);
            winFilter.Changed += OnWindowsFilterChanged;
            winFilter.Start("test");
            if (practice.Enabled || personalStart.Enabled || personalOpen.Enabled || compareSame.Enabled || start.Enabled || compare.Enabled || !apply.Enabled)
                throw new InvalidOperationException("Measurements enabled while preparing filter");
            child.Ready();
            if (!apply.Text.Contains("켜짐")) throw new InvalidOperationException("Ready state missing");
            PressTestButton(apply);
            if (winFilter.State != FilterState.Stopping) throw new InvalidOperationException("Release button not wired");
            child.End();
            if (WindowsFilterBusy || !compareSame.Enabled || !apply.Text.Contains("꺼짐"))
                throw new InvalidOperationException("Controls did not recover");
            CloseWindowsFilter();
            CheckMinimumResultsLayout();
        }

        void CheckPersonalFlow(MouseSource device, MousePacket confirmation)
        {
            practiceFolder = Path.Combine(Path.GetTempPath(), "vt-practice-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                PressTestButton(personalOpen);
                HandleConfirmPacket(confirmation);
                if (!Idle || !status.Text.Contains("아직 없어요") || Directory.Exists(practiceFolder))
                    throw new InvalidOperationException("Reading an empty journal created or modified a profile");
                PressTestButton(personalStart);
                HandleConfirmPacket(confirmation);
                CompleteTestTrial(device.Handle);
                Stop("취소");
                if (Directory.Exists(practiceFolder)) throw new InvalidOperationException("Cancelled practice was saved");
                for (int round = 1; round <= 2; round++)
                {
                    PressTestButton(personalStart);
                    HandleConfirmPacket(confirmation);
                    if (!run.Personal || activePractice.Sessions != round - 1 || run.Index != 0)
                        throw new InvalidOperationException("Reopen personal practice with the last completed state");
                    while (run != null) CompleteTestTrial(device.Handle);
                    if (!Idle || !showingPractice || !hasProfile || !undoPractice.Enabled ||
                        Math.Abs(candidate.Gains[0] - (1 - round * 0.01)) > 1e-10 ||
                        candidate.Gains.Skip(1).Any(g => g != 1) || practiceJournal.Sessions != round)
                        throw new InvalidOperationException("Incremental directional practice did not reach the result screen");
                }
                var stale = practiceJournal;
                PressTestButton(personalOpen);
                HandleConfirmPacket(confirmation);
                PressTestButton(undoPractice);
                if (practiceJournal.Sessions != 2 || candidate.Gains[0] != 0.99 || undoPractice != null ||
                    PracticeJournal.Open(practiceFolder, device.DevicePath.ToUpperInvariant(), (int)dpi.Value).Current.Gains[0] != 0.99)
                    throw new InvalidOperationException("Undo was not durable");
                bool refused = false;
                try { stale.Finish(stale.Current); } catch (InvalidOperationException) { refused = true; }
                if (!refused || PracticeJournal.Open(practiceFolder, device.DevicePath, 3100).Sessions != 0 ||
                    PracticeJournal.Open(practiceFolder, "another-device", (int)dpi.Value).Sessions != 0)
                    throw new InvalidOperationException("Isolation or stale write protection failed");
                CheckDamagedJournal(device, confirmation);
                Console.WriteLine("PASS: personal practice buttons / cancellation / 2 sessions / history / undo / isolation");
            }
            finally { if (Directory.Exists(practiceFolder)) Directory.Delete(practiceFolder, true); }
        }

        void CheckDamagedJournal(MouseSource device, MousePacket confirmation)
        {
            int dpiValue = (int)dpi.Value;
            string file = PracticeJournal.PathFor(practiceFolder, device.DevicePath, dpiValue);
            string otherFile = PracticeJournal.PathFor(practiceFolder, "another-device", dpiValue);
            File.WriteAllText(otherFile, File.ReadAllText(file));
            string otherBefore = File.ReadAllText(otherFile);
            Func<string, string[]> backups = name => Directory.GetFiles(practiceFolder, Path.GetFileName(name) + ".bad-*");
            string[] damaged = {
                "{ not json", "{\"Version\":1,\"Dpi\":" + dpiValue + ",\"Sessions\":1,\"Revision\":\"" + Guid.NewGuid().ToString("N") + "\",\"Gains\":null}",
                "{\"Version\":1,\"Dpi\":" + dpiValue + ",\"Sessions\":1,\"Revision\":\"" + Guid.NewGuid().ToString("N") + "\",\"Gains\":[1.2,1,1,1,1,1,1,1]}",
                "{\"Version\":1,\"Dpi\":" + dpiValue + ",\"Sessions\":1,\"Revision\":\"" + Guid.NewGuid().ToString("N") + "\",\"Gains\":[1,1,1,1,1,1,1,1],\"Previous\":[1,1]}" };
            foreach (string text in damaged)
            {
                File.WriteAllText(file, text);
                bool corrupt = false;
                try { PracticeJournal.Open(practiceFolder, device.DevicePath, dpiValue); } catch (PracticeJournal.CorruptException) { corrupt = true; }
                if (!corrupt) throw new InvalidOperationException("Damaged journal was not recognised");
            }
            // Cancel keeps the original.
            File.WriteAllText(file, damaged[0]);
            confirmArchiveDamaged = delegate { return false; };
            PressTestButton(personalStart);
            HandleConfirmPacket(confirmation);
            if (!Idle || File.ReadAllText(file) != damaged[0] || backups(file).Length != 0)
                throw new InvalidOperationException("Cancel changed the damaged journal");
            // Confirm archives, starts fresh, saves, reopens.
            confirmArchiveDamaged = delegate { return true; };
            PressTestButton(personalStart);
            HandleConfirmPacket(confirmation);
            string[] saved = backups(file);
            if (run == null || !run.Personal || activePractice.Sessions != 0 || saved.Length != 1 ||
                File.ReadAllText(saved[0]) != damaged[0] || File.Exists(file))
                throw new InvalidOperationException("Damaged journal was not archived before a fresh start");
            while (run != null) CompleteTestTrial(device.Handle);
            if (practiceJournal.Sessions != 1 || PracticeJournal.Open(practiceFolder, device.DevicePath, dpiValue).Sessions != 1)
                throw new InvalidOperationException("Recovered journal was not saved");
            string healthy = File.ReadAllText(file);
            // A healthy journal is never archived, even when asked to.
            if (PracticeJournal.Archive(practiceFolder, device.DevicePath, dpiValue).Sessions != 1 ||
                File.ReadAllText(file) != healthy || backups(file).Length != 1)
                throw new InvalidOperationException("Archive moved a healthy journal");
            // A newer version is neither offered for archiving nor moved.
            string future = "{\"Version\":2,\"Unknown\":[1]}";
            File.WriteAllText(file, future);
            confirmArchiveDamaged = delegate { throw new InvalidOperationException("Future version offered for archiving"); };
            PressTestButton(personalStart);
            HandleConfirmPacket(confirmation);
            if (!Idle || File.ReadAllText(file) != future || backups(file).Length != 1 || !status.Text.Contains("새로운 버전"))
                throw new InvalidOperationException("Future-version journal was touched");
            bool refused = false;
            try { PracticeJournal.Archive(practiceFolder, device.DevicePath, dpiValue); }
            catch (InvalidDataException) { refused = true; }
            if (!refused || File.ReadAllText(file) != future) throw new InvalidOperationException("Archive moved a newer-version file");
            foreach (string protectedRecord in new[] {
                "{\"Version\":2,\"Gains\":",
                "{\"Gains\":{\"Version\":1},\"Version\":2}",
                "{\"Version\":2,\"Padding\":\"" + new string('x', 4100) + "\"}" })
            {
                File.WriteAllText(file, protectedRecord);
                bool preserved = false;
                try { PracticeJournal.Archive(practiceFolder, device.DevicePath, dpiValue); }
                catch (InvalidDataException) { preserved = true; }
                if (!preserved || File.ReadAllText(file) != protectedRecord || backups(file).Length != 1)
                    throw new InvalidOperationException("Unsupported journal was moved");
            }
            File.WriteAllText(file, damaged[0]);
            using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                bool blocked = false;
                try { PracticeJournal.Archive(practiceFolder, device.DevicePath, dpiValue); }
                catch (IOException ex) { blocked = !(ex is PracticeJournal.CorruptException); }
                if (!blocked || backups(file).Length != 1)
                    throw new InvalidOperationException("Locked journal offered for recovery");
            }
            // A concurrent first save after the move is refused by the old window.
            File.Delete(file);
            var stale = PracticeJournal.Open(practiceFolder, device.DevicePath, dpiValue);
            PracticeJournal.Open(practiceFolder, device.DevicePath, dpiValue).Finish(stale.Current);
            bool lost = false;
            try { stale.Finish(stale.Current); } catch (InvalidOperationException) { lost = true; }
            if (!lost || PracticeJournal.Open(practiceFolder, device.DevicePath, dpiValue).Sessions != 1)
                throw new InvalidOperationException("Concurrent save was not protected");
            if (File.ReadAllText(otherFile) != otherBefore) throw new InvalidOperationException("Another device's journal changed");
            Console.WriteLine("PASS: damaged journal cancel / archive / restart / reopen / newer version / race");
        }

        void CheckMinimumResultsLayout()
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Size = MinimumSize;
            Location = new System.Drawing.Point(SystemInformation.VirtualScreen.Left - Width - 50, 0);
            Show();
            try
            {
                resultTabs.SelectedTab = directions;
                using (var bitmap = new System.Drawing.Bitmap(Width, Height))
                    DrawToBitmap(bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, Size));
                int usedWidth = gainList.Columns.GetColumnsWidth(DataGridViewElementStates.Visible);
                if (!gainList.Visible || usedWidth > gainList.ClientSize.Width ||
                    gainList.Controls.OfType<HScrollBar>().Any(bar => bar.Visible))
                    throw new InvalidOperationException("Directional results overflow the minimum window");
                if (gainList.Rows.Cast<DataGridViewRow>().Any(row => row.Height <
                    row.GetPreferredHeight(row.Index, DataGridViewAutoSizeRowMode.AllCellsExceptHeader, true)))
                    throw new InvalidOperationException("A direction's reason is clipped at minimum size");
                resultTabs.SelectedTab = flickTab;
                for (int i = 0; i <= 8; i++)
                {
                    flickDirection.SelectedIndex = i;
                    using (var bitmap = new System.Drawing.Bitmap(flickPlot.Width, flickPlot.Height))
                        flickPlot.DrawToBitmap(bitmap, flickPlot.ClientRectangle);
                    if (flickPlot.Before.Length != (i == 0 ? 16 : 2) || flickPlot.After.Length != flickPlot.Before.Length ||
                        flickPlot.Height < 120 || flickPlot.Width < 220 || !exportFlicks.Enabled ||
                        flickNumbers.Bottom > flickNumbers.Parent.ClientSize.Height)
                        throw new InvalidOperationException("Flick detail unavailable at minimum size");
                }
            }
            finally { Hide(); }
        }

    }
}
