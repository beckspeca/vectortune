using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace VectorTune
{
    sealed class Arena : Control
    {
        public Arena()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(243, 246, 242);
        }
    }

    internal enum GateResult { Ignored, Locked, Moved, Rejected, Confirmed }

    // Device confirmation: one selected raw-input handle must move and then click.
    // Packets from any other handle are rejected, and the confirming click is consumed here.
    internal sealed class DeviceGate
    {
        readonly ISet<IntPtr> autoCandidates;
        IntPtr selected;
        bool moved, confirmed;

        // selected == IntPtr.Zero means "auto": the first moving candidate is locked.
        public DeviceGate(IntPtr selected, ISet<IntPtr> autoCandidates)
        {
            this.selected = selected;
            this.autoCandidates = autoCandidates;
        }

        public IntPtr Selected { get { return selected; } }
        public bool Confirmed { get { return confirmed; } }

        public GateResult Feed(IntPtr device, int dx, int dy, bool leftDown)
        {
            if (confirmed || device == IntPtr.Zero) return GateResult.Ignored;
            bool active = dx != 0 || dy != 0 || leftDown;
            bool locked = false;
            if (selected == IntPtr.Zero)
            {
                bool allowed = autoCandidates != null && autoCandidates.Contains(device);
                if (!allowed) return active ? GateResult.Rejected : GateResult.Ignored;
                if (dx == 0 && dy == 0) return GateResult.Ignored;
                selected = device;
                locked = true;
            }
            else if (device != selected) return active ? GateResult.Rejected : GateResult.Ignored;
            if (dx != 0 || dy != 0) moved = true;
            if (leftDown && moved) { confirmed = true; return GateResult.Confirmed; }
            if (locked) return GateResult.Locked;
            return (dx != 0 || dy != 0) ? GateResult.Moved : GateResult.Ignored;
        }
    }

    internal static class ArenaMath
    {
        public const double HitFraction = 0.08;

        public static double Distance(Trial t) { return Math.Sqrt(t.TargetX * t.TargetX + t.TargetY * t.TargetY); }

        public static double MaxDistance(IEnumerable<Trial> trials)
        {
            double max = 0;
            foreach (Trial t in trials) max = Math.Max(max, Distance(t));
            return max;
        }

        // Distinct target distances (relative tolerance 1e-6), ascending.
        public static List<double> DistinctDistances(IEnumerable<Trial> trials)
        {
            List<double> list = new List<double>();
            foreach (Trial t in trials)
            {
                double d = Distance(t);
                if (!list.Exists(delegate(double x) { return Math.Abs(x - d) <= 1e-6 * Math.Max(1, d); })) list.Add(d);
            }
            list.Sort();
            return list;
        }

        public static double HitRadius(double distance) { return distance * HitFraction; }
    }

    public sealed partial class MainWindow : Form
    {
        static readonly Color Ink = Color.FromArgb(27, 48, 44);
        static readonly Color Pine = Color.FromArgb(20, 93, 76);
        static readonly Color Muted = Color.FromArgb(77, 98, 89);
        static readonly string[] Labels = { "오른쪽", "오른쪽 아래", "아래", "왼쪽 아래", "왼쪽", "왼쪽 위", "위", "오른쪽 위" };
        const string InputMutexName = @"Local\VectorTune.InputOwner.v1";
        readonly ComboBox devices = new ComboBox();
        readonly NumericUpDown dpi = new NumericUpDown();
        readonly FlowLayoutPanel sidebar = new FlowLayoutPanel();
        readonly Arena arena = new Arena();
        readonly Label status = new Label();
        readonly Button start, compare, compareSame, save, load, refresh, apply;
        readonly Button resumeButton = new Button();
        readonly Button cancelButton = new Button();
        readonly System.Windows.Forms.Timer render = new System.Windows.Forms.Timer();
        readonly Stopwatch trialClock = new Stopwatch();
        readonly Random random = new Random();
        IntPtr selected;
        string selectedLabel;
        string selectedPath, controlPath;
        int controlDpi;
        double controlDifference;
        readonly HashSet<IntPtr> pulsarHandles = new HashSet<IntPtr>();
        readonly List<MouseSource> sources = new List<MouseSource>();
        Session run;
        DeviceGate gate;
        GainProfile candidate = GainProfile.Identity();
        string[] reasons = Enumerable.Repeat("측정 전", 8).ToArray();
        bool hasProfile, armed, captured, cursorHidden, dirty, registered;
        bool confirming, paused, deviceLost, pendingComparing, pendingSameGain;
        double confirmX, confirmY;
        Rectangle previousClip;
        Mutex inputOwner;
        string summary = "방향마다 같은 거리로 마우스를 움직이고 첫 클릭 위치를 기록해요.";
        string profileTitle = "방향별 감도";
        double lastX, lastY, lastTargetX, lastTargetY;
        bool showLast;

        public MainWindow()
        {
            Text = "VectorTune " + Application.ProductVersion + "  ·  방향별 감도";
            BackColor = Color.White;
            Font = new Font("Malgun Gothic", 10);
            MinimumSize = new Size(860, 700);
            ClientSize = new Size(1030, 740);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 244));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            Controls.Add(layout);
            sidebar.FlowDirection = FlowDirection.TopDown;
            sidebar.WrapContents = false;
            sidebar.Dock = DockStyle.Fill;
            sidebar.AutoScroll = true;
            sidebar.Padding = new Padding(16, 18, 4, 12);
            layout.Controls.Add(sidebar, 0, 0);
            layout.Controls.Add(arena, 1, 0);
            arena.Dock = DockStyle.Fill;
            arena.Margin = Padding.Empty;
            arena.Paint += PaintArena;
            Heading("VectorTune", 23);
            Heading("입력 장치", 10);
            devices.DropDownStyle = ComboBoxStyle.DropDownList;
            devices.DisplayMember = "Label";
            devices.Width = 198;
            devices.DropDownWidth = 435;
            devices.Format += (s, e) => { var m = e.ListItem as MouseSource; if (m != null) e.Value = m.Label; };
            devices.FormattingEnabled = true;
            devices.SelectedIndexChanged += (s, e) => SyncButtons();
            sidebar.Controls.Add(devices);
            refresh = ActionButton("장치 다시 찾기", RefreshDevices, false);
            Heading("현재 마우스 DPI", 10);
            dpi.Minimum = 100;
            dpi.Maximum = 32000;
            dpi.Increment = 50;
            dpi.Value = 800;
            dpi.Width = 198;
            sidebar.Controls.Add(dpi);
            Heading("측정과 비교", 10);
            start = ActionButton("8방향 측정 시작", () => Begin(false, false), true);
            Note("첫 클릭 64회를 기록하고, 보정 후보가 생긴 방향은 후보당 8회를 한 번 더 확인해요.");
            compareSame = ActionButton("기본끼리 대조", () => Begin(true, true), false);
            Note("같은 기본 감도 두 묶음을 비교해 측정 오차 크기를 봐요.");
            compare = ActionButton("기본·보정 블라인드 비교", () => Begin(true, false), false);
            Note("8방향 측정을 마치거나 저장한 프로필을 열면 보정과 비교할 수 있어요.");
            Heading("보정 프로필", 10);
            save = ActionButton("프로필 저장…", SaveProfile, false);
            load = ActionButton("프로필 열기…", OpenProfile, false);
            apply = ActionButton("Windows 보정 켜기…", ApplyProfile, false);
            status.Dock = DockStyle.Fill;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.ForeColor = Ink;
            status.Padding = new Padding(15, 0, 6, 0);
            layout.Controls.Add(status, 0, 1);
            layout.SetColumnSpan(status, 2);
            BuildPauseButtons();
            render.Interval = 16;
            render.Tick += (s, e) => { if (dirty) { dirty = false; arena.Invalidate(); } };
            Deactivate += (s, e) => OnWindowDeactivated();
            arena.Resize += (s, e) => { if (captured) ClipToArena(); LayoutPauseButtons(); };
            LocationChanged += (s, e) => { if (captured) ClipToArena(); };
            Shown += (s, e) => {
                registered = RawMouse.Register(Handle);
                RefreshDevices();
                if (!registered) status.Text = "Windows에서 원시 입력을 열 수 없어요. 앱을 다시 실행해 주세요.";
            };
            SyncButtons();
        }

        void Heading(string text, float size)
        {
            sidebar.Controls.Add(new Label { Text = text, ForeColor = Ink, AutoSize = true,
                Font = new Font(Font.FontFamily, size, FontStyle.Bold), Margin = new Padding(3, 12, 0, 5) });
        }

        void Note(string text)
        {
            sidebar.Controls.Add(new Label { Text = text, ForeColor = Muted, AutoSize = true,
                MaximumSize = new Size(198, 0), Font = new Font(Font.FontFamily, 8.5f),
                Margin = new Padding(3, 0, 0, 6) });
        }

        Button ActionButton(string title, Action action, bool primary)
        {
            var b = new Button { Text = title, Width = 198, Height = 34, FlatStyle = FlatStyle.Flat,
                ForeColor = primary ? Color.White : Ink, BackColor = primary ? Pine : Color.White,
                Margin = new Padding(3, 3, 3, 2), UseVisualStyleBackColor = false };
            b.FlatAppearance.BorderColor = primary ? Pine : Color.FromArgb(191, 205, 196);
            if (action != null) b.Click += (s, e) => action();
            sidebar.Controls.Add(b);
            return b;
        }

        void BuildPauseButtons()
        {
            foreach (Button b in new[] { resumeButton, cancelButton })
            {
                b.Width = 300; b.Height = 38; b.FlatStyle = FlatStyle.Flat; b.Visible = false;
                b.UseVisualStyleBackColor = false; b.TabStop = false;
                arena.Controls.Add(b);
            }
            resumeButton.ForeColor = Color.White; resumeButton.BackColor = Pine;
            resumeButton.FlatAppearance.BorderColor = Pine;
            cancelButton.ForeColor = Ink; cancelButton.BackColor = Color.White;
            cancelButton.FlatAppearance.BorderColor = Color.FromArgb(191, 205, 196);
            cancelButton.Text = "측정 취소 (기록 버리기)";
            resumeButton.Click += (s, e) => ResumeRun();
            cancelButton.Click += (s, e) => Stop("측정을 취소했어요. 저장하지 않은 기록은 버렸어요.");
        }

        void LayoutPauseButtons()
        {
            int x = Math.Max(10, (arena.ClientSize.Width - resumeButton.Width) / 2);
            int y = Math.Max(210, arena.ClientSize.Height / 2 + 10);
            resumeButton.Location = new Point(x, y);
            cancelButton.Location = new Point(x, y + 48);
        }

        void ShowPauseButtons(bool show)
        {
            resumeButton.Text = deviceLost ? "같은 마우스를 다시 연결했어요 · 장치 확인" : "이어서 측정 (진행 중이던 표적은 처음부터)";
            LayoutPauseButtons();
            resumeButton.Visible = cancelButton.Visible = show;
            if (show) { resumeButton.BringToFront(); cancelButton.BringToFront(); }
        }

        void RefreshDevices()
        {
            var old = devices.SelectedItem as MouseSource;
            devices.Items.Clear();
            pulsarHandles.Clear();
            sources.Clear();
            try
            {
                List<MouseSource> list = RawMouse.Sources();
                sources.AddRange(list);
                foreach (var m in list.Where(m => m.IsPulsar)) pulsarHandles.Add(m.Handle);
                if (pulsarHandles.Count > 0)
                    list.Insert(0, new MouseSource { Label = "Pulsar · 움직인 장치 자동 선택", IsPulsar = true });
                foreach (var mouse in list) devices.Items.Add(mouse);
                var choice = old == null ? null : list.FirstOrDefault(m => m.Handle == old.Handle);
                choice = choice ?? list.FirstOrDefault(m => m.IsPulsar);
                if (choice != null) devices.SelectedItem = choice;
                status.Text = list.Count == 0 ? "입력 장치를 찾지 못했어요. 마우스를 연결하고 다시 찾아 주세요." :
                    choice == null ? "측정할 입력 장치를 선택해 주세요." : "평소 사용 중인 DPI를 입력한 뒤 측정을 시작하세요.";
            }
            catch (Exception ex) { status.Text = "장치 조회 실패 · " + ex.Message; }
            SyncButtons();
        }

        bool Idle { get { return run == null && !confirming; } }

        void SyncButtons()
        {
            if (start == null || apply == null) return;
            bool idle = Idle;
            devices.Enabled = dpi.Enabled = refresh.Enabled = load.Enabled = idle;
            start.Enabled = idle && registered && devices.SelectedItem != null;
            compareSame.Enabled = start.Enabled;
            compare.Enabled = start.Enabled && hasProfile;
            save.Enabled = hasProfile && idle;
            apply.Enabled = save.Enabled && candidate.Gains.Any(g => g != 1);
            UpdateWindowsControls();
        }

        void ClipToArena()
        {
            var bounds = arena.RectangleToScreen(arena.ClientRectangle);
            bounds.Inflate(-8, -8);
            if (bounds.Width > 0 && bounds.Height > 0) Cursor.Clip = bounds;
        }

        void CaptureCursor(bool hide)
        {
            if (!Visible) return;
            if (!captured) { previousClip = Cursor.Clip; captured = true; }
            ClipToArena();
            if (hide && !cursorHidden) { Cursor.Hide(); cursorHidden = true; }
        }

        void ReleaseCursor()
        {
            if (captured)
            {
                Cursor.Clip = previousClip == SystemInformation.VirtualScreen ? Rectangle.Empty : previousClip;
                captured = false;
            }
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
        }

        void Begin(bool comparing, bool sameGain)
        {
            var device = devices.SelectedItem as MouseSource;
            if (device == null || !Idle || WindowsFilterBusy) return;
            if (comparing && !sameGain && candidate.ReferenceDpi != 0 && candidate.ReferenceDpi != (int)dpi.Value)
            {
                status.Text = "같은 거리로 비교하려면 현재 DPI와 프로필의 측정 DPI(" + candidate.ReferenceDpi + ")를 맞춰 주세요.";
                return;
            }
            inputOwner = new Mutex(false, InputMutexName);
            bool owned;
            try { owned = inputOwner.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                inputOwner.Dispose(); inputOwner = null;
                status.Text = "다른 측정 창이나 Windows 보정을 종료한 뒤 시작해 주세요.";
                return;
            }
            pendingComparing = comparing;
            pendingSameGain = sameGain;
            gate = new DeviceGate(device.Handle, pulsarHandles);
            selected = IntPtr.Zero;
            selectedLabel = device.Handle == IntPtr.Zero ? null : device.Label;
            selectedPath = device.DevicePath;
            StartConfirmation();
        }

        void StartConfirmation()
        {
            confirming = true; paused = false; armed = showLast = false;
            confirmX = confirmY = 0;
            CaptureCursor(false);
            ShowPauseButtons(false);
            SyncButtons();
            arena.Focus();
            status.Text = gate.Selected == IntPtr.Zero
                ? "측정할 Pulsar를 움직인 뒤 한 번 클릭하세요. 이 클릭은 기록하지 않아요.  ·  Esc로 중단"
                : "선택한 마우스를 움직인 뒤 한 번 클릭하세요. 이 클릭은 기록하지 않아요.  ·  Esc로 중단";
            render.Start();
            arena.Invalidate();
        }

        void HandleConfirmPacket(MousePacket packet)
        {
            GateResult result = gate.Feed(packet.Device, packet.Dx, packet.Dy, packet.LeftDown);
            switch (result)
            {
                case GateResult.Locked:
                case GateResult.Moved:
                    if (result == GateResult.Locked)
                    {
                        MouseSource found = sources.FirstOrDefault(m => m.Handle == packet.Device);
                        selectedLabel = found == null ? selectedLabel : found.Label;
                    }
                    confirmX += packet.Dx; confirmY += packet.Dy;
                    status.Text = "움직임을 확인했어요. 같은 마우스로 한 번 클릭하세요.  ·  Esc로 중단";
                    dirty = true;
                    break;
                case GateResult.Rejected:
                    status.Text = "선택하지 않은 다른 기기의 입력은 받지 않았어요. 선택한 마우스를 움직이고 클릭하세요.";
                    break;
                case GateResult.Confirmed:
                    CompleteConfirmation();
                    break;
            }
        }

        void CompleteConfirmation()
        {
            selected = gate.Selected;
            MouseSource verified = sources.FirstOrDefault(m => m.Handle == selected);
            if (verified != null) { selectedLabel = verified.Label; selectedPath = verified.DevicePath; }
            confirming = false;
            armed = showLast = false;
            if (run == null)
                run = new Session(pendingComparing, (int)dpi.Value, candidate, random, pendingSameGain);
            else
                run.ResetCurrent();
            paused = deviceLost = false;
            ShowPauseButtons(false);
            CaptureCursor(true);
            trialClock.Reset();
            status.Text = "기기를 확인했어요. 손을 편한 위치에 놓고 Space를 누르세요.  ·  Esc로 중단";
            SyncButtons();
            arena.Focus();
            arena.Invalidate();
        }

        void OnWindowDeactivated()
        {
            if (run != null && !paused && !confirming)
                Pause("창을 벗어나 일시 중지했어요. 완료한 표적은 그대로 남아 있어요.");
            else if (run != null && confirming)
                Pause(deviceLost ? "창을 벗어나 장치 확인을 멈췄어요. 완료한 표적은 그대로 남아 있어요."
                                 : "창을 벗어나 일시 중지했어요. 완료한 표적은 그대로 남아 있어요.");
            else if (confirming) Stop("창을 벗어나 기기 확인을 중단했어요.");
        }

        void Pause(string message)
        {
            confirming = false; armed = false; showLast = false; paused = true;
            trialClock.Reset();
            ReleaseCursor();
            ShowPauseButtons(true);
            status.Text = message;
            SyncButtons();
            arena.Invalidate();
        }

        void ResumeRun()
        {
            if (run == null || !paused) return;
            if (deviceLost)
            {
                RefreshDevices();
                MouseSource again = sources.FirstOrDefault(m => !String.IsNullOrEmpty(selectedPath) &&
                    String.Equals(m.DevicePath, selectedPath, StringComparison.OrdinalIgnoreCase));
                if (again == null)
                {
                    status.Text = "같은 마우스를 아직 찾지 못했어요. 다시 연결한 뒤 눌러 주세요. (완료한 표적은 남아 있어요)";
                    return;
                }
                gate = new DeviceGate(again.Handle, null);
                selectedLabel = again.Label;
                ShowPauseButtons(false);
                paused = false;
                StartConfirmation();
                return;
            }
            // The target that was active when the window lost focus restarts from its beginning.
            run.ResetCurrent();
            paused = false; armed = showLast = false;
            ShowPauseButtons(false);
            CaptureCursor(true);
            status.Text = "진행 중이던 표적을 처음부터 다시 시작해요. 손을 제자리에 놓고 Space를 누르세요.  ·  Esc로 중단";
            SyncButtons();
            arena.Focus();
            arena.Invalidate();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            bool busy = run != null || confirming;
            if (busy && key == Keys.Escape) { Stop("측정을 중단했어요."); return true; }
            if (busy && key == Keys.Space)
            {
                // Ignore keyboard auto-repeat so that a held key cannot start the next target.
                if (run != null && !confirming && !paused && !armed && (msg.LParam.ToInt64() & (1L << 30)) == 0)
                {
                    armed = true;
                    trialClock.Restart();
                    status.Text = "표적을 향해 움직이고 한 번 클릭하세요.  ·  Esc로 중단";
                    arena.Invalidate();
                }
                return true;
            }
            return base.ProcessCmdKey(ref msg, key);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x00ff)
            {
                MousePacket packet;
                if ((confirming || (run != null && !paused)) && RawMouse.Read(m.LParam, out packet))
                {
                    if (confirming) HandleConfirmPacket(packet);
                    else HandleMeasurePacket(packet);
                }
            }
            if (m.Msg == 0xfe) OnDeviceChange(m.WParam.ToInt64(), m.LParam);
            base.WndProc(ref m);
        }

        void HandleMeasurePacket(MousePacket packet)
        {
            if (!armed || packet.Device != selected) return;
            run.Move(packet.Dx, packet.Dy);
            dirty = true;
            if (!packet.LeftDown) return;
            Trial trial = run.Trials[run.Index];
            lastX = run.X; lastY = run.Y;
            lastTargetX = trial.TargetX;
            lastTargetY = trial.TargetY;
            showLast = true;
            run.Click(trialClock.Elapsed.TotalMilliseconds);
            armed = false;
            if (run.Complete) Finish();
            else status.Text = "손을 제자리로 옮긴 뒤 Space를 눌러 다음 표적을 여세요.  ·  Esc로 중단";
            arena.Invalidate();
        }

        void OnDeviceChange(long kind, IntPtr handle)
        {
            if (Idle)
            {
                if (IsHandleCreated && registered) BeginInvoke((Action)(() => { if (Idle) RefreshDevices(); }));
                return;
            }
            if (kind != 2 || handle == IntPtr.Zero) return;
            bool mine = handle == selected || (confirming && gate != null && handle == gate.Selected);
            if (!mine) return;
            if (run == null) { Stop("선택한 마우스의 연결이 끊겨 기기 확인을 중단했어요. 다시 연결하고 장치를 찾아 주세요."); return; }
            // Keep the completed targets and the input-owner mutex; the same mouse has to be confirmed again.
            deviceLost = true;
            Pause("선택한 마우스의 연결이 끊겼어요. 완료한 표적은 남아 있어요. 같은 마우스를 다시 연결한 뒤 장치를 확인하세요.");
        }

        void Stop(string message)
        {
            run = null; gate = null; armed = confirming = paused = deviceLost = false;
            showLast = false;
            trialClock.Reset();
            render.Stop();
            ReleaseCursor();
            ShowPauseButtons(false);
            if (inputOwner != null)
            {
                try { inputOwner.ReleaseMutex(); } catch (ApplicationException) { }
                inputOwner.Dispose();
                inputOwner = null;
            }
            status.Text = message;
            SyncButtons();
            arena.Invalidate();
        }

        void Finish()
        {
            if (run.Comparing)
            {
                summary = run.Comparison();
                profileTitle = run.SameGain ? "기본끼리 대조 결과" : "기본·보정 블라인드 비교 결과";
                if (run.SameGain)
                {
                    controlPath = selectedPath;
                    controlDpi = (int)dpi.Value;
                    controlDifference = Math.Abs(run.Statistics().MedianPairedImprovement);
                    summary += String.Format("\n같은 감도에서 관찰한 쌍별 오차 차이의 중앙값 크기 {0:0.0}%p", 100 * controlDifference);
                }
                else if (controlPath != null && String.Equals(controlPath, selectedPath, StringComparison.OrdinalIgnoreCase)
                    && controlDpi == (int)dpi.Value)
                    summary += String.Format("\n쌍별 오차 감소 중앙값 {0:+0.0;-0.0;0.0}%p · 직전 같은 감도 대조의 차이 크기 {1:0.0}%p",
                        100 * run.Statistics().MedianPairedImprovement, 100 * controlDifference);
            }
            else
            {
                candidate = Measurement.FitConfirmed(run.Samples, run.RepeatSamples, out reasons);
                candidate = new GainProfile(candidate.Gains, (int)dpi.Value);
                hasProfile = true;
                profileTitle = "측정한 방향별 감도";
                int changed = candidate.Gains.Count(g => g != 1);
                string decision = changed == 0 ? "8방향 모두 기본 감도를 유지해요." :
                    String.Format("두 번 확인한 {0}방향에 보정 후보가 있어요. 기본 감도와 비교해 보세요.", changed);
                summary = String.Format("{0}\n{1} DPI · 첫 클릭 64회 중 유효 {2}회 · 재확인 {3}회 중 유효 {4}회",
                    decision, (int)dpi.Value, run.Samples.Sum(s => s.Count), run.Index - 64, run.RepeatSamples.Sum(s => s.Count));
            }
            Stop(run.Comparing ? "비교를 마쳤어요. 같은 조건으로 다시 비교할 수 있어요." : "측정을 마쳤어요. 왼쪽에서 프로필을 저장하거나 비교할 수 있어요.");
        }

        void SaveProfile()
        {
            using (var d = new SaveFileDialog { Filter = "VectorTune 프로필 (*.json)|*.json", FileName = "vectortune-profile.json" })
                if (d.ShowDialog(this) == DialogResult.OK)
                    try { candidate.Save(d.FileName); status.Text = "프로필을 저장했어요."; }
                    catch (Exception ex) { status.Text = "프로필 저장 실패 · " + ex.Message; }
        }

        void OpenProfile()
        {
            using (var d = new OpenFileDialog { Filter = "VectorTune 프로필 (*.json)|*.json" })
                if (d.ShowDialog(this) == DialogResult.OK)
                    try {
                        candidate = GainProfile.Load(d.FileName);
                        if (candidate.ReferenceDpi > 0) dpi.Value = candidate.ReferenceDpi;
                        hasProfile = true;
                        profileTitle = "불러온 방향별 감도";
                        summary = "저장한 8방향 배율로 블라인드 비교를 진행할 수 있어요.";
                        reasons = Enumerable.Repeat("저장한 값", 8).ToArray();
                        status.Text = Path.GetFileName(d.FileName);
                        SyncButtons(); arena.Invalidate();
                    } catch (Exception ex) { status.Text = "프로필 열기 실패 · " + ex.Message; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (run != null || confirming) Stop("");
            CloseWindowsFilter();
            render.Dispose();
            base.OnFormClosed(e);
        }

        void Write(Graphics g, string text, float size, Color color, float x, float y, bool bold)
        {
            using (var f = new Font(Font.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular))
            using (var b = new SolidBrush(color)) g.DrawString(text, f, b, x, y);
        }

        // Draws wrapped text and returns its height.
        float WriteBlock(Graphics g, string text, float size, Color color, float x, float y, float width, bool draw)
        {
            using (var f = new Font(Font.FontFamily, size, FontStyle.Regular))
            using (var b = new SolidBrush(color))
            {
                float h = g.MeasureString(text, f, (int)width).Height;
                if (draw) g.DrawString(text, f, b, new RectangleF(x, y, width, h + 4));
                return h;
            }
        }

        void PaintArena(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            int w = arena.ClientSize.Width, h = arena.ClientSize.Height;
            if (run == null && !confirming)
            {
                Write(g, profileTitle, 21, Ink, 24, 22, true);
                float textWidth = Math.Max(120, w - 52);
                float sumHeight = WriteBlock(g, summary, 10.5f, Muted, 26, 74, textWidth, true);
                int top = (int)Math.Max(163, 74 + sumHeight + 20);
                int row = Math.Max(28, Math.Min(51, (h - top - 20) / 8));
                double[] gains = candidate.Gains;
                for (int i = 0; i < 8; i++)
                {
                    int y = top + i * row;
                    using (var line = new Pen(Color.FromArgb(208, 220, 210))) g.DrawLine(line, 26, y, w-26, y);
                    Write(g, Labels[i], 11, Ink, 27, y+4, false);
                    Write(g, gains[i].ToString("0.000", CultureInfo.InvariantCulture) + " ×", 11, Pine, 135, y+4, true);
                    Write(g, reasons[i], 9, Muted, 235, y+6, false);
                }
                return;
            }
            float cx = w/2f, cy = (h+64)/2f, radius = Math.Max(32, Math.Min((w-100)/2f, (h-195)/2f)*0.86f);
            if (paused)
            {
                Write(g, deviceLost ? "마우스 연결이 끊겼어요" : "일시 중지", 20, Ink, 24, 20, true);
                int done = run == null ? 0 : run.Index;
                int total = run == null ? 0 : run.Trials.Count;
                string note = String.Format("완료한 표적 {0}개는 보존했어요 (전체 {1}개).\n{2}", done, total,
                    deviceLost ? "같은 마우스를 다시 연결하고 아래 버튼으로 움직임과 클릭을 확인하면 이어갈 수 있어요."
                               : "이어가면 진행 중이던 표적 한 개만 처음부터 다시 시작해요.");
                WriteBlock(g, note, 11, Muted, 26, 70, Math.Max(120, w - 52), true);
                return;
            }
            if (confirming)
            {
                Write(g, "기기 확인", 20, Ink, 24, 20, true);
                string who = gate == null || gate.Selected == IntPtr.Zero ? "Pulsar를 움직이면 그 장치가 선택돼요."
                    : (selectedLabel ?? "선택한 마우스");
                WriteBlock(g, who + "\n움직인 뒤 같은 마우스로 한 번 클릭하세요. 이 클릭은 표적에 기록하지 않아요.", 11, Muted, 26, 62, Math.Max(120, w - 52), true);
                using (var guide = new Pen(Color.FromArgb(206, 217, 207)))
                {
                    g.DrawEllipse(guide, cx-radius, cy-radius, 2*radius, 2*radius);
                    g.DrawLine(guide, cx-9, cy, cx+9, cy);
                    g.DrawLine(guide, cx, cy-9, cx, cy+9);
                }
                if (gate != null && gate.Selected != IntPtr.Zero)
                {
                    float qx = Math.Max(5, Math.Min(w-5, cx + (float)(confirmX * 0.5)));
                    float qy = Math.Max(5, Math.Min(h-5, cy + (float)(confirmY * 0.5)));
                    using (var brush = new SolidBrush(Color.FromArgb(210, 95, 32))) g.FillEllipse(brush, qx-4, qy-4, 8, 8);
                }
                return;
            }
            string title = run.Comparing ? (run.SameGain ? "기본끼리 대조" : "블라인드 비교") : (run.Rechecking ? "후보 방향 재확인" : "8방향 측정");
            Write(g, title, 20, Ink, 24, 20, true);
            string count = String.Format("표적 {0} / {1}", Math.Min(run.Index + 1, run.Trials.Count), run.Trials.Count);
            if (!run.Comparing)
                count += run.Rechecking ? "  ·  후보 방향당 8회 확인" : "  ·  첫 클릭 64회";
            Write(g, count, 11, Muted, 26, 66, false);
            // One scale for every target so the two distances keep their true ratio.
            double scale = radius / (run.Reach * Session.FarFactor);
            using (var guide = new Pen(Color.FromArgb(206, 217, 207)))
            {
                foreach (double d in ArenaMath.DistinctDistances(run.Trials))
                {
                    float rr = (float)(d * scale);
                    g.DrawEllipse(guide, cx-rr, cy-rr, 2*rr, 2*rr);
                }
                g.DrawLine(guide, cx-9, cy, cx+9, cy);
                g.DrawLine(guide, cx, cy-9, cx, cy+9);
            }
            if (armed || showLast)
            {
                double ttx = lastTargetX, tty = lastTargetY;
                if (armed && run.Index < run.Trials.Count) { ttx = run.Trials[run.Index].TargetX; tty = run.Trials[run.Index].TargetY; }
                float tx = cx + (float)(ttx*scale);
                float ty = cy + (float)(tty*scale);
                // Hit radius is exactly 8% of this target's own distance.
                float r = (float)(ArenaMath.HitRadius(Math.Sqrt(ttx*ttx + tty*tty)) * scale);
                using (var brush = new SolidBrush(Pine)) g.FillEllipse(brush, tx-r, ty-r, r*2, r*2);
                float px = cx + (float)((armed ? run.X : lastX)*scale);
                float py = cy + (float)((armed ? run.Y : lastY)*scale);
                px = Math.Max(5, Math.Min(w-5, px)); py = Math.Max(5, Math.Min(h-5, py));
                using (var brush = new SolidBrush(Color.FromArgb(210, 95, 32))) g.FillEllipse(brush, px-4, py-4, 8, 8);
            }
            Write(g, armed ? "초록 표적을 향해 움직인 뒤 클릭" : "손을 제자리에 놓고 Space", 12, Ink, 24, h-47, true);
        }
    }
}
