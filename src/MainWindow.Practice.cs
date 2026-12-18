using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace VectorTune
{
    public sealed partial class MainWindow
    {
        enum PersonalAction { None, Train, Review }
        PersonalAction pendingPersonal;
        string practiceFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VectorTune", "Practice");
        PracticeJournal activePractice, practiceJournal;
        string practiceDevice, practiceFeedback;
        bool showingPractice;
        Button undoPractice;

        // Asked when the saved record is damaged; tests replace it.
        Func<IWin32Window, bool> confirmArchiveDamaged = owner => {
            return MessageBox.Show(owner, "저장된 개인화 연습 기록을 읽을 수 없어요.\n원본을 보관하고 이 마우스와 DPI의 기록을 새로 시작할까요?",
                "VectorTune", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        };

        bool OpenPersonalSession()
        {
            try
            {
                PracticeJournal journal;
                try { journal = PracticeJournal.Open(practiceFolder, selectedPath, (int)dpi.Value); }
                catch (PracticeJournal.CorruptException)
                {
                    ReleaseCursor();
                    if (!confirmArchiveDamaged(this))
                    {
                        Stop("손상된 연습 기록을 그대로 두었어요. 새로 시작하려면 다시 눌러 주세요.");
                        return false;
                    }
                    journal = PracticeJournal.Archive(practiceFolder, selectedPath, (int)dpi.Value);
                }
                if (pendingPersonal == PersonalAction.Train)
                {
                    run = Session.PersonalPractice((int)dpi.Value, journal.Current, random);
                    activePractice = journal;
                    return true;
                }
                if (journal.Sessions == 0)
                {
                    Stop("이 마우스와 DPI의 기록이 아직 없어요. 개인화 연습 시작을 눌러 주세요.");
                    return false;
                }
                ShowPersonalResult(journal, selectedLabel, "저장된 방향별 배율을 불러왔어요.", null, null);
                Stop("내 연습 기록을 열었어요.");
            }
            catch (Exception ex) { Stop("개인화 기록 열기 실패 · " + ex.Message); }
            return false;
        }

        void FinishPersonalSession()
        {
            string[] notes;
            var next = run.FitProfile((int)dpi.Value, out notes);
            double[] before = activePractice.Current.Gains, after = next.Gains;
            var changed = Enumerable.Range(0, 8).Where(i => after[i] != before[i]).ToArray();
            foreach (int i in changed)
                notes[i] = String.Format("{0:0.000} → {1:0.000} × · {2}", before[i], after[i], notes[i]);
            var initial = run.Results.Where(r => !r.Trial.Repeat).ToList();
            string feedback = String.Format("8방향 연습 {0}회 중 {1}회 적중 · 첫 클릭 중앙값 {2:0} ms", initial.Count,
                initial.Count(r => r.Hit), Session.Median(initial.Select(r => r.Milliseconds)));
            if (run.RecheckDirections.Length > 0)
                feedback += "\n집중 연습 " + String.Join(", ", run.RecheckDirections.Select(i => Labels[i])) + " · 방향마다 8회";
            string change = changed.Length == 0 ? "이번에는 8방향 모두 현재 배율을 유지해요." :
                "다음 연습부터 " + String.Join(", ", changed.Select(i => Labels[i])) + " 방향의 새 배율을 사용해요.";
            try
            {
                var saved = activePractice.Finish(next);
                ShowPersonalResult(saved, selectedLabel, change, feedback, notes);
                Stop("개인화 연습을 저장했어요. 같은 마우스와 DPI로 다음 회차를 이어갈 수 있어요.");
            }
            catch (Exception ex) { Stop("이번 연습을 저장하지 못했어요 · " + ex.Message); }
        }

        void ShowPersonalResult(PracticeJournal journal, string device, string message, string feedback, string[] notes)
        {
            practiceJournal = journal;
            practiceDevice = device;
            practiceFeedback = feedback;
            candidate = journal.Current;
            hasProfile = showingPractice = true;
            lastComparison = null;
            flickReport = null;
            reasons = notes ?? Enumerable.Repeat("개인화 연습에 저장된 배율", 8).ToArray();
            summary = message;
            profileTitle = "내 개인화 연습";
            UpdateDashboard();
        }

        void DrawPracticeOverview(TableLayoutPanel body)
        {
            AddDashboardHeading(body, String.Format("개인화 연습 · {0}회 완료", practiceJournal.Sessions));
            AddDashboardRow(body, "연습 조건", practiceDevice + " · " + candidate.ReferenceDpi + " DPI");
            if (practiceFeedback != null) AddDashboardRow(body, "이번 연습", practiceFeedback);
            AddDashboardRow(body, "방향별 조정", summary);
            AddDashboardRow(body, "다음 연습", "같은 장치와 DPI로 시작하면 저장한 배율로 이어가요. 방향별 배율 탭에서 값을 확인할 수 있어요.");
            AddDashboardRow(body, "효과 확인", "기본끼리 대조 후 기본·보정 블라인드 비교를 하면 실제 첫 클릭 오차와 시간을 비교할 수 있어요.");
            if (practiceJournal.Previous == null) return;
            undoPractice = new Button { Text = "마지막으로 바뀐 배율 되돌리기 (1단계)", AutoSize = true, MinimumSize = new Size(0, 36) };
            undoPractice.Click += delegate {
                if (!Idle || WindowsFilterBusy) return;
                try
                {
                    var restored = practiceJournal.Undo();
                    ShowPersonalResult(restored, practiceDevice, "직전 변경 전의 배율로 돌아갔어요.", null, null);
                    status.Text = "다음 개인화 연습에 복원한 배율을 사용해요.";
                    SyncButtons();
                }
                catch (Exception ex) { status.Text = "배율 복원 실패 · " + ex.Message; }
            };
            int row = body.RowCount++;
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            body.Controls.Add(undoPractice, 1, row);
        }
    }
}
