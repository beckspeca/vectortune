using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace VectorTune
{
    // Windows-wide gain: the main window starts VectorTune.Filter.exe as a hidden managed child,
    // shows "on" only after the child reports a verified filter, and releases it from the same button.
    public sealed partial class MainWindow
    {
        FilterSupervisor winFilter;
        System.Windows.Forms.Timer filterTimer;
        string pendingProfile;

        // UI contract: true while the Windows filter is starting, on or stopping.
        // Measurement and blind comparison must not start while this is true.
        public bool WindowsFilterBusy { get { return winFilter != null && winFilter.Busy; } }

        bool FilterFilesPresent(string home)
        {
            return File.Exists(Path.Combine(home, "interception.dll")) && File.Exists(Path.Combine(home, "VectorTune.Filter.exe"));
        }

        FilterSupervisor EnsureFilter(string home)
        {
            if (winFilter != null) return winFilter;
            string exe = Path.Combine(home, "VectorTune.Filter.exe");
            winFilter = new FilterSupervisor(
                delegate(string path) { return new ProcessChild(exe, "\"" + path + "\" --managed", home); },
                delegate(Action action)
                {
                    // Child callbacks arrive on pool threads; ignore them once the window is gone.
                    try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
                    catch (InvalidOperationException) { }
                }, null);
            winFilter.Changed += OnWindowsFilterChanged;
            filterTimer = new System.Windows.Forms.Timer { Interval = 250 };
            filterTimer.Tick += delegate { if (winFilter != null) winFilter.Tick(); };
            return winFilter;
        }

        void OnWindowsFilterChanged(FilterState state, string message)
        {
            if (IsDisposed) return;
            if (state == FilterState.Idle) { if (filterTimer != null) filterTimer.Stop(); }
            else if (filterTimer != null && !filterTimer.Enabled) filterTimer.Start();
            if (state == FilterState.On || state == FilterState.Idle) ClearPendingProfile();
            status.Text = message;
            SyncButtons();
        }

        // Applies the apply button's label/state and blocks measurement controls while the filter is active.
        // Call at the end of SyncButtons(); this method never calls SyncButtons itself.
        void UpdateWindowsControls()
        {
            if (apply == null || start == null) return;
            FilterState state = winFilter == null ? FilterState.Idle : winFilter.State;
            if (state == FilterState.Idle)
            {
                apply.Text = "Windows 보정 꺼짐 · 켜기…";
                apply.Enabled = Idle && hasProfile && candidate.Gains.Any(g => g != 1);
                return;
            }
            start.Enabled = compare.Enabled = compareSame.Enabled = false;
            devices.Enabled = dpi.Enabled = refresh.Enabled = load.Enabled = false;
            apply.Text = state == FilterState.Stopping ? "Windows 보정 해제 중…" :
                state == FilterState.Starting ? "Windows 보정 준비 중 · 취소" : "Windows 보정 켜짐 · 해제";
            apply.Enabled = state != FilterState.Stopping;
        }

        void ApplyProfile()
        {
            string home = AppDomain.CurrentDomain.BaseDirectory;
            if (WindowsFilterBusy)
            {
                // The same button releases the filter.
                winFilter.Stop();
                return;
            }
            if (!Idle || !hasProfile || !candidate.Gains.Any(g => g != 1)) return;
            if (!FilterFilesPresent(home))
            {
                MessageBox.Show(this, "Windows 전체 적용에는 별도 Interception 드라이버와 실행 파일 옆의 x64 interception.dll이 필요해요. 설치 조건은 README의 ‘Windows 전체 적용’을 참고하세요. 기본 측정과 비교는 바로 사용할 수 있어요.",
                    "Windows 전체 적용", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string reference = candidate.ReferenceDpi > 0 ? "측정 기준은 " + candidate.ReferenceDpi + " DPI예요. " : "";
            if (MessageBox.Show(this, reference + "펄사 마우스 움직임에 표시된 배율을 적용할까요? 이 창의 같은 버튼으로 언제든 해제할 수 있고, 창을 닫으면 자동으로 해제돼요. 적용 중에는 측정을 시작할 수 없어요.",
                    "Windows 전체 적용", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            try
            {
                FilterSupervisor filter = EnsureFilter(home);
                pendingProfile = Path.GetTempFileName();
                candidate.Save(pendingProfile);
                filter.Start(pendingProfile);
            }
            catch (Exception ex)
            {
                status.Text = "보정 실행 실패 · " + ex.Message;
                SyncButtons();
                ClearPendingProfile();
            }
        }

        // Synchronous release for window close; safe to call repeatedly and when nothing was started.
        void CloseWindowsFilter()
        {
            FilterSupervisor filter = winFilter;
            if (filterTimer != null) { filterTimer.Dispose(); filterTimer = null; }
            if (filter != null) filter.Shutdown();
            ClearPendingProfile();
        }

        void ClearPendingProfile()
        {
            if (pendingProfile == null) return;
            try { File.Delete(pendingProfile); pendingProfile = null; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
