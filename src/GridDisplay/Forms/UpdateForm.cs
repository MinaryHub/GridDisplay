using GridDisplay.Models;
using GridDisplay.Services;

namespace GridDisplay.Forms;

/// <summary>
/// Version info and the manual update path: which build is running, where updates come from, and
/// the two ways to take one. Edits are written straight into the shared <see cref="AppState"/> —
/// the caller owns saving, the same aliasing the rest of the app relies on.
///
/// A Store install gets a different dialog: no feed address, no install buttons, one button that
/// opens the Store. Not cosmetic — <see cref="AppVersion.IsStoreInstall"/> also disarms
/// <see cref="UpdateService"/>, and the dialog has to stop offering what the service refuses.
/// </summary>
public sealed class UpdateForm : Form
{
    private readonly AppState _state;
    private readonly UpdateService _updates;
    private readonly bool _storeManaged = AppVersion.IsStoreInstall;

    private readonly TextBox _feedUrl = new();
    private readonly CheckBox _autoCheck = new() { Text = L.T("자동으로 확인", "Check automatically every"), AutoSize = true };
    private readonly NumericUpDown _hours = new() { Minimum = 1, Maximum = 168, Increment = 1, Value = 24 };
    private readonly Label _lastChecked = new() { AutoSize = true, ForeColor = Color.FromArgb(90, 90, 100) };
    private readonly Button _check = new() { Text = L.T("지금 확인", "Check now") };
    private readonly Label _status = new();
    private readonly ProgressBar _progress = new() { Visible = false };
    private readonly Button _installLater = new() { Text = L.T("설치 (다음 실행 시 적용)", "Install (applies on next start)"), Enabled = false };
    private readonly Button _installNow = new() { Text = L.T("설치 후 다시 시작", "Install and restart"), Enabled = false };
    private readonly Button _close = new() { Text = L.T("닫기", "Close") };

    private UpdateCheckResult? _found;
    private bool _busy;

    public UpdateForm(AppState state, UpdateService updates)
    {
        _state = state;
        _updates = updates;

        Text = L.T("버전 및 업데이트", "Version and updates");
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        Font = new Font("Segoe UI", 9f);
        // Authored at 96 DPI and scaled through S(...), like CellSettingsForm: the app runs
        // PerMonitorV2, so the font follows the monitor's scaling while raw pixels would clip.
        ClientSize = new Size(S(540), S(430));

        int y = S(12);

        // --- what is running ---
        var versionBox = new GroupBox { Text = L.T("현재 버전", "Current version"), Bounds = new Rectangle(S(12), y, S(516), S(104)) };
        versionBox.Controls.Add(Caption(L.T("버전", "Version"), S(16), S(26)));
        versionBox.Controls.Add(Value(AppVersion.Display, S(110), S(26), S(390)));
        versionBox.Controls.Add(Caption(L.T("설치 형식", "Install type"), S(16), S(52)));
        versionBox.Controls.Add(Value(AppVersion.InstallKindText, S(110), S(52), S(390)));
        versionBox.Controls.Add(Caption(L.T("패키지", "Package"), S(16), S(78)));
        versionBox.Controls.Add(Value(
            string.IsNullOrEmpty(AppVersion.PackageFamilyName) ? "-" : AppVersion.PackageFamilyName,
            S(110), S(78), S(390)));
        Controls.Add(versionBox);
        y += S(116);

        // --- where updates come from ---
        var feedBox = new GroupBox { Text = L.T("업데이트 원본", "Update source"), Bounds = new Rectangle(S(12), y, S(516), S(126)) };
        if (_storeManaged) FillStoreFeedBox(feedBox); else FillSelfManagedFeedBox(feedBox);
        Controls.Add(feedBox);
        y += S(138);

        // --- check + result ---
        // No "check now" on a Store build: the Store already checked, and a button whose only
        // possible answer is "the Store handles it" is worse than no button.
        _check.Bounds = new Rectangle(S(12), y, S(110), S(28));
        _check.Click += async (_, _) => await RunCheckAsync().ConfigureAwait(true);
        _check.Visible = !_storeManaged;
        Controls.Add(_check);

        _status.Bounds = _storeManaged
            ? new Rectangle(S(12), y, S(516), S(46))
            : new Rectangle(S(132), y, S(396), S(46));
        Controls.Add(_status);
        y += S(54);

        _progress.Bounds = new Rectangle(S(12), y, S(516), S(12));
        Controls.Add(_progress);
        y += S(24);

        // The one action a Store build offers reuses this button: same slot, different job.
        // Widths fit the longest English captions ("Install (applies on next start)",
        // "Install now and restart"), which are wider than the Korean ones.
        _installLater.Bounds = new Rectangle(S(12), y, S(200), S(30));
        if (_storeManaged)
        {
            _installLater.Text = L.T("Microsoft Store 열기", "Open Microsoft Store");
            _installLater.Enabled = true;
            _installLater.Click += (_, _) => ShowApplyResult(UpdateService.OpenStoreUpdates());
        }
        else
        {
            _installLater.Click += async (_, _) => await ApplyAsync(restartNow: false).ConfigureAwait(true);
        }
        Controls.Add(_installLater);

        _installNow.Bounds = new Rectangle(S(220), y, S(170), S(30));
        _installNow.Click += async (_, _) => await ApplyAsync(restartNow: true).ConfigureAwait(true);
        _installNow.Visible = !_storeManaged;
        Controls.Add(_installNow);

        _close.Bounds = new Rectangle(S(428), y, S(100), S(30));
        _close.Click += (_, _) => Close();
        Controls.Add(_close);
        CancelButton = _close;

        LoadState();
        ShowResult(_storeManaged ? null : _updates.Last);
    }

    private void FillStoreFeedBox(GroupBox box) => box.Controls.Add(new Label
    {
        Text = L.T(
            "Microsoft Store가 이 앱의 업데이트를 관리합니다.\n\n" +
            "새 버전은 Store가 백그라운드에서 내려받아 설치하므로 주소를 지정하거나\n" +
            "직접 설치할 필요가 없습니다. 지금 바로 확인하려면 아래에서 Store를 여세요.",
            // No hard line breaks: the label wraps English on its own.
            "Microsoft Store manages updates for this app.\n\n" +
            "The Store downloads and installs new versions in the background, so there is no " +
            "address to set. To check right now, open the Store below."),
        Bounds = new Rectangle(S(16), S(28), S(484), S(80)),
    });

    private void FillSelfManagedFeedBox(GroupBox feedBox)
    {
        feedBox.Controls.Add(Caption(L.T("주소", "Address"), S(16), S(27)));
        _feedUrl.Bounds = new Rectangle(S(110), S(24), S(390), S(23));
        _feedUrl.PlaceholderText = AppVersion.IsPackaged
            ? "https://example/griddisplay/GridDisplay.appinstaller"
            : UpdateService.DefaultFeedUrl;
        feedBox.Controls.Add(_feedUrl);
        feedBox.Controls.Add(new Label
        {
            Text = AppVersion.IsPackaged
                ? L.T("비우면 설치 원본 사용 · .appinstaller 또는 update.json 주소",
                      "Blank = install source · .appinstaller or update.json address")
                : L.T("비우면 GitHub 공식 릴리스 자동 사용 · 사내 배포 시 update.json 주소 입력",
                      "Blank = official GitHub Releases · or enter a custom update.json address"),
            Bounds = new Rectangle(S(110), S(50), S(390), S(18)),
            ForeColor = Color.FromArgb(90, 90, 100),
        });

        _autoCheck.Location = new Point(S(112), S(78));
        _autoCheck.CheckedChanged += (_, _) => _hours.Enabled = _autoCheck.Checked;
        feedBox.Controls.Add(_autoCheck);
        _hours.Bounds = new Rectangle(_autoCheck.Location.X + _autoCheck.PreferredSize.Width + S(12), S(76), S(58), S(23));
        feedBox.Controls.Add(_hours);
        var hoursSuffix = new Label
        {
            Text = L.T("시간마다", "hours"),
            AutoSize = true,
            Location = new Point(_hours.Right + S(6), S(79)),
        };
        feedBox.Controls.Add(hoursSuffix);
        // English runs out of room on that row ("Check automatically every 24 hours  Last
        // checked …"), so the last-check note drops to a line of its own under the checkbox.
        _lastChecked.Location = L.Korean
            ? new Point(hoursSuffix.Right + S(16), S(79))
            : new Point(S(114), S(103));
        feedBox.Controls.Add(_lastChecked);
    }

    private void LoadState()
    {
        _feedUrl.Text = _state.UpdateFeedUrl;
        _autoCheck.Checked = _state.AutoCheckUpdates;
        _hours.Value = Math.Clamp(_state.UpdateCheckHours <= 0 ? 24 : _state.UpdateCheckHours, 1, 168);
        _hours.Enabled = _autoCheck.Checked;
        _lastChecked.Text = _state.LastUpdateCheckUtc is { } utc
            ? L.T($"마지막 확인 {utc.ToLocalTime():yyyy-MM-dd HH:mm}", $"Last checked {utc.ToLocalTime():yyyy-MM-dd HH:mm}")
            : L.T("확인한 적 없음", "Never checked");
    }

    /// <summary>Push the edits back before every action, so a check uses the address just typed.</summary>
    private void CommitState()
    {
        // Nothing to commit on a Store build — those controls were never shown, so writing them
        // back would only mark the state dirty and provoke a pointless save.
        if (_storeManaged) return;
        string url = _feedUrl.Text.Trim();
        bool autoCheck = _autoCheck.Checked;
        int hours = (int)_hours.Value;
        if (url == _state.UpdateFeedUrl && autoCheck == _state.AutoCheckUpdates && hours == _state.UpdateCheckHours)
            return;
        _state.UpdateFeedUrl = url;
        _state.AutoCheckUpdates = autoCheck;
        _state.UpdateCheckHours = hours;
        SettingsChanged = true;
    }

    /// <summary>
    /// Whether this build can finish the install on its own. An unpackaged copy can, but only
    /// when the feed offers a .zip with a hash beside it — the shape the release script produces,
    /// and the only one UpdateInstaller will unpack over the install folder.
    /// </summary>
    private static bool CanReplaceItself(UpdateCheckResult found) =>
        !AppVersion.IsPackaged
        && !string.IsNullOrWhiteSpace(found.Sha256)
        && (found.Source ?? string.Empty).EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>True once the dialog touched <see cref="AppState"/>; the caller turns it into a save.</summary>
    public bool SettingsChanged { get; private set; }

    /// <summary>
    /// True when an unpackaged update has been handed to the staged copy, which waits for this
    /// process to exit before it copies anything. The caller must close the wall: the staged
    /// copy gives up after 30 seconds, and the user was told the app would restart.
    /// </summary>
    public bool RestartRequested { get; private set; }

    private async Task RunCheckAsync()
    {
        if (_busy) return;
        CommitState();
        SetBusy(true, L.T("확인 중…", "Checking…"));
        try
        {
            var result = await _updates.CheckAsync().ConfigureAwait(true);
            ShowResult(result);
            LoadState();
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private async Task ApplyAsync(bool restartNow)
    {
        if (_busy || _found is null) return;
        CommitState();
        SetBusy(true, restartNow
            ? L.T("설치 중… 완료되면 앱이 다시 시작됩니다.", "Installing… the app restarts when it is done.")
            : L.T("설치 중…", "Installing…"));
        _progress.Visible = true;
        _progress.Value = 0;
        var progress = new Progress<int>(p => _progress.Value = Math.Clamp(p, 0, 100));
        try
        {
            ShowApplyResult(await _updates.ApplyAsync(_found, restartNow, progress).ConfigureAwait(true));
        }
        finally
        {
            _progress.Visible = false;
            SetBusy(false, null);
        }

        if (RestartRequested) Close();
    }

    /// <summary>
    /// Report an apply attempt. Anything but a failure retires the buttons: the work is either done
    /// or now somebody else's (the shell's, or the Store's), and pressing again would repeat it.
    /// </summary>
    private void ShowApplyResult(UpdateApplyResult result)
    {
        _status.ForeColor = result.Outcome == UpdateApplyOutcome.Failed ? Color.FromArgb(180, 40, 40) : ForeColor;
        _status.Text = result.Message;
        if (result.Outcome == UpdateApplyOutcome.Failed) return;
        // A packaged build is shut down by Windows itself (ForceTargetAppShutdown); the zip path
        // has nobody to do it but us.
        if (result.Outcome == UpdateApplyOutcome.Restarting && !AppVersion.IsPackaged) RestartRequested = true;
        // Opening the Store is repeatable and costs nothing, so that one button stays live.
        if (_storeManaged) return;
        _installLater.Enabled = false;
        _installNow.Enabled = false;
        _found = null;
    }

    private void ShowResult(UpdateCheckResult? result)
    {
        if (_storeManaged)
        {
            // The button is already labelled and enabled for the Store; only the caption is left.
            _status.ForeColor = ForeColor;
            _status.Text = L.T($"Microsoft Store가 자동으로 업데이트합니다 (현재 {AppVersion.Display}).",
                               $"Microsoft Store updates this app automatically (current: {AppVersion.Display}).");
            return;
        }

        _found = result is { Status: UpdateStatus.Available } ? result : null;

        UpdateInstallButtons();
        _installLater.Text = AppVersion.IsPackaged
            ? L.T("설치 (다음 실행 시 적용)", "Install (applies on next start)")
            : L.T("설치 파일 열기", "Open installer");
        _installNow.Text = AppVersion.IsPackaged
            ? L.T("설치 후 다시 시작", "Install and restart")
            : L.T("지금 설치하고 다시 시작", "Install now and restart");

        if (result is null)
        {
            _status.ForeColor = ForeColor;
            _status.Text = L.T("'지금 확인'을 눌러 새 버전을 확인하세요.", "Click 'Check now' to look for a new version.");
            return;
        }

        _status.ForeColor = result.Status switch
        {
            UpdateStatus.Available => Color.FromArgb(20, 110, 40),
            UpdateStatus.Failed => Color.FromArgb(180, 40, 40),
            _ => ForeColor,
        };
        _status.AutoEllipsis = true;
        _status.Text = result.Status == UpdateStatus.Available && !string.IsNullOrWhiteSpace(result.Notes)
            ? result.Message + Environment.NewLine + TruncateNotes(result.Notes!)
            : result.Message;
    }

    private static string TruncateNotes(string notes)
    {
        var single = notes.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 140 ? single : single[..139] + "…";
    }

    /// <summary>
    /// Three shapes, and the buttons have to say which one applies. A packaged build hands the
    /// job to Windows; an unpackaged build whose feed points at a hashed .zip replaces its own
    /// install folder; anything else can only put the installer in front of the user. One place
    /// for this, because SetBusy(false) used to re-enable the buttons by a cruder rule of its own
    /// and undo it — greying out "Install now" on exactly the zip-feed build that needs it.
    /// </summary>
    private void UpdateInstallButtons()
    {
        if (_storeManaged)
        {
            // Opening the Store is always available; there is no "install now" for it.
            _installLater.Enabled = true;
            return;
        }
        bool selfInstalls = AppVersion.IsPackaged || (_found is not null && CanReplaceItself(_found));
        _installNow.Enabled = _found is not null && selfInstalls;
        _installLater.Enabled = _found is not null && (AppVersion.IsPackaged || !selfInstalls);
    }

    /// <summary>Esc and Alt+F4 as well as the button: an install in progress must report back here.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        if (!e.Cancel) CommitState();
        base.OnFormClosing(e);
    }

    private void SetBusy(bool busy, string? message)
    {
        _busy = busy;
        _check.Enabled = !busy;
        // Closing mid-download would drop the result: the staged copy would be launched after
        // the dialog is gone, and nobody would close the wall for it.
        _close.Enabled = !busy;
        ControlBox = !busy;
        _feedUrl.Enabled = !busy;
        UseWaitCursor = busy;
        if (busy)
        {
            _installLater.Enabled = false;
            _installNow.Enabled = false;
            if (message is not null)
            {
                _status.ForeColor = ForeColor;
                _status.Text = message;
            }
        }
        else
        {
            UpdateInstallButtons();
        }
    }

    private Label Caption(string text, int x, int y) => new()
    {
        Text = text,
        AutoSize = true,
        Location = new Point(x, y + S(3)),
        ForeColor = Color.FromArgb(90, 90, 100),
    };

    private Label Value(string text, int x, int y, int width) => new()
    {
        Text = text,
        Bounds = new Rectangle(x, y, width, S(20)),
        AutoEllipsis = true,
    };

    private int S(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);
}
