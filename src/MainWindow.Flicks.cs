using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace VectorTune
{
    public sealed partial class MainWindow
    {
        readonly TabPage flickTab = new TabPage("첫 클릭 분석");
        readonly ComboBox flickDirection = new ComboBox();
        readonly Button exportFlicks = new Button { Text = "전체 클릭 CSV 저장…", AutoSize = true };
        readonly Label flickSource = new Label();
        readonly Label flickNumbers = new Label();
        readonly FlickPlot flickPlot = new FlickPlot();
        FlickReport flickReport;

        void BuildFlickTab()
        {
            var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(10), BackColor = Color.White, AutoScroll = true };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (Label label in new[] { flickSource, flickNumbers })
            {
                label.AutoSize = true;
                label.Dock = DockStyle.Fill;
                label.UseMnemonic = false;
                label.Padding = new Padding(0, 4, 0, 4);
            }
            flickSource.ForeColor = Muted;
            flickNumbers.ForeColor = Ink;
            flickDirection.DropDownStyle = ComboBoxStyle.DropDownList;
            flickDirection.AccessibleName = "분석할 표적 방향";
            flickDirection.Items.Add("8방향 전체");
            flickDirection.Items.AddRange(Labels);
            flickDirection.SelectedIndex = 0;
            flickDirection.Width = 175;
            flickDirection.SelectedIndexChanged += delegate { DrawFlickReport(); };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            bar.Controls.Add(flickDirection);
            bar.Controls.Add(exportFlicks);
            exportFlicks.Click += delegate {
                using (var dialog = new SaveFileDialog { Filter = "클릭 기록 (*.csv)|*.csv",
                    FileName = "VectorTune-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    try { flickReport.SaveCsv(dialog.FileName, Labels); status.Text = "첫 클릭 기록을 CSV로 저장했어요."; }
                    catch (Exception ex) { status.Text = "클릭 기록 저장 실패 · " + ex.Message; }
                }
            };
            body.Controls.Add(flickSource, 0, 0);
            body.Controls.Add(bar, 0, 1);
            body.Controls.Add(flickPlot, 0, 2);
            body.Controls.Add(flickNumbers, 0, 3);
            flickTab.Controls.Add(body);
        }

        void UpdateFlickTab()
        {
            if (!hasProfile || showingPractice)
            {
                resultTabs.TabPages.Remove(flickTab);
                return;
            }
            if (!resultTabs.TabPages.Contains(flickTab)) resultTabs.TabPages.Add(flickTab);
            flickDirection.SelectedIndex = 0;
            DrawFlickReport();
        }

        static string FlickCounts(string title, Result[] trials)
        {
            var counts = trials.GroupBy(FlickReport.Classify).ToDictionary(g => g.Key, g => g.Count());
            var names = new[] { "적중", "짧음", "지나침", "옆 빗나감" };
            var fields = Enum.GetValues(typeof(FlickKind)).Cast<FlickKind>().Select(k => {
                int count;
                counts.TryGetValue(k, out count);
                return String.Format("{0} {1}%", names[(int)k], Math.Round(100.0 * count / trials.Length, 1));
            });
            return String.Format("{0} {1}회   {2}", title, trials.Length, String.Join(" · ", fields));
        }

        void DrawFlickReport()
        {
            int d = flickDirection.SelectedIndex - 1;
            exportFlicks.Enabled = flickDirection.Enabled = flickReport != null;
            flickPlot.SetData(flickReport, d);
            if (flickReport == null)
            {
                flickSource.Text = "불러온 프로필에는 배율만 저장돼 있어요.";
                flickNumbers.Text = "기본·보정 블라인드 비교를 마치면 두 조건의 첫 클릭을 볼 수 있어요.";
                return;
            }
            flickSource.Text = (lastComparison != null && lastComparison.SameGain ? "이전 기록 · " : "") + flickReport.Source + "\n● 기본 감도" +
                (flickReport.After == null ? "   ·   보정 결과는 블라인드 비교를 마치면 표시해요." : "      ◇ 보정 감도");
            flickNumbers.Text = FlickCounts("기본", flickPlot.Before);
            if (flickReport.After != null)
                flickNumbers.Text += "\n" + FlickCounts("보정", flickPlot.After);
            if (d >= 0)
            {
                string basic = Session.Median(flickPlot.Before.Select(r => r.ForwardBias)).ToString("+0.0%;-0.0%;0.0%");
                string corrected = flickPlot.After == null ? "" : " → " +
                    Session.Median(flickPlot.After.Select(r => r.ForwardBias)).ToString("+0.0%;-0.0%;0.0%");
                flickNumbers.Text += "\n거리 오차 중앙값   " + basic + corrected;
            }
        }

        sealed class FlickPlot : Control
        {
            internal Result[] Before, After;
            int direction;
            static readonly Color CandidateColor = Color.FromArgb(154, 77, 29);

            internal FlickPlot()
            {
                Dock = DockStyle.Fill;
                BackColor = Color.White;
                DoubleBuffered = ResizeRedraw = true;
                AccessibleRole = AccessibleRole.Chart;
                AccessibleName = "첫 클릭 위치와 목표 중심의 차이";
            }

            internal void SetData(FlickReport report, int d)
            {
                direction = d;
                Before = report == null ? null : Select(report.Before);
                After = report == null || report.After == null ? null : Select(report.After);
                if (Before != null)
                    AccessibleDescription = direction < 0 ? String.Join(", ", Enumerable.Range(0, 8).Select(i =>
                        Labels[i] + " " + BiasText(Before, i) + (After == null ? "" : " → " + BiasText(After, i)))) :
                        FlickCounts("기본", Before) + (After == null ? "" : " / " + FlickCounts("보정", After));
                else AccessibleDescription = "측정 기록 없음";
                Invalidate();
            }

            Result[] Select(Result[] trials)
            {
                return trials.Where(r => direction < 0 || r.Trial.Direction == direction).ToArray();
            }

            static double Bias(Result[] data, int d)
            {
                return Session.Median(data.Where(r => r.Trial.Direction == d).Select(r => r.ForwardBias));
            }

            static string BiasText(Result[] data, int d)
            {
                return Bias(data, d).ToString("+0.0%;-0.0%;0.0%");
            }

            void Caption(Graphics g, string text, Rectangle bounds, TextFormatFlags align)
            {
                TextRenderer.DrawText(g, text, Font, bounds, Ink, align | TextFormatFlags.NoPadding |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }

            static void Mark(Graphics g, float x, float y, bool after)
            {
                if (!after)
                {
                    using (var fill = new SolidBrush(Color.FromArgb(175, Pine)))
                        g.FillEllipse(fill, x-3.5f, y-3.5f, 7, 7);
                }
                else using (var pen = new Pen(CandidateColor, 2))
                    g.DrawPolygon(pen, new[] { new PointF(x, y-5), new PointF(x+5, y), new PointF(x, y+5), new PointF(x-5, y) });
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Before == null || Width < 220 || Height < 120) return;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (direction < 0) DrawOverview(g);
                else DrawEndpoints(g);
            }

            void DrawOverview(Graphics g)
            {
                Caption(g, "첫 클릭 거리의 중앙 오차", new Rectangle(0, 0, Width, 25), TextFormatFlags.Left);
                int left = 85, right = Width - 10;
                int center = (left + right) / 2;
                int row = Math.Max(1, Math.Min(46, (Height - 57) / 8));
                double[] baseline = Enumerable.Range(0, 8).Select(i => Bias(Before, i)).ToArray();
                double[] candidate = After == null ? null : Enumerable.Range(0, 8).Select(i => Bias(After, i)).ToArray();
                var both = candidate == null ? baseline : baseline.Concat(candidate);
                double span = Math.Max(0.10, Math.Ceiling(both.Max(v => Math.Abs(v)) * 20) / 20);
                Caption(g, String.Format("짧음 {0:0.#}%", span*100), new Rectangle(left, 25, center-left, 24), TextFormatFlags.Left);
                Caption(g, "0", new Rectangle(center-12, 25, 24, 24), TextFormatFlags.HorizontalCenter);
                Caption(g, String.Format("{0:0.#}% 지나침", span*100), new Rectangle(center+12, 25, right-center-12, 24), TextFormatFlags.Right);
                using (var axis = new Pen(Color.FromArgb(110, 130, 121)))
                using (var grid = new Pen(Color.FromArgb(222, 231, 226)))
                {
                    g.DrawLine(axis, center, 51, center, 52+8*row);
                    for (int i = 0; i < 8; i++)
                    {
                        int y = 52 + row*i + row/2;
                        Caption(g, Labels[i], new Rectangle(0, y-row/2, left-4, row), TextFormatFlags.Left);
                        g.DrawLine(grid, left, y, right, y);
                        float x = center + (float)(baseline[i]/span*(center-left-6));
                        Mark(g, x, y, false);
                        if (candidate != null) Mark(g, center + (float)(candidate[i]/span*(center-left-6)), y, true);
                    }
                }
            }

            void DrawEndpoints(Graphics g)
            {
                Caption(g, Labels[direction] + " · 표적 중심에 맞춰 겹친 첫 클릭", new Rectangle(0, 0, Width, 24), TextFormatFlags.Left);
                var all = After == null ? Before : Before.Concat(After);
                double extent = all.Max(r => Math.Max(Math.Abs(r.ForwardBias), Math.Abs(r.SideBias)));
                double span = Math.Max(0.15, Math.Ceiling(extent*20) / 20);
                int half = Math.Min(Width-24, Height-58) / 2;
                if (half < 1) return;
                int cx = Width/2, cy = 30+half;
                float radius = (float)(half * Session.HitRadius / span);
                using (var grid = new Pen(Color.FromArgb(194, 209, 201)))
                using (var area = new SolidBrush(Color.FromArgb(231, 244, 238)))
                {
                    g.FillEllipse(area, cx-radius, cy-radius, radius*2, radius*2);
                    g.DrawEllipse(grid, cx-radius, cy-radius, radius*2, radius*2);
                    g.DrawLine(grid, cx-half, cy, cx+half, cy);
                    g.DrawLine(grid, cx, cy-half, cx, cy+half);
                }
                foreach (Result r in all)
                    Mark(g, cx + (float)(half*r.ForwardBias/span), cy + (float)(half*r.SideBias/span), r.Trial.Corrected);
                Caption(g, String.Format("← 짧음    ·    원 안은 적중    ·    지나침 →     축 ±{0:0.#}%", span*100),
                    new Rectangle(0, Height-26, Width, 26), TextFormatFlags.HorizontalCenter);
            }
        }
    }
}
