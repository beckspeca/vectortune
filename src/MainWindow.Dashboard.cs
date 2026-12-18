using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace VectorTune
{
    public sealed partial class MainWindow
    {
        readonly Panel dashboard = new Panel();
        readonly TabControl resultTabs = new TabControl();
        readonly TabPage overview = new TabPage("측정 안내");
        readonly TabPage directions = new TabPage("방향별 배율");
        readonly Panel overviewScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        readonly DataGridView gainList = new DataGridView();
        readonly Label dashboardTitle = new Label();
        ComparisonStats lastComparison;
        string decisionText, spreadText;

        void BuildDashboard(Panel workspace)
        {
            dashboard.Dock = DockStyle.Fill;
            dashboard.Padding = new Padding(20);
            dashboard.BackColor = Color.FromArgb(241, 246, 243);
            workspace.Controls.Add(dashboard);
            var header = new Panel { Height = 74, Dock = DockStyle.Top, BackColor = Pine, Padding = new Padding(18, 0, 8, 0) };
            dashboardTitle.Dock = DockStyle.Fill;
            dashboardTitle.TextAlign = ContentAlignment.MiddleLeft;
            dashboardTitle.ForeColor = Color.White;
            dashboardTitle.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
            header.Controls.Add(dashboardTitle);
            resultTabs.Dock = DockStyle.Fill;
            resultTabs.Padding = new Point(16, 5);
            resultTabs.AccessibleName = "측정 결과 보기";
            resultTabs.TabPages.Add(overview);
            overview.Controls.Add(overviewScroll);
            overviewScroll.BackColor = Color.White;
            overviewScroll.Padding = new Padding(16);
            directions.Padding = new Padding(8);
            directions.BackColor = Color.White;
            gainList.AccessibleName = "방향별 보정 배율과 판정 이유";
            gainList.Dock = DockStyle.Fill;
            gainList.ReadOnly = true;
            gainList.AllowUserToAddRows = gainList.AllowUserToDeleteRows = gainList.AllowUserToResizeRows = false;
            gainList.AllowUserToResizeColumns = gainList.RowHeadersVisible = false;
            gainList.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            gainList.MultiSelect = false;
            gainList.BackgroundColor = Color.White;
            gainList.GridColor = Color.FromArgb(217, 227, 221);
            gainList.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            gainList.BorderStyle = BorderStyle.None;
            gainList.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            gainList.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            gainList.DefaultCellStyle.Padding = new Padding(4);
            gainList.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            gainList.Columns.Add("direction", "방향");
            gainList.Columns.Add("gain", "배율");
            gainList.Columns.Add("reason", "판정 이유");
            foreach (DataGridViewColumn column in gainList.Columns)
                column.SortMode = DataGridViewColumnSortMode.NotSortable;
            gainList.Columns[0].AutoSizeMode = gainList.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells;
            gainList.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            directions.Controls.Add(gainList);
            BuildFlickTab();
            dashboard.Controls.Add(resultTabs);
            dashboard.Controls.Add(header);
            UpdateDashboard();
        }

        Label DashboardLabel(string text, bool heading)
        {
            var label = new Label { Text = text, AutoSize = true, Dock = DockStyle.Fill,
                UseMnemonic = false, ForeColor = heading ? Pine : Ink, Padding = new Padding(4, heading ? 12 : 5, 4, 4) };
            if (heading) label.Font = dashboardTitle.Font;
            return label;
        }

        void AddDashboardRow(TableLayoutPanel body, string title, string value)
        {
            int row = body.RowCount++;
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var name = DashboardLabel(title, false);
            name.ForeColor = Muted;
            name.Padding = new Padding(8, 9, 4, 9);
            var content = DashboardLabel(value, false);
            content.Padding = new Padding(8, 9, 6, 9);
            if (row % 2 == 1) name.BackColor = content.BackColor = Color.FromArgb(243, 247, 244);
            body.Controls.Add(name, 0, row);
            body.Controls.Add(content, 1, row);
        }

        void AddDashboardHeading(TableLayoutPanel body, string text)
        {
            int row = body.RowCount++;
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var title = DashboardLabel(text, true);
            body.Controls.Add(title, 0, row);
            body.SetColumnSpan(title, 2);
        }

        void UpdateDashboard()
        {
            overviewScroll.SuspendLayout();
            try
            {
                undoPractice = null;
                while (overviewScroll.Controls.Count > 0) overviewScroll.Controls[0].Dispose();
                var body = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 0, BackColor = Color.White };
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
                body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                overviewScroll.Controls.Add(body);
                bool ready = hasProfile || lastComparison != null;
                dashboardTitle.Text = ready ? profileTitle : "마우스 감도 측정";
                overview.Text = ready ? "결과 요약" : "측정 안내";
                if (showingPractice) DrawPracticeOverview(body);
                else if (lastComparison != null)
                {
                    ComparisonStats s = lastComparison;
                    int split = decisionText.IndexOf(" · ", StringComparison.Ordinal);
                    AddDashboardHeading(body, split < 0 ? decisionText : decisionText.Substring(0, split));
                    if (split >= 0) AddDashboardRow(body, "판정 이유", decisionText.Substring(split + 3));
                    AddDashboardRow(body, "비교 조건", s.SameGain ? "기본 A → 기본 B  ·  두 조건 모두 1배" : "기본 → 보정  ·  같은 방향과 거리의 표적 16쌍");
                    AddDashboardRow(body, "첫 클릭 오차", String.Format("{0:P1} → {1:P1}  ·  쌍별 감소 중앙값 {2:+0.0;-0.0;0.0}%p",
                        s.MedianErrorBefore, s.MedianErrorAfter, 100 * s.MedianPairedImprovement));
                    AddDashboardRow(body, "첫 클릭 시간", String.Format("{0:0} → {1:0} ms  ·  쌍별 변화 중앙값 {2:+0;-0;0} ms",
                        s.MedianMillisecondsBefore, s.MedianMillisecondsAfter, s.MedianPairedTimeChange));
                    AddDashboardRow(body, "감도 대조", spreadText);
                    if (!s.SameGain) AddDashboardRow(body, "첫 클릭 분석", "두 감도의 8방향 오차를 겹쳐 보고, 방향을 골라 실제 클릭 위치를 확인하세요.");
                    if (s.AdjustedDirectionPairs > 0)
                        AddDashboardRow(body, "보정한 방향", String.Format("해당 방향 표적 {0}쌍의 오차 감소 중앙값 {1:+0.0;-0.0;0.0}%p",
                            s.AdjustedDirectionPairs, 100 * s.AdjustedDirectionImprovement));
                    foreach (DistanceStats d in s.Distances)
                        AddDashboardRow(body, d.Factor < 1 ? "가까운 표적" : "먼 표적",
                            String.Format("오차 {0:P1} → {1:P1}  ·  적중 {2}/{4} → {3}/{4}\n오차 감소 {5}쌍 / 증가 {6}쌍 / 동률 {7}쌍",
                            d.MedianErrorBefore, d.MedianErrorAfter, d.HitsBefore, d.HitsAfter, d.Pairs, d.Wins, d.Losses, d.Ties));
                }
                else if (hasProfile)
                {
                    AddDashboardHeading(body, "측정 프로필");
                    AddDashboardRow(body, "결과", summary);
                    AddDashboardRow(body, "방향별 결과", flickReport == null ? "방향별 배율 탭에서 저장한 값을 확인하세요."
                        : "첫 클릭 분석 탭에서 짧거나 지나친 방향을, 방향별 배율 탭에서 보정값과 이유를 확인하세요.");
                    AddDashboardRow(body, "다음 단계", "같은 기기와 DPI로 기본끼리 대조를 마친 뒤 기본·보정 블라인드 비교를 실행하세요.");
                }
                else
                {
                    AddDashboardHeading(body, "측정 준비");
                    AddDashboardRow(body, "입력 장치", "왼쪽에서 마우스를 고르고 평소 사용하는 DPI를 입력하세요.");
                    AddDashboardRow(body, "개인화 연습", "8방향으로 가까운 표적과 먼 표적을 조준해요. 반복해서 짧거나 길게 움직인 방향을 더 연습해요. 방향별 거리 오차의 중앙값이 3% 미만이면 배율을 유지해요.");
                    AddDashboardRow(body, "워밍업", "처음이라면 8회 연습으로 손을 놓는 위치와 클릭 거리를 익히세요.");
                    AddDashboardRow(body, "8방향 측정", "측정 시작을 누르고 같은 마우스를 움직여 클릭하세요. 첫 클릭 64회 뒤 후보 방향만 8회씩 다시 재요.");
                    AddDashboardRow(body, "기본끼리 대조", "같은 감도로 32회 클릭해 평소 오차가 얼마나 달라지는지 기록해요.");
                    AddDashboardRow(body, "블라인드 비교", "가까운 표적과 먼 표적에서 기본과 보정을 번갈아 써요. 정확도와 첫 클릭 시간을 함께 확인해요.");
                }
                if (hasProfile)
                {
                    if (!resultTabs.TabPages.Contains(directions)) resultTabs.TabPages.Add(directions);
                    gainList.Rows.Clear();
                    double[] gains = candidate.Gains;
                    for (int i = 0; i < gains.Length; i++)
                    {
                        int row = gainList.Rows.Add(Labels[i], gains[i].ToString("0.000", CultureInfo.InvariantCulture) + " ×", reasons[i]);
                        if (gains[i] != 1) gainList.Rows[row].DefaultCellStyle.BackColor = Color.FromArgb(222, 241, 230);
                    }
                    gainList.ClearSelection();
                }
                UpdateFlickTab();
                resultTabs.SelectedTab = overview;
                overviewScroll.AutoScrollPosition = Point.Empty;
            }
            finally { overviewScroll.ResumeLayout(true); }
        }
    }
}
