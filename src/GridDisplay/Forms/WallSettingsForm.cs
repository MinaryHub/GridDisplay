using System.Diagnostics;
using GridDisplay.Models;
using GridDisplay.Services;
using Microsoft.Win32;

namespace GridDisplay.Forms;

/// <summary>
/// App-wide wall preferences so users no longer have to edit settings.json by hand.
/// Writes directly to the shared <see cref="AppState"/> on OK; the caller persists and applies it.
/// </summary>
public sealed class WallSettingsForm : Form
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly int Dx = L.Korean ? 0 : 48;

    private readonly AppState _state;
    private readonly string _originalBrowserArgs;
    private readonly bool _canConfigureStartup;
    private readonly string _startupValueName;

    private readonly CheckBox _startFullScreen = new() { Text = L.T("시작할 때 전체 화면으로 열기 (F11)", "Open in full screen at startup (F11)"), AutoSize = true };
    private readonly CheckBox _topMost = new() { Text = L.T("전체 화면·확대 시 항상 다른 창 위에 표시", "Keep above other windows when full screen or zoomed"), AutoSize = true };
    private readonly CheckBox _showLabels = new() { Text = L.T("격자 칸 아래에 이름표·상태 배지 표시", "Show name strip and status badges under grid cells"), AutoSize = true };
    private readonly NumericUpDown _cellGap = new() { Minimum = 0, Maximum = 64, Increment = 1 };
    private readonly CheckBox _autoStart = new() { Text = L.T("Windows 시작 시 자동으로 실행", "Start automatically when Windows starts"), AutoSize = true };

    private readonly NumericUpDown _stillRefresh = new() { Minimum = 0, Maximum = 1440, Increment = 1 };
    private readonly NumericUpDown _recycleHours = new() { Minimum = 0, Maximum = 720, Increment = 1 };
    private readonly CheckBox _suspendHidden = new() { Text = L.T("숨겨진 칸 메모리 절약 (전환 시 약간 지연)", "Save memory on hidden cells (slight switch delay)"), AutoSize = true };
    private readonly CheckBox _memorySaver = new() { Text = L.T("브라우저 저메모리 모드 (지도·영상은 끄기 권장 · 재시작 필요)", "Browser low-memory mode (off for maps/video · needs restart)"), AutoSize = true };
    private readonly NumericUpDown _heapLimit = new() { Minimum = 0, Maximum = 4096, Increment = 64 };

    private readonly Font _dialogFont;
    private readonly Font _sectionFont;

    public bool Changed { get; private set; }
    public bool RestartNeeded { get; private set; }

    public WallSettingsForm(AppState state)
    {
        _state = state;
        _originalBrowserArgs = state.BrowserArguments();
        _canConfigureStartup = !AppVersion.IsPackaged
            && !string.IsNullOrEmpty(Environment.ProcessPath)
            && Path.GetFileName(Environment.ProcessPath).Equals("GridDisplay.exe", StringComparison.OrdinalIgnoreCase);
        _startupValueName = AppPaths.HasProfile ? $"GridDisplay ({AppPaths.ProfileName})" : "GridDisplay";

        Text = L.T("환경 설정", "Wall settings");
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        _dialogFont = new Font("Segoe UI", 9f);
        Font = _dialogFont;
        _sectionFont = new Font(_dialogFont, FontStyle.Bold);
        ClientSize = new Size(S(540 + Dx), S(432));

        // --- display & window ---
        var displayBox = new GroupBox { Text = L.T("화면 및 창", "Display & window"), Bounds = new Rectangle(S(12), S(12), S(516 + Dx), S(162)) };
        _startFullScreen.Location = new Point(S(16), S(26));
        _topMost.Location = new Point(S(16), S(52));
        _showLabels.Location = new Point(S(16), S(78));
        displayBox.Controls.Add(_startFullScreen);
        displayBox.Controls.Add(_topMost);
        displayBox.Controls.Add(_showLabels);

        displayBox.Controls.Add(new Label { Text = L.T("칸 사이 간격", "Cell gap"), Bounds = new Rectangle(S(16), S(109), S(96 + Dx), S(20)) });
        _cellGap.Bounds = new Rectangle(S(116 + Dx), S(106), S(70), S(23));
        displayBox.Controls.Add(_cellGap);
        displayBox.Controls.Add(new Label
        {
            Text = L.T("픽셀 · 선택 테두리 표시에는 4 이상 권장", "px · 4+ recommended for selection frames"),
            Bounds = new Rectangle(S(194 + Dx), S(109), S(310), S(20)),
            ForeColor = SystemColors.GrayText,
        });

        _autoStart.Location = new Point(S(16), S(134));
        _autoStart.Visible = _canConfigureStartup;
        displayBox.Controls.Add(_autoStart);
        Controls.Add(displayBox);

        // --- performance & refresh ---
        var perfBox = new GroupBox { Text = L.T("성능 및 새로 고침", "Performance & refresh"), Bounds = new Rectangle(S(12), S(184), S(516 + Dx), S(196)) };
        perfBox.Controls.Add(new Label { Text = L.T("정지 화면 갱신", "Still refresh"), Bounds = new Rectangle(S(16), S(29), S(112 + Dx), S(20)) });
        _stillRefresh.Bounds = new Rectangle(S(132 + Dx), S(26), S(70), S(23));
        perfBox.Controls.Add(_stillRefresh);
        perfBox.Controls.Add(new Label
        {
            Text = L.T("분마다 · 0이면 처음 촬영본 유지", "min · 0 = keep first picture"),
            Bounds = new Rectangle(S(210 + Dx), S(29), S(294), S(20)),
            ForeColor = SystemColors.GrayText,
        });

        perfBox.Controls.Add(new Label { Text = L.T("브라우저 주기 재시작", "Browser recycle"), Bounds = new Rectangle(S(16), S(59), S(112 + Dx), S(20)) });
        _recycleHours.Bounds = new Rectangle(S(132 + Dx), S(56), S(70), S(23));
        perfBox.Controls.Add(_recycleHours);
        perfBox.Controls.Add(new Label
        {
            Text = L.T("시간마다 · 0이면 끔 (장기 가동 메모리 회수)", "hours · 0 = off (long-run memory cleanup)"),
            Bounds = new Rectangle(S(210 + Dx), S(59), S(294), S(20)),
            ForeColor = SystemColors.GrayText,
        });

        _suspendHidden.Location = new Point(S(16), S(90));
        _memorySaver.Location = new Point(S(16), S(116));
        perfBox.Controls.Add(_suspendHidden);
        perfBox.Controls.Add(_memorySaver);

        perfBox.Controls.Add(new Label { Text = L.T("JS 메모리 상한", "JS heap limit"), Bounds = new Rectangle(S(16), S(150), S(112 + Dx), S(20)) });
        _heapLimit.Bounds = new Rectangle(S(132 + Dx), S(147), S(70), S(23));
        perfBox.Controls.Add(_heapLimit);
        perfBox.Controls.Add(new Label
        {
            Text = L.T("MB · 0이면 제한 없음 (재시작 필요)", "MB · 0 = unlimited (needs restart)"),
            Bounds = new Rectangle(S(210 + Dx), S(150), S(294), S(20)),
            ForeColor = SystemColors.GrayText,
        });
        Controls.Add(perfBox);

        // --- footer buttons ---
        var dataBtn = new Button { Text = L.T("설정 폴더", "Data folder"), Bounds = new Rectangle(S(12), S(392), S(104), S(28)) };
        dataBtn.Click += (_, _) => OpenFolder(SetStore.RootDirectory);
        var logBtn = new Button { Text = L.T("로그 폴더", "Log folder"), Bounds = new Rectangle(S(122), S(392), S(104), S(28)) };
        logBtn.Click += (_, _) => OpenFolder(AppPaths.LocalRoot);
        var ok = new Button { Text = L.T("확인", "OK"), DialogResult = DialogResult.OK, Bounds = new Rectangle(S(356 + Dx), S(392), S(84), S(28)) };
        var cancel = new Button { Text = L.T("취소", "Cancel"), DialogResult = DialogResult.Cancel, Bounds = new Rectangle(S(444 + Dx), S(392), S(84), S(28)) };
        Controls.AddRange(new Control[] { dataBtn, logBtn, ok, cancel });
        AcceptButton = ok;
        CancelButton = cancel;

        LoadFromState();
        FormClosing += OnFormClosing;
    }

    private void LoadFromState()
    {
        _startFullScreen.Checked = _state.StartFullScreen;
        _topMost.Checked = _state.TopMostInFullScreen;
        _showLabels.Checked = _state.ShowCellLabels;
        _cellGap.Value = Math.Clamp(_state.CellGap, 0, 64);
        _stillRefresh.Value = Math.Clamp(_state.StillRefreshMinutes, 0, 1440);
        _recycleHours.Value = Math.Clamp(_state.CellRecycleHours, 0, 720);
        _suspendHidden.Checked = _state.SuspendHiddenCells;
        _memorySaver.Checked = _state.BrowserMemorySaver;
        _heapLimit.Value = Math.Clamp(_state.BrowserHeapLimitMB, 0, 4096);
        if (_canConfigureStartup) _autoStart.Checked = ReadAutoStart();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (DialogResult != DialogResult.OK) return;

        int heap = (int)_heapLimit.Value;
        if (heap != 0 && heap < 64) heap = 64;

        bool changed =
            _state.StartFullScreen != _startFullScreen.Checked
            || _state.TopMostInFullScreen != _topMost.Checked
            || _state.ShowCellLabels != _showLabels.Checked
            || _state.CellGap != (int)_cellGap.Value
            || _state.StillRefreshMinutes != (int)_stillRefresh.Value
            || _state.CellRecycleHours != (int)_recycleHours.Value
            || _state.SuspendHiddenCells != _suspendHidden.Checked
            || _state.BrowserMemorySaver != _memorySaver.Checked
            || _state.BrowserHeapLimitMB != heap;

        _state.StartFullScreen = _startFullScreen.Checked;
        _state.TopMostInFullScreen = _topMost.Checked;
        _state.ShowCellLabels = _showLabels.Checked;
        _state.CellGap = (int)_cellGap.Value;
        _state.StillRefreshMinutes = (int)_stillRefresh.Value;
        _state.CellRecycleHours = (int)_recycleHours.Value;
        _state.SuspendHiddenCells = _suspendHidden.Checked;
        _state.BrowserMemorySaver = _memorySaver.Checked;
        _state.BrowserHeapLimitMB = heap;
        _state.Normalize();

        if (_canConfigureStartup) WriteAutoStart(_autoStart.Checked);

        Changed = changed;
        RestartNeeded = !string.Equals(_originalBrowserArgs, _state.BrowserArguments(), StringComparison.Ordinal);
    }

    private bool ReadAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(_startupValueName) is string value && value.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private void WriteAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (enable)
                key.SetValue(_startupValueName, AppPaths.BuildLaunchCommand(Environment.ProcessPath!), RegistryValueKind.String);
            else
                key.DeleteValue(_startupValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                L.T($"자동 실행 설정을 저장하지 못했습니다: {ex.Message}", $"Could not save startup setting: {ex.Message}"),
                L.T("환경 설정", "Wall settings"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sectionFont.Dispose();
            _dialogFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private int S(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);
}
