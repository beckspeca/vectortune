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

    public sealed class MainWindow : Form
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
        readonly Button start, compare, save, load, refresh, apply;
        readonly System.Windows.Forms.Timer render = new System.Windows.Forms.Timer();
        readonly Stopwatch trialClock = new Stopwatch();
        readonly Random random = new Random();
        IntPtr selected;
        readonly HashSet<IntPtr> pulsarHandles = new HashSet<IntPtr>();
        Session run;
        GainProfile candidate = GainProfile.Identity();
        string[] reasons = Enumerable.Repeat("측정 전", 8).ToArray();
        bool hasProfile, armed, captured, dirty, registered;
        Rectangle previousClip;
        Mutex inputOwner;
        string summary = "방향마다 같은 거리로 마우스를 움직이고 첫 클릭 위치를 기록해요.";
        string profileTitle = "방향별 감도";
        double lastX, lastY, lastTargetX, lastTargetY;
        bool showLast;

        public MainWindow()
        {
            Text = "VectorTune  ·  방향별 감도";
            BackColor = Color.White;
            Font = new Font("Malgun Gothic", 10);
            MinimumSize = new Size(860, 660);
            ClientSize = new Size(1030, 690);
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
            start = ActionButton("8방향 측정 시작", () => Begin(false), true);
            compare = ActionButton("기본값과 블라인드 비교", () => Begin(true), false);
            Heading("보정 프로필", 10);
            save = ActionButton("프로필 저장…", SaveProfile, false);
            load = ActionButton("프로필 열기…", OpenProfile, false);
            apply = ActionButton("Windows에서 적용…", ApplyProfile, false);
            status.Dock = DockStyle.Fill;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.ForeColor = Ink;
            status.Padding = new Padding(15, 0, 6, 0);
            layout.Controls.Add(status, 0, 1);
            layout.SetColumnSpan(status, 2);
            render.Interval = 16;
            render.Tick += (s, e) => { if (dirty) { dirty = false; arena.Invalidate(); } };
            Deactivate += (s, e) => { if (run != null) Stop("창을 벗어나 측정을 중단했어요."); };
            arena.Resize += (s, e) => { if (captured) ClipToArena(); };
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

        Button ActionButton(string title, Action action, bool primary)
        {
            var b = new Button { Text = title, Width = 198, Height = 34, FlatStyle = FlatStyle.Flat,
                ForeColor = primary ? Color.White : Ink, BackColor = primary ? Pine : Color.White,
                Margin = new Padding(3, 3, 3, 2), UseVisualStyleBackColor = false };
            b.FlatAppearance.BorderColor = primary ? Pine : Color.FromArgb(191, 205, 196);
            b.Click += (s, e) => action();
            sidebar.Controls.Add(b);
            return b;
        }

        void RefreshDevices()
        {
            var old = devices.SelectedItem as MouseSource;
            devices.Items.Clear();
            pulsarHandles.Clear();
            try
            {
                List<MouseSource> list = RawMouse.Sources();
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

        void SyncButtons()
        {
            if (start == null || apply == null) return;
            bool idle = run == null;
            devices.Enabled = dpi.Enabled = refresh.Enabled = load.Enabled = idle;
            start.Enabled = idle && registered && devices.SelectedItem != null;
            compare.Enabled = start.Enabled && hasProfile;
            save.Enabled = hasProfile && idle;
            apply.Enabled = save.Enabled && candidate.Gains.Any(g => g != 1);
        }

        void ClipToArena()
        {
            var bounds = arena.RectangleToScreen(arena.ClientRectangle);
            bounds.Inflate(-8, -8);
            if (bounds.Width > 0 && bounds.Height > 0) Cursor.Clip = bounds;
        }

        void Begin(bool comparing)
        {
            var device = devices.SelectedItem as MouseSource;
            if (device == null || run != null) return;
            if (comparing && candidate.ReferenceDpi != 0 && candidate.ReferenceDpi != (int)dpi.Value)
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
            selected = device.Handle;
            run = new Session(comparing, (int)dpi.Value, candidate, random);
            armed = showLast = false;
            previousClip = Cursor.Clip;
            ClipToArena();
            Cursor.Hide();
            captured = true;
            SyncButtons();
            arena.Focus();
            status.Text = "손을 편한 위치에 놓고 Space를 누르세요.  ·  Esc로 중단";
            render.Start();
            arena.Invalidate();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (run != null && key == Keys.Escape) { Stop("측정을 중단했어요."); return true; }
            if (run != null && key == Keys.Space)
            {
                // Ignore keyboard auto-repeat so that a held key cannot start the next target.
                if (!armed && (msg.LParam.ToInt64() & (1L << 30)) == 0)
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
            if (m.Msg == 0x00ff && run != null && armed)
            {
                MousePacket packet;
                bool read = RawMouse.Read(m.LParam, out packet);
                if (read && selected == IntPtr.Zero && pulsarHandles.Contains(packet.Device)
                    && (packet.Dx != 0 || packet.Dy != 0)) selected = packet.Device;
                if (read && packet.Device == selected)
                {
                    run.Move(packet.Dx, packet.Dy);
                    dirty = true;
                    if (packet.LeftDown)
                    {
                        lastX = run.X; lastY = run.Y;
                        lastTargetX = run.Trials[run.Index].TargetX;
                        lastTargetY = run.Trials[run.Index].TargetY;
                        showLast = true;
                        run.Click(trialClock.Elapsed.TotalMilliseconds);
                        armed = false;
                        if (run.Complete) Finish();
                        else status.Text = "손을 제자리로 옮긴 뒤 Space를 눌러 다음 표적을 여세요.  ·  Esc로 중단";
                        arena.Invalidate();
                    }
                }
            }
            if (m.Msg == 0xfe && m.WParam.ToInt64() == 2 && run != null && m.LParam == selected)
                Stop("선택한 마우스의 연결이 끊겼어요. 다시 연결하고 장치를 찾아 주세요.");
            base.WndProc(ref m);
        }

        void Stop(string message)
        {
            run = null; armed = false;
            trialClock.Reset();
            render.Stop();
            if (captured)
            {
                Cursor.Clip = previousClip == SystemInformation.VirtualScreen ? Rectangle.Empty : previousClip;
                Cursor.Show();
                captured = false;
            }
            if (inputOwner != null)
            {
                inputOwner.ReleaseMutex();
                inputOwner.Dispose();
                inputOwner = null;
            }
            status.Text = message;
            SyncButtons();
            arena.Invalidate();
        }

        void Finish()
        {
            if (run.Comparing) summary = run.Comparison();
            else
            {
                candidate = Measurement.Fit(run.Samples, out reasons);
                candidate = new GainProfile(candidate.Gains, (int)dpi.Value);
                hasProfile = true;
                profileTitle = "측정한 방향별 감도";
                summary = String.Format("{0} DPI 기준 · 첫 클릭 64회 중 유효 {1}회\n배율이 1.000인 방향은 기본 감도를 사용해요.", (int)dpi.Value, run.Samples.Sum(s => s.Count));
            }
            Stop("측정을 마쳤어요. 왼쪽에서 프로필을 저장하거나 다시 비교할 수 있어요.");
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

        void ApplyProfile()
        {
            string home = AppDomain.CurrentDomain.BaseDirectory;
            if (!File.Exists(Path.Combine(home, "interception.dll")) || !File.Exists(Path.Combine(home, "VectorTune.Filter.exe")))
            {
                MessageBox.Show(this, "Windows 전체 적용에는 별도 Interception 드라이버와 실행 파일 옆의 x64 interception.dll이 필요해요. 설치 조건은 README의 ‘Windows 전체 적용’을 참고하세요. 기본 측정과 비교는 바로 사용할 수 있어요.",
                    "Windows 전체 적용", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string reference = candidate.ReferenceDpi > 0 ? "측정 기준은 " + candidate.ReferenceDpi + " DPI예요. " : "";
            if (MessageBox.Show(this, reference + "펄사 마우스 움직임에 표시된 배율을 적용할까요? 보정 창에서 Ctrl+C를 누르면 끝나요.", "Windows 전체 적용", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VectorTune");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "active-profile.json");
                candidate.Save(path);
                Process.Start(new ProcessStartInfo(Path.Combine(home, "VectorTune.Filter.exe"), "\"" + path + "\" --from-ui") { UseShellExecute = true, WorkingDirectory = home });
                status.Text = "보정 창에서 장치 확인 결과와 적용 상태를 확인하세요.";
            }
            catch (Exception ex) { status.Text = "보정 실행 실패 · " + ex.Message; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (run != null) Stop("");
            render.Dispose();
            base.OnFormClosed(e);
        }

        void Write(Graphics g, string text, float size, Color color, float x, float y, bool bold)
        {
            using (var f = new Font(Font.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular))
            using (var b = new SolidBrush(color)) g.DrawString(text, f, b, x, y);
        }

        void PaintArena(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = arena.ClientSize.Width, h = arena.ClientSize.Height;
            if (run == null)
            {
                Write(g, profileTitle, 21, Ink, 24, 22, true);
                Write(g, summary, 10, Muted, 26, 76, false);
                int top = 163, row = Math.Max(32, Math.Min(51, (h-top-25)/8));
                double[] gains = candidate.Gains;
                for (int i = 0; i < 8; i++)
                {
                    int y = top + i * row;
                    using (var line = new Pen(Color.FromArgb(208, 220, 210))) g.DrawLine(line, 26, y, w-26, y);
                    Write(g, Labels[i], 11, Ink, 27, y+5, false);
                    Write(g, gains[i].ToString("0.000", CultureInfo.InvariantCulture) + " ×", 11, Pine, 135, y+5, true);
                    Write(g, reasons[i], 9, Muted, 235, y+7, false);
                }
                return;
            }
            Write(g, run.Comparing ? "블라인드 비교" : "8방향 측정", 20, Ink, 24, 20, true);
            Write(g, String.Format("표적 {0} / {1}", run.Index + 1, run.Trials.Count), 11, Muted, 26, 66, false);
            float cx = w/2f, cy = (h+64)/2f, radius = Math.Max(32, Math.Min((w-100)/2f, (h-195)/2f)*0.86f);
            using (var guide = new Pen(Color.FromArgb(206, 217, 207)))
            {
                g.DrawEllipse(guide, cx-radius, cy-radius, 2*radius, 2*radius);
                g.DrawLine(guide, cx-9, cy, cx+9, cy);
                g.DrawLine(guide, cx, cy-9, cx, cy+9);
            }
            if (armed || showLast)
            {
                double scale = radius / run.Reach;
                var trial = run.Trials[run.Index];
                float tx = cx + (float)((armed ? trial.TargetX : lastTargetX)*scale);
                float ty = cy + (float)((armed ? trial.TargetY : lastTargetY)*scale);
                float r = radius*0.08f;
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
