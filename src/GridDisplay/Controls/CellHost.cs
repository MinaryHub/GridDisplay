using System.Text.Json;
using GridDisplay.Interop;
using GridDisplay.Models;
using GridDisplay.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GridDisplay.Controls;

/// <summary>
/// One grid cell. Holds either an embedded WebView2 (browser cells) or a reparented native
/// window (program cells).
///
/// Browser cells deliberately use WebView2 rather than reparenting an external browser: only an
/// embedded engine reports its current address, which is what makes "remember the URL and come
/// back to it after a restart" possible at all. It also keeps in-page fullscreen (F11) bounded
/// by the control, i.e. by the cell.
/// </summary>
public sealed partial class CellHost : Panel
{
    /// <summary>WebView2 rejects factors outside this range.</summary>
    private const double MinZoom = 0.25;
    private const double MaxZoom = 4.0;

    /// <summary>
    /// One keep-alive pulse, run in the page and in each of its frames. Two halves, because a
    /// session ends in two independent places:
    ///
    /// Synthetic activity events reset the page's own (client-side) idle timer. They go to
    /// <c>body</c> so they bubble on to <c>document</c> and <c>window</c> — idle detectors listen
    /// on all three. The pointer lands on a slightly different point every pulse: common idle
    /// libraries drop a mousemove whose coordinates did not change (browsers fire spurious ones),
    /// and with a fixed point every pulse after the first was being thrown away. Deliberately no
    /// mousedown/click: those would fire the page's own buttons.
    ///
    /// A credentialed no-store request stops the server-side session expiring. HEAD first,
    /// because it is cheap; a server that refuses HEAD (405, or an error page) never looked at the
    /// session, so the same address is asked again with a plain GET. Its outcome is kept in the
    /// page and handed back by the *next* pulse: a 401/419/440, or a redirect to a sign-in
    /// address, means the session is already gone and no amount of pinging will bring it back.
    /// </summary>
    private const string KeepAliveScript = """
        (function (events) {
          var prev = window.__gdKa || null;
          window.__gdKa = null;
          if (events) {
            var t = document.body || document.documentElement;
            if (t) {
              var n = window.__gdKaN = ((window.__gdKaN || 0) + 1) % 1000;
              var x = 2 + n % 7, y = 2 + (n * 3) % 5;
              var o = { bubbles: true, cancelable: true, view: window, clientX: x, clientY: y, screenX: x, screenY: y };
              try {
                if (window.PointerEvent)
                  t.dispatchEvent(new PointerEvent('pointermove', Object.assign({ pointerType: 'mouse', isPrimary: true }, o)));
              } catch (e) { }
              t.dispatchEvent(new MouseEvent('mousemove', o));
              t.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Shift', code: 'ShiftLeft', shiftKey: true }));
              t.dispatchEvent(new KeyboardEvent('keyup', { bubbles: true, key: 'Shift', code: 'ShiftLeft' }));
            }
          }
          if (/^https?:$/.test(location.protocol)) {
            var signIn = /log-?[io]n|sign-?[io]n|signon|sso|cas\/|auth|session|expire|timeout/i;
            // A page that is itself a sign-in or callback address says nothing about the session.
            var judge = !signIn.test(location.pathname);
            var note = function (r) {
              var dead = r.status === 401 || r.status === 419 || r.status === 440;
              if (!dead && r.redirected) {
                try {
                  var u = new URL(r.url);
                  dead = u.pathname !== location.pathname && signIn.test(u.pathname + u.search);
                } catch (e) { }
              }
              window.__gdKa = { s: r.status, d: judge && dead };
            };
            var g = { cache: 'no-store', credentials: 'include' };
            try {
              fetch(location.href, { method: 'HEAD', cache: g.cache, credentials: g.credentials })
                .then(function (r) { return r.ok ? note(r) : fetch(location.href, g).then(note); })
                .catch(function () { });
            } catch (e) { }
          }
          return prev && prev.d ? 'expired' : '';
        })
        """;

    /// <summary>A session found dead is reloaded at most this often, so a broken sign-in cannot loop.</summary>
    private static readonly TimeSpan ExpiredReloadSpacing = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The user counts as present at the keyboard for this long after their last real input.
    /// Inside that window a cell taking input gets no synthetic keys — they would land in what is
    /// being typed — and outside it the user has walked away, so the page needs them again.
    /// </summary>
    private static readonly TimeSpan PresentWindow = TimeSpan.FromSeconds(30);

    private readonly Label _placeholder;
    private readonly System.Windows.Forms.Timer _keepAlive = new();
    private DateTime _lastExpiredReloadUtc = DateTime.MinValue;
    /// <summary>Pulses in a row that found the session gone; one alone could be a hiccup.</summary>
    private int _expiredStreak;
    /// <summary>Alternates the trusted pointer between two neighbouring points.</summary>
    private int _keepAlivePoint;
    private WebView2? _web;
    private NativeAppHost? _native;
    private CancellationTokenSource? _cts;
    private bool _webReady;
    private bool _suspended;
    private int _fitReference;
    private double _appliedZoom;
    private bool _navigating;
    private bool _navUserInitiated;

    /// <summary>
    /// A page counts as a login page when it shows a password field. Crude, and deliberately so:
    /// it needs no per-site setup, and every intranet form login this was written for has one.
    /// </summary>
    private const string LoginPageProbe = "!!document.querySelector('input[type=password]')";

    /// <summary>Last page reached that was not a login page — where to go back to.</summary>
    private string _goodUrl = string.Empty;
    /// <summary>Set when the site sent the cell to a login page; cleared once it has gone back.</summary>
    private string? _returnTo;
    /// <summary>Origin of the sign-in page that armed <see cref="_returnTo"/>.</summary>
    private string _returnFrom = string.Empty;
    /// <summary>Where the next deferred reload should go instead of reloading (see FollowSignIn).</summary>
    private string? _reloadTo;

    /// <summary>Converted session cookies are given this long; Chromium caps expiry at 400 days.</summary>
    private static readonly TimeSpan SignedInLifetime = TimeSpan.FromDays(400);
    private readonly System.Windows.Forms.Timer _cookieTimer = new() { Interval = 5 * 60 * 1000 };
    private int _index;
    /// <summary>This cell is zoomed and receiving the user's keyboard and mouse.</summary>
    private bool _takingInput;
    /// <summary>
    /// Child frames of the current page. An intranet portal often keeps the system — and its
    /// idle timer — in an iframe or frameset, which the main frame's script cannot reach.
    /// </summary>
    private readonly List<CoreWebView2Frame> _frames = new();

    /// <summary>
    /// Still-image presentation. A grid of live dashboards spends CPU, GPU and memory redrawing
    /// pages nobody is reading closely, so a cell in the grid shows a captured frame and its page
    /// is put to sleep; it wakes only when zoomed, or every <see cref="StillRefreshMinutes"/> to
    /// take a fresh picture. <see cref="CellConfig.LiveInGrid"/> opts a cell out.
    /// </summary>
    private readonly PictureBox _still = new()
    {
        Dock = DockStyle.Fill,
        SizeMode = PictureBoxSizeMode.StretchImage,
        BackColor = Color.FromArgb(24, 24, 27),
        Visible = false,
    };
    private readonly System.Windows.Forms.Timer _stillTimer = new();
    /// <summary>The wall wants a still picture here (it is in the grid and not live).</summary>
    private bool _stillWanted;
    /// <summary>The page is hidden behind the picture right now.</summary>
    private bool _frozen;
    /// <summary>Bumped on every presentation change, so a capture that finishes late is dropped.</summary>
    private int _stillGen;
    private bool _firstLoadDone;
    private TaskCompletionSource<bool>? _loadWaiter;

    /// <summary>Minutes between fresh pictures of a still cell; 0 leaves the first one in place.</summary>
    public static int StillRefreshMinutes { get; set; } = 5;

    /// <summary>
    /// Recovery state for a dead render process. A wall runs for weeks, so a renderer will die
    /// eventually — out of memory, a driver reset, a page that faults. Backing off matters as
    /// much as retrying: a page that dies on load would otherwise reload forever, and a hundred
    /// crash-reload cycles a minute is worse than a cell that sits there saying what happened.
    /// </summary>
    /// <summary>
    /// This cell's own refresh clock, when it has one. Asked <see cref="RefreshAllowed"/> before
    /// it acts: reloading the cell somebody is reading, or typing into, would be rude.
    /// </summary>
    private readonly System.Windows.Forms.Timer _refreshTimer = new();

    /// <summary>Set by the wall. Null means "always fine".</summary>
    public Func<bool>? RefreshAllowed { get; set; }

    private readonly System.Windows.Forms.Timer _recoverTimer = new();
    private int _recoverAttempts;
    private DateTime _lastRecoverUtc = DateTime.MinValue;
    private bool _needsReload;
    private bool _rebuildOnRecover;

    private readonly System.Windows.Forms.Timer _netRetryTimer = new();
    private int _netRetryAttempts;
    private static readonly int[] NetRetryBackoffSeconds = { 5, 10, 20, 30, 60, 120 };

    /// <summary>True when this browser cell hit a navigation or process failure and has not recovered yet.</summary>
    public bool HasFault { get; private set; }

    /// <summary>True when this program cell's hosted window closed or exited unexpectedly.</summary>
    public bool IsProgramClosed { get; private set; }

    public CellHost(int index, CellConfig config)
    {
        _index = index;
        Config = config;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(24, 24, 27);
        BorderStyle = BorderStyle.None;
        TabStop = false;
        Cursor = Cursors.Default;

        _placeholder = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(140, 140, 150),
            BackColor = Color.FromArgb(24, 24, 27),
            Font = PlaceholderFont,
            Text = string.Empty,
        };
        Controls.Add(_placeholder);
        Controls.Add(_still);

        _stillTimer.Tick += (_, _) =>
        {
            // Normalize after the initial per-cell stagger delay.
            if (StillRefreshMinutes > 0)
            {
                int targetMs = (int)TimeSpan.FromMinutes(StillRefreshMinutes).TotalMilliseconds;
                if (_stillTimer.Interval != targetMs) _stillTimer.Interval = targetMs;
            }
            if (!_stillWanted || !Visible) return;
            if (RefreshAllowed is not null && !RefreshAllowed()) return;
            _ = RefreshStillAsync(reload: true, settleMs: 4000);
        };

        _keepAlive.Tick += (_, _) => PulseKeepAlive();
        _cookieTimer.Tick += (_, _) => _ = PersistSessionCookiesAsync();

        _refreshTimer.Tick += (_, _) =>
        {
            // Not now: leave the timer running and take the next slot instead of skipping a
            // whole period, so a cell watched for an hour still refreshes when it is let go.
            if (RefreshAllowed is not null && !RefreshAllowed()) return;
            Services.HealthMonitor.Event($"Cell {Index + 1} scheduled reload · {Describe()}");
            Reload();
        };

        _netRetryTimer.Tick += (_, _) =>
        {
            _netRetryTimer.Stop();
            if (_web is null || !_webReady || _takingInput) return;
            if (!Visible)
            {
                _needsReload = true;
                return;
            }
            Reload();
        };

        _recoverTimer.Tick += (_, _) =>
        {
            _recoverTimer.Stop();
            if (_rebuildOnRecover)
            {
                _rebuildOnRecover = false;
                _ = RebuildAfterCrashAsync();
                return;
            }
            if (_web is null || !_webReady) return;
            try
            {
                StatusText = string.Empty;
                if (!Visible)
                {
                    _needsReload = true;
                    return;
                }
                if (_stillWanted)
                {
                    _ = RefreshStillAsync(reload: true, settleMs: 4000);
                }
                else
                {
                    Wake();
                    _web.CoreWebView2.Reload();
                }
                Services.HealthMonitor.Event($"Cell {Index + 1} reloaded (attempt {_recoverAttempts})");
            }
            catch
            {
                StatusText = L.T("화면을 다시 불러오지 못했습니다.", "Could not reload the page.");
                _placeholder.BringToFront();
            }
        };
    }

    private async Task RebuildAfterCrashAsync()
    {
        if (IsDisposed || Config.Kind != CellKind.Browser) return;
        var config = Config;
        int attempts = _recoverAttempts;
        var lastUtc = _lastRecoverUtc;

        Release();
        Config = config;
        _recoverAttempts = attempts;
        _lastRecoverUtc = lastUtc;
        HasFault = true;

        _cts = new CancellationTokenSource();
        StatusText = L.T("브라우저를 다시 시작하는 중…", "Restarting browser…");
        _placeholder.BringToFront();
        await StartBrowserAsync(config, _cts.Token).ConfigureAwait(true);
        Services.HealthMonitor.Event($"Cell {Index + 1} browser rebuilt after crash (attempt {_recoverAttempts})");
    }

    /// <summary>
    /// Position in the grid. Reassigned when cells are dragged into a new order — the hosts are
    /// swapped rather than their content, so the number on an empty cell has to follow.
    /// </summary>
    public int Index
    {
        get => _index;
        set
        {
            if (_index == value) return;
            _index = value;
            if (Config.Kind == CellKind.Empty) StatusText = EmptyText;
        }
    }

    public CellConfig Config { get; private set; }

    private string EmptyText => $"{Index + 1}\n\n" + L.T(
        "＋ 이 칸에 화면 추가\n클릭하여 웹 주소나 프로그램을 넣을 수 있습니다",
        "＋ Add content to this cell\nClick to add a web address or a program");

    /// <summary>Raised when the hosted content changes something worth persisting (URL, zoom).</summary>
    public event Action<CellHost>? StateChanged;

    /// <summary>
    /// Raised when the page or window title changes. Kept apart from <see cref="StateChanged"/>
    /// because a title is shown, not saved: a page with a ticking clock or an unread counter in
    /// its title changes it every second, and routing that through the save debounce rewrote
    /// (and flushed to disk) the whole set once a second, all day.
    /// </summary>
    public event Action<CellHost>? TitleChanged;

    /// <summary>Completes when the program this cell last let go of has exited; see ApplyAsync.</summary>
    private Task _closingProgram = Task.CompletedTask;

    /// <summary>One font for every cell's placeholder: a Label does not dispose an assigned font, so a per-cell one leaked a GDI handle each time a grid was rebuilt.</summary>
    private static readonly Font PlaceholderFont = new("Segoe UI", 11f, FontStyle.Regular);

    /// <summary>Raised when the user zooms the page themselves, so the wall can say it was kept.</summary>
    public event Action<CellHost>? UserZoomed;

    public string StatusText
    {
        get => _placeholder.Text;
        private set
        {
            _placeholder.Text = value;
            _placeholder.Visible = !string.IsNullOrEmpty(value);
        }
    }

    public string LiveTitle { get; private set; } = string.Empty;

    public string HeaderText => string.IsNullOrWhiteSpace(LiveTitle) ? Config.DisplayName : LiveTitle;

    /// <summary>Tear down whatever is hosted and load <paramref name="config"/> instead.</summary>
    public async Task ApplyAsync(CellConfig config)
    {
        // Release first: it decides from Config whether to close the program being let go, and
        // that has to be the outgoing cell's choice. Clearing a cell passes a fresh config whose
        // CloseOnRelease defaults to true, which used to close a program set to be left running.
        Release();
        Config = config;

        // Restarting a cell by hand is the operator saying "try again"; the crash count from the
        // previous content should not count against the new one.
        _recoverTimer.Stop();
        _recoverAttempts = 0;
        _rebuildOnRecover = false;
        _netRetryTimer.Stop();
        _netRetryAttempts = 0;
        _refreshTimer.Stop();
        _needsReload = false;
        _reloadTo = null;
        HasFault = false;
        IsProgramClosed = false;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        switch (config.Kind)
        {
            case CellKind.Browser:
                StatusText = L.T("브라우저 준비 중…", "Preparing browser…");
                await StartBrowserAsync(config, ct).ConfigureAwait(true);
                break;

            case CellKind.Program:
                StatusText = L.T("프로그램 시작 중…", "Starting program…");
                // The previous program (this cell's, if it held one) may still be closing. A
                // single-instance app would hand this launch to that copy and exit, and the copy
                // would then be ended — leaving nothing to find.
                try { await _closingProgram.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(true); }
                catch { }
                if (ct.IsCancellationRequested) break;
                await StartProgramAsync(config, ct).ConfigureAwait(true);
                break;

            default:
                StatusText = EmptyText;
                break;
        }
    }

    /// <summary>
    /// Apply edited settings without tearing down a running browser or program when only
    /// lightweight options changed (title, zoom, keep-alive, refresh interval, cookies, etc.).
    /// Falls back to <see cref="ApplyAsync"/> whenever the host must be recreated.
    /// </summary>
    public async Task UpdateConfigAsync(CellConfig updated)
    {
        if (updated.Kind != Config.Kind || updated.Kind == CellKind.Empty)
        {
            await ApplyAsync(updated).ConfigureAwait(true);
            return;
        }

        if (updated.Kind == CellKind.Browser)
        {
            if (_web is null || !_webReady || _web.IsDisposed ||
                !string.Equals((Config.ProfileName ?? string.Empty).Trim(),
                               (updated.ProfileName ?? string.Empty).Trim(),
                               StringComparison.OrdinalIgnoreCase))
            {
                await ApplyAsync(updated).ConfigureAwait(true);
                return;
            }

            string prevStart = Config.StartUrl;
            bool zoomChanged = Config.FitToCell != updated.FitToCell
                || Math.Abs(Config.ZoomFactor - updated.ZoomFactor) > 0.0005
                || Math.Abs(Config.ZoomScale - updated.ZoomScale) > 0.0005;

            bool wasKeepAlive = Config.PreventLogout;
            Config = updated;
            SyncKeepAlive();
            SyncScriptDialogs();
            SyncRefreshTimer();
            // A still cell sleeps unless it keeps a session alive (see Freeze); follow the switch
            // both ways, or a page stays asleep with keep-alive on, or awake with it off.
            if (wasKeepAlive != Config.PreventLogout && _frozen)
            {
                if (Config.PreventLogout) ResumePage();
                else Freeze();
            }

            if (Config.KeepSignedIn)
            {
                if (!_cookieTimer.Enabled) _cookieTimer.Start();
                _ = PersistSessionCookiesAsync();
            }
            else
            {
                _cookieTimer.Stop();
            }

            if (!Config.ReturnAfterLogin) _returnTo = null;
            if (zoomChanged)
            {
                _appliedZoom = 0;
                ApplyZoom();
            }

            if (!SameAddress(prevStart, updated.StartUrl))
            {
                _goodUrl = NormalizeUrl(updated.StartUrl);
                _returnTo = null;
                if (_stillWanted)
                {
                    _firstLoadDone = false;
                    Wake();
                }
                Navigate(updated.StartUrl);
            }
            else if (zoomChanged && _stillWanted && Visible && _frozen)
            {
                _ = RefreshStillAsync(reload: false, settleMs: 600);
            }
            return;
        }

        if (updated.Kind == CellKind.Program)
        {
            bool sameLaunch = _native is { IsAttached: true }
                && string.Equals(Config.ExecutablePath, updated.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Config.Arguments, updated.Arguments, StringComparison.Ordinal)
                && string.Equals(Config.WorkingDirectory, updated.WorkingDirectory, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Config.WindowTitleMatch, updated.WindowTitleMatch, StringComparison.Ordinal)
                && Config.AttachToRunning == updated.AttachToRunning;

            if (sameLaunch)
            {
                Config = updated;
                return;
            }

            await ApplyAsync(updated).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Chromium switches for the shared browser process, and whether to keep asking it to trim.
    /// Static because that is what they are: every browser cell in this process ends up in one
    /// browser, and only the cell that creates it gets a say in how it starts. Set once from the
    /// settings before any cell comes up — see AppState.BrowserArguments.
    /// </summary>
    public static string BrowserArguments { get; set; } = string.Empty;

    public static bool TrimBrowserMemory { get; set; }

    private static Task<CoreWebView2Environment>? _sharedEnvTask;
    private static string _sharedEnvKey = string.Empty;

    /// <summary>Warm up the shared WebView2 environment in the background before cells start creating views.</summary>
    public static void PrewarmEnvironment() => _ = GetSharedEnvironmentAsync();

    private static Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        var dataDir = SetStore.WebViewDataDirectory;
        var args = BrowserArguments ?? string.Empty;
        var key = dataDir + "\n" + args;

        if (_sharedEnvTask is { } existing && _sharedEnvKey == key && !existing.IsFaulted && !existing.IsCanceled)
            return existing;

        _sharedEnvKey = key;
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = args,
        };
        var task = CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: dataDir, options: options);
        _sharedEnvTask = task;

        _ = task.ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled)
            {
                if (ReferenceEquals(_sharedEnvTask, task)) _sharedEnvTask = null;
                return;
            }
            try
            {
                var env = t.Result;
                env.BrowserProcessExited += (_, _) =>
                {
                    if (ReferenceEquals(_sharedEnvTask, task)) _sharedEnvTask = null;
                };
            }
            catch
            {
                if (ReferenceEquals(_sharedEnvTask, task)) _sharedEnvTask = null;
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return task;
    }

    private async Task StartBrowserAsync(CellConfig config, CancellationToken ct)
    {
        // Known to the sign-in gate before any cell can try: a stop recorded on this cell's copy
        // must hold back every cell of the account, whichever reaches its sign-in page first.
        if (config.AutoLogin is { } login) LoginGate.Track(login);
        var view = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(24, 24, 27),
        };
        _web = view;
        Controls.Add(view);
        view.BringToFront();
        if (_placeholder.Visible) _placeholder.BringToFront();

        try
        {
            var env = await GetSharedEnvironmentAsync().ConfigureAwait(true);
            if (ct.IsCancellationRequested || view.IsDisposed) return;

            var profile = config.ProfileName?.Trim();
            if (!string.IsNullOrEmpty(profile))
            {
                // Per-cell profiles let two cells stay signed in to the same site as different users.
                var controllerOptions = env.CreateCoreWebView2ControllerOptions();
                controllerOptions.ProfileName = profile;
                await view.EnsureCoreWebView2Async(env, controllerOptions).ConfigureAwait(true);
            }
            else
            {
                await view.EnsureCoreWebView2Async(env).ConfigureAwait(true);
            }

            // Deliberately NOT set to Low here. This asks the browser to release what a WebView
            // is holding, which is right for one nobody is looking at and wrong for one that is
            // on screen: a map streaming tiles has them dropped as fast as they arrive, and the
            // page never finishes loading. It is applied from SetSuspended instead, where the
            // cell really is hidden.
            ApplyMemoryTarget(suspended: false);
        }
        catch (Exception ex)
        {
            // Cleared or re-applied while starting: the exception belongs to a view that is
            // already gone, and its message must not land over the new content.
            if (ct.IsCancellationRequested) return;
            // The view was brought to the front before it started; the message has to beat it.
            _placeholder.BringToFront();
            StatusText = L.T("WebView2 런타임을 초기화하지 못했습니다.\n" +
                             "Microsoft Edge WebView2 Runtime을 설치하세요.",
                             "Could not initialize the WebView2 runtime.\n" +
                             "Install the Microsoft Edge WebView2 Runtime.") + "\n\n" + ex.Message;
            HasFault = true;
            TitleChanged?.Invoke(this);
            return;
        }

        if (ct.IsCancellationRequested || view.IsDisposed) return;

        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = true;
        core.Settings.IsSwipeNavigationEnabled = false;
        // Off only for a cell that signs in by itself; see SyncScriptDialogs.
        core.Settings.AreDefaultScriptDialogsEnabled = config.AutoLogin is null;
        core.ScriptDialogOpening += (_, e) => OnScriptDialog(e);

        // Popups stay inside the cell — nothing escapes the grid as a floating window.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!string.IsNullOrWhiteSpace(e.Uri) && !e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                core.Navigate(e.Uri);
        };

        // Never leave desktop notification prompts stuck open on an unattended wall.
        core.PermissionRequested += (_, e) =>
        {
            if (e.PermissionKind == CoreWebView2PermissionKind.Notifications)
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.Handled = true;
            }
        };

        core.SourceChanged += (_, _) =>
        {
            var source = core.Source;
            if (string.IsNullOrWhiteSpace(source) || source == "about:blank") return;
            // Records where the cell went; never touches the configured address.
            if (Config.LastUrl == source) return;
            Config.LastUrl = source;
            StateChanged?.Invoke(this);
        };

        core.DocumentTitleChanged += (_, _) =>
        {
            LiveTitle = core.DocumentTitle;
            TitleChanged?.Invoke(this);
        };

        core.ProcessFailed += (_, e) => OnProcessFailed(e.ProcessFailedKind);

        core.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            _frames.Add(frame);
            frame.Destroyed += (_, _) => _frames.Remove(frame);
        };

        view.ZoomFactorChanged += (_, _) => OnZoomFactorChanged();
        core.NavigationStarting += (_, e) =>
        {
            _navigating = true;
            _navUserInitiated = e.IsUserInitiated;
            // A replay belongs to the page it started on.
            _replayGen++;
            _navCount++;
        };
        core.NavigationCompleted += (_, e) =>
        {
            _navigating = false;
            _appliedZoom = 0;
            ApplyZoom();
            _loadWaiter?.TrySetResult(e.IsSuccess);

            if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;

            if (!e.IsSuccess)
            {
                HasFault = true;
                TitleChanged?.Invoke(this);
                if (!_firstLoadDone && !Visible) Freeze();
                if (!_takingInput && _netRetryAttempts < NetRetryBackoffSeconds.Length)
                {
                    int waitSec = NetRetryBackoffSeconds[_netRetryAttempts++];
                    _netRetryTimer.Stop();
                    _netRetryTimer.Interval = waitSec * 1000;
                    _netRetryTimer.Start();
                    Services.HealthMonitor.Event($"Cell {Index + 1} navigation failed ({e.WebErrorStatus}); retrying in {waitSec}s · {Describe()}");
                }
                return;
            }

            bool clearedFault = HasFault;
            HasFault = false;
            _netRetryAttempts = 0;
            _netRetryTimer.Stop();
            if (clearedFault) TitleChanged?.Invoke(this);

            if (!_firstLoadDone)
            {
                // The first picture can only be taken once there is a page to take it of.
                _firstLoadDone = true;
                // Also when hidden behind a zoom: RefreshStillAsync puts an unseen page to sleep.
                if (_stillWanted || !Visible) _ = RefreshStillAsync(reload: false, settleMs: 4000);
            }
            _ = CheckLoginAsync(_navUserInitiated);
            _ = PersistSessionCookiesAsync();
            OnPageLoaded();
        };

        core.WebMessageReceived += (_, e) => OnWebMessage(e);

        SyncRefreshTimer();

        _webReady = true;
        _appliedZoom = 0;
        ApplyZoom();
        SyncKeepAlive();
        if (config.KeepSignedIn) _cookieTimer.Start();
        if (_stillWanted) StartStillTimer();

        _goodUrl = NormalizeUrl(config.StartUrl);
        _returnTo = null;
        Navigate(config.StartUrl);
        StatusText = string.Empty;
    }

    private async Task StartProgramAsync(CellConfig config, CancellationToken ct)
    {
        var host = new NativeAppHost { Dock = DockStyle.Fill };
        _native = host;
        Controls.Add(host);
        host.BringToFront();
        if (_placeholder.Visible) _placeholder.BringToFront();
        host.ChildLost += _ =>
        {
            IsProgramClosed = true;
            StatusText = L.T("프로그램 창이 종료되었습니다.\n우클릭 → 다시 시작", "The program window has closed.\nRight-click → Restart cell");
            _placeholder.BringToFront();
            TitleChanged?.Invoke(this);
        };
        host.TitleChanged += title =>
        {
            LiveTitle = title;
            TitleChanged?.Invoke(this);
        };

        string? error;
        try
        {
            error = await host.AttachAsync(config, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (error is not null)
        {
            HasFault = true;
            StatusText = error;
            _placeholder.BringToFront();
            TitleChanged?.Invoke(this);
        }
        else
        {
            HasFault = false;
            IsProgramClosed = false;
            StatusText = string.Empty;
            LiveTitle = NativeMethods.GetWindowTitle(host.ChildHandle);
            TitleChanged?.Invoke(this);
        }
    }

    public void Navigate(string url)
    {
        if (_web is null || !_webReady) return;
        var target = NormalizeUrl(url);
        try { _web.CoreWebView2.Navigate(target); }
        catch { }
    }

    public static string NormalizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "about:blank";
        url = url.Trim();
        if (url.Contains("://", StringComparison.Ordinal)) return url;
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return url;
        if (File.Exists(url)) return new Uri(url).AbsoluteUri;
        return "https://" + url;
    }

    /// <summary>
    /// Width the "fit to cell" zoom is measured against — the width this cell takes when zoomed to
    /// the whole grid area. A cell holding a third of that width then renders the identical page
    /// layout at a third of the scale, and a zoomed cell lands on exactly 1.0, so zooming in and
    /// back out changes only the scale and never reflows the page.
    /// </summary>
    public void SetFitReference(int referenceWidth)
    {
        _fitReference = referenceWidth;
        ApplyZoom();
    }

    /// <summary>The bare fit-to-cell factor, or 0 while the cell has no size to measure yet.</summary>
    private double FitZoom()
    {
        int width = ClientSize.Width;
        if (_fitReference <= 0 || width <= 0) return 0;
        return (double)width / _fitReference;
    }

    private double TargetZoom()
    {
        if (!Config.FitToCell) return Math.Clamp(Config.ZoomFactor <= 0 ? 1.0 : Config.ZoomFactor, MinZoom, MaxZoom);
        double fit = FitZoom();
        double scale = Config.ZoomScale <= 0 ? 1.0 : Config.ZoomScale;
        return Math.Clamp((fit <= 0 ? 1.0 : fit) * scale, MinZoom, MaxZoom);
    }

    /// <summary>
    /// The page's zoom moved. Our own assignments land here too and are recognised by matching
    /// what was last applied; anything else is the user (Ctrl+wheel, Ctrl +/-), and is recorded
    /// so the next start comes up at the same size.
    ///
    /// Ignored mid-navigation: WebView2 treats a user zoom as belonging to the current page and
    /// puts the app's factor back when a new one loads, and that revert must not be mistaken for
    /// the user zooming back out. NavigationCompleted then re-asserts the recorded zoom.
    /// </summary>
    private void OnZoomFactorChanged()
    {
        if (_web is null || !_webReady || _navigating) return;
        double actual;
        try { actual = _web.ZoomFactor; } catch { return; }
        if (Math.Abs(actual - _appliedZoom) < 0.0005) return;

        if (Config.FitToCell)
        {
            double fit = FitZoom();
            if (fit <= 0) return;
            Config.ZoomScale = Math.Clamp(actual / fit, MinZoom, MaxZoom);
        }
        else
        {
            Config.ZoomFactor = Math.Clamp(actual, MinZoom, MaxZoom);
        }

        // Re-assigned so the factor is the app's own and outlives the page it was made on.
        _appliedZoom = 0;
        BeginInvoke(ApplyZoom);
        StateChanged?.Invoke(this);
        UserZoomed?.Invoke(this);
    }

    /// <summary>Whether the user has zoomed this cell away from where its settings put it.</summary>
    public bool HasUserZoom => Config.Kind == CellKind.Browser && Config.FitToCell
                               && Math.Abs(Config.ZoomScale - 1.0) > 0.001;

    /// <summary>Drop the user's zoom and go back to the plain fit.</summary>
    public void ResetZoom()
    {
        Config.ZoomScale = 1.0;
        _appliedZoom = 0;
        ApplyZoom();
        if (_stillWanted && _webReady && Visible && _frozen)
            _ = RefreshStillAsync(reload: false, settleMs: 600);
        StateChanged?.Invoke(this);
    }

    private void ApplyZoom()
    {
        if (_web is null || !_webReady) return;
        double target = TargetZoom();
        // Assigning ZoomFactor relays out the page, and every resize step calls in here, so push
        // only real changes. 0 is the "nothing applied yet" sentinel — no valid factor reaches it.
        if (Math.Abs(target - _appliedZoom) < 0.0005) return;
        _appliedZoom = target;
        try { _web.ZoomFactor = target; } catch { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyZoom();
    }

    /// <summary>
    /// Marks the one cell the user is working in. Keep-alive keeps running everywhere — it used
    /// to stop on every cell as soon as any cell was zoomed, and since zooming *is* input mode, a
    /// wall left showing one cell full screen let every session on it expire. Only the cell being
    /// worked in holds back its synthetic keys, and only while the user is actually at the
    /// keyboard; see <see cref="PresentWindow"/>.
    /// </summary>
    public void SetTakingInput(bool taking)
    {
        _takingInput = taking;
        // A recording lasts exactly as long as the cell has the user's input.
        if (taking) return;
        EndViewRecording();
        EndLoginRecording();
    }

    /// <summary>
    /// A main document finished loading: put back what the page itself forgets — the sign-in
    /// first, the layout of whatever page that lands on after.
    /// </summary>
    private void OnPageLoaded()
    {
        LoginOnPageLoaded();
        ViewOnPageLoaded();
    }

    /// <summary>A suspended page runs again; finish what its sleep cut short.</summary>
    private void OnPageResumed()
    {
        LoginOnPageResumed();
        ViewOnPageResumed();
    }

    /// <summary>
    /// For a still picture: wait until the page is in its final shape — signed in, back on the page
    /// it was sent away from, its layout put back — within reason.
    /// </summary>
    private async Task WaitForPageWorkAsync()
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < until)
        {
            var pending = new[] { _autoLoginTask, _replayTask }.OfType<Task>().Where(t => !t.IsCompleted).ToArray();
            if (pending.Length == 0)
            {
                if (!_navigating && !_loginInFlight) return;
                await Task.Delay(250).ConfigureAwait(true);
                continue;
            }
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(500)).ConfigureAwait(true);
        }
    }

    /// <summary>Messages from the page's recorders. Only listened to while one is recording.</summary>
    private void OnWebMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_recordingView && !_recordingLogin) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("gd", out var kind)) return;
            // The origin comes from the browser's own record of the sender, never from the message.
            switch (kind.GetString())
            {
                case "view-step": OnViewStepMessage(root, e.Source); break;
                case "login": OnLoginMessage(root, e.Source); break;
            }
        }
        catch { }
    }

    private static string MessageString(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : string.Empty;

    private static bool MessageBool(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> MessageList(JsonElement o, string name)
    {
        var list = new List<string>();
        if (o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= 600 } s) list.Add(s);
        return list;
    }

    private void SyncKeepAlive()
    {
        bool on = _webReady && _web is not null
                  && Config.Kind == CellKind.Browser && Config.PreventLogout;
        if (!on)
        {
            _keepAlive.Stop();
            return;
        }

        int interval = Math.Clamp(Config.KeepAliveSeconds <= 0 ? 60 : Config.KeepAliveSeconds, 10, 3600) * 1000;
        if (_keepAlive.Interval != interval) _keepAlive.Interval = interval;
        if (!_keepAlive.Enabled) _keepAlive.Start();
    }

    private void PulseKeepAlive()
    {
        if (_web is null || !_webReady) return;
        var web = _web;
        // A keep-alive cell is never put to sleep on purpose, but one that was asleep when the
        // option was switched on stays asleep until something wakes it — and a sleeping page
        // runs no script, so every pulse used to be dropped right here. Wake it, unseen.
        if (_suspended)
        {
            if (!Config.PreventLogout) return;
            ResumePage();
        }

        // The request never collides with typing; the synthetic input might.
        bool events = !_takingInput || NativeMethods.IdleTime() >= PresentWindow;
        var script = KeepAliveScript + (events ? "(true);" : "(false);");

        _ = PulseMainFrameAsync(web, script);
        if (events) TrustedPointerMove(web);

        foreach (var frame in _frames.ToArray())
        {
            try { _ = frame.ExecuteScriptAsync(script); }
            catch { _frames.Remove(frame); }
        }
    }

    private async Task PulseMainFrameAsync(WebView2 web, string script)
    {
        string result;
        try { result = await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true); }
        catch { return; }
        if (web != _web) return;
        if (result != "\"expired\"")
        {
            _expiredStreak = 0;
            return;
        }
        if (++_expiredStreak < 2) return;
        _expiredStreak = 0;
        OnSessionExpired();
    }

    /// <summary>
    /// The last keep-alive request came back as "not signed in". Pinging an expired session only
    /// keeps a stale page on the wall looking live, so the cell is reloaded instead: the site then
    /// shows its sign-in page (honest), signs straight back in (single sign-on, or
    /// <see cref="CellConfig.KeepSignedIn"/>), and <see cref="CellConfig.ReturnAfterLogin"/>
    /// brings the cell back to where it was.
    /// </summary>
    private void OnSessionExpired()
    {
        // Somebody at the keyboard in this cell sees it for themselves; a reload under their
        // hands would be worse than the expiry.
        if (_takingInput && NativeMethods.IdleTime() < PresentWindow) return;
        if (DateTime.UtcNow - _lastExpiredReloadUtc < ExpiredReloadSpacing) return;
        _lastExpiredReloadUtc = DateTime.UtcNow;
        Services.HealthMonitor.Event($"Cell {Index + 1} session expired (keep-alive request answered as signed out) · reloading · {Describe()}");
        if (_frozen && !Visible)
        {
            // Asleep behind a zoom; Reload would leave it. Reload when it is back in view.
            _needsReload = true;
            return;
        }
        Reload();
    }

    /// <summary>
    /// Move the browser's pointer by a pixel through the DevTools input domain. Unlike the script
    /// events this one is trusted (<c>isTrusted</c> is true), so it also satisfies idle detectors
    /// that ignore synthetic events, and it is delivered to whichever frame is under the point —
    /// nested frames included, which no script call reaches. The point is near the bottom-right
    /// corner: the left and top are where side menus and headers sit, and some expand on hover.
    /// </summary>
    private void TrustedPointerMove(WebView2 web)
    {
        try
        {
            double scale = DeviceDpi / 96.0 * Math.Max(0.25, web.ZoomFactor);
            int w = (int)(web.ClientSize.Width / scale), h = (int)(web.ClientSize.Height / scale);
            if (w < 80 || h < 80) return;
            _keepAlivePoint ^= 1;
            var args = $"{{\"type\":\"mouseMoved\",\"x\":{w - 24 - _keepAlivePoint},\"y\":{h - 24 - _keepAlivePoint},\"button\":\"none\"}}";
            _ = web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", args);
        }
        catch { }
    }

    /// <summary>
    /// Bring the cell back after its render process died or stopped answering.
    ///
    /// Only the render process is recovered here. When the *browser* process goes the WebView2
    /// object is gone with it and reloading cannot help — that needs the cell rebuilt, which is
    /// the caller's business, so it is reported and left alone.
    /// </summary>
    private void OnProcessFailed(CoreWebView2ProcessFailedKind kind)
    {
        bool renderer = kind is CoreWebView2ProcessFailedKind.RenderProcessExited
                             or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive;

        // Logged before anything else: a cell that recovers leaves no trace on screen, so
        // without this line "it died twice last night" is unanswerable.
        Services.HealthMonitor.Event(
            $"Cell {Index + 1} process exited ({kind}) · {Describe()}");

        // GPU, utility and iframe-renderer processes are restarted by WebView2 on its own and
        // the page carries on. They used to fall through to the fatal branch below — and since
        // every cell shares one browser, a single GPU driver reset covered *every* cell with an
        // error that nothing ever cleared, over pages that were working fine.
        if (!renderer && kind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;

        HasFault = true;
        TitleChanged?.Invoke(this);

        if (!renderer)
        {
            _sharedEnvTask = null;
            _rebuildOnRecover = true;
        }

        // A crash that arrives long after the last one is a fresh incident, not a loop.
        if (DateTime.UtcNow - _lastRecoverUtc > TimeSpan.FromMinutes(10)) _recoverAttempts = 0;
        _lastRecoverUtc = DateTime.UtcNow;
        _recoverAttempts++;

        const int maxAttempts = 5;
        if (_recoverAttempts > maxAttempts)
        {
            _rebuildOnRecover = false;
            StatusText = L.T($"화면을 되살리지 못했습니다 ({kind}). 셀 다시 시작을 눌러 주세요.",
                $"Could not recover the page ({kind}). Choose Restart cell.");
            _placeholder.BringToFront();
            return;
        }

        // 5s, 10s, 20s, 40s, 80s — long enough that a page failing on load cannot spin.
        int delay = 5000 * (int)Math.Pow(2, _recoverAttempts - 1);
        StatusText = L.T($"화면이 종료되어 {delay / 1000}초 뒤 다시 불러옵니다… ({_recoverAttempts}/{maxAttempts})",
            $"The page stopped. Reloading in {delay / 1000}s… ({_recoverAttempts}/{maxAttempts})");
        _placeholder.BringToFront();

        _recoverTimer.Stop();
        _recoverTimer.Interval = delay;
        _recoverTimer.Start();
    }

    /// <summary>
    /// Bring the cell back to where it was after the site sent it through a login page.
    ///
    /// Only a login page the cell was *sent* to arms the return — a redirect from the server, a
    /// page script, a reload of an expired session. One the user clicked through to is theirs,
    /// and yanking them back from it would be wrong. The return fires once per interruption, so a
    /// login that keeps failing costs a login screen, never a loop.
    /// </summary>
    private async Task CheckLoginAsync(bool userInitiated)
    {
        if (_web is null || !_webReady || !Config.ReturnAfterLogin) return;
        var web = _web;

        bool loginPage = await IsLoginPageAsync(web).ConfigureAwait(true);
        // A page that builds its form from script may not have it yet; look once more.
        if (!loginPage && _returnTo is null)
        {
            await Task.Delay(1500).ConfigureAwait(true);
            loginPage = await IsLoginPageAsync(web).ConfigureAwait(true);
        }
        if (web != _web || !_webReady || _navigating) return;

        string url;
        try { url = web.CoreWebView2.Source; } catch { return; }

        if (loginPage)
        {
            if (_returnTo is null && !userInitiated && !SameAddress(_goodUrl, url))
            {
                _returnTo = _goodUrl;
                _returnFrom = OriginOf(url);
                Services.HealthMonitor.Event($"Cell {Index + 1} sent to a sign-in page · will return after sign-in");
            }
            return;
        }

        if (_returnTo is { } target)
        {
            _returnTo = null;
            // Past the sign-in page, by hand or by itself: cells of the same profile can follow.
            SignedIn?.Invoke(this, _returnFrom);
            if (!SameAddress(target, url))
            {
                Services.HealthMonitor.Event($"Cell {Index + 1} signed in · returning to the original page");
                Navigate(target);
                return;
            }
        }
        _goodUrl = url;
    }

    private static async Task<bool> IsLoginPageAsync(WebView2 web)
    {
        try { return await web.CoreWebView2.ExecuteScriptAsync(LoginPageProbe).ConfigureAwait(true) == "true"; }
        catch { return false; }
    }

    private static bool SameAddress(string a, string b) =>
        string.Equals(NormalizeUrl(a).TrimEnd('/'), NormalizeUrl(b).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Give the profile's session cookies an expiry so they are written to disk and outlive the
    /// browser. Intranet logins are nearly always session cookies, which is the whole reason a
    /// restart lands every cell on a login screen. A converted cookie is no longer a session one,
    /// so each is touched once; one the server re-issues comes back as a session cookie and is
    /// simply converted again. Logging out still works — the server deletes the cookie outright.
    /// </summary>
    private async Task PersistSessionCookiesAsync()
    {
        if (_web is null || !_webReady || !Config.KeepSignedIn) return;
        try
        {
            var manager = _web.CoreWebView2.CookieManager;
            var cookies = await manager.GetCookiesAsync(null).ConfigureAwait(true);
            if (_web is null || !_webReady) return;
            var until = DateTime.UtcNow.AddDays(399);
            foreach (var cookie in cookies)
            {
                if (!cookie.IsSession) continue;
                cookie.Expires = until;
                manager.AddOrUpdateCookie(cookie);
            }
        }
        catch
        {
            // The cell may have been released underneath; the next pass tries again.
        }
    }

    /// <summary>Start or stop this cell's own refresh clock to match its configuration.</summary>
    private void SyncRefreshTimer()
    {
        _refreshTimer.Stop();
        int minutes = Config.Kind == CellKind.Browser ? Config.RefreshMinutes : 0;
        if (minutes <= 0) return;
        _refreshTimer.Interval = (int)TimeSpan.FromMinutes(minutes).TotalMilliseconds;
        _refreshTimer.Start();
    }

    /// <summary>What this cell is showing, short enough for a log line.</summary>
    private string Describe()
    {
        var url = Config.Url ?? string.Empty;
        if (url.Length > 120) url = url[..120] + "…";
        var title = string.IsNullOrWhiteSpace(Config.Title) ? string.Empty : $"'{Config.Title}' ";
        return title + url;
    }

    /// <summary>Reload — or go where another cell's sign-in said this one should be (FollowSignIn).</summary>
    private void ReloadPage(WebView2 web)
    {
        var to = _reloadTo;
        _reloadTo = null;
        if (to is null) web.CoreWebView2.Reload();
        else web.CoreWebView2.Navigate(NormalizeUrl(to));
    }

    public void Reload()
    {
        // Asleep behind a zoom: leave it. It is refreshed when it is back in view.
        if (_frozen && !Visible) return;
        // A still cell reloads behind its picture and then takes a new one.
        if (_stillWanted && _webReady)
        {
            _ = RefreshStillAsync(reload: true, settleMs: 4000);
            return;
        }
        if (_web is not null && _webReady)
        {
            try { _web.CoreWebView2.Reload(); } catch { }
        }
    }

    /// <summary>
    /// Live or still, as the wall decides: live when zoomed or when the cell is set to stay live,
    /// still otherwise. Only browser cells take part — another process's window cannot be put
    /// to sleep from here, so program cells are always live.
    /// </summary>
    public void SetLive(bool live)
    {
        if (Config.Kind != CellKind.Browser) return;
        if (live)
        {
            if (!_stillWanted && !_frozen && !_needsReload) return;
            _stillWanted = false;
            _stillGen++;
            _stillTimer.Stop();
            Thaw();
            if (_needsReload && _web is not null && _webReady)
            {
                _needsReload = false;
                try { ReloadPage(_web); } catch { }
            }
            return;
        }

        if (_needsReload)
        {
            _needsReload = false;
            _stillWanted = true;
            StartStillTimer();
            _ = RefreshStillAsync(reload: true, settleMs: 4000);
            return;
        }

        // Relayout calls in here on every resize step; once pictured there is nothing to do. A
        // cell put to sleep behind a zoom before it was ever pictured still needs its picture,
        // and so does one whose page was left awake behind its picture by a cut-short refresh.
        if (_stillWanted && _frozen && _still.Image is not null && (_web is null || !_web.Visible)) return;
        _stillWanted = true;
        StartStillTimer();
        // Coming back from a zoom: the page has to settle at its new size and zoom before the
        // picture is taken. Before the first load there is nothing to take; that waits for it.
        if (_firstLoadDone) _ = RefreshStillAsync(reload: false, settleMs: 800 + Math.Min(_index, 10) * 100);
    }

    /// <summary>
    /// Another cell is zoomed and this one is out of sight: sleep, whatever the grid setting.
    /// Nothing here is on screen, so even a live-in-grid cell has no reason to run. No picture
    /// is taken — a hidden page paints nothing — and the grid takes one on the way back if needed.
    /// </summary>
    public void SetHidden()
    {
        if (Config.Kind != CellKind.Browser || _web is null || !_webReady) return;
        _stillGen++;
        // Unconditionally: _frozen means "the picture is on top", not "the page is asleep". A
        // still refresh wakes the page *behind* its picture, so a zoom that lands during the
        // settle found _frozen set, skipped this, and the refresh then bailed on the bumped
        // generation — leaving the page running unseen. Freeze is cheap to repeat.
        Freeze();
    }

    /// <summary>Apply a changed <see cref="StillRefreshMinutes"/> to this cell's timer right away.</summary>
    public void SyncStillTimer()
    {
        _stillTimer.Stop();
        if (_stillWanted && _webReady) StartStillTimer();
    }

    private void StartStillTimer()
    {
        if (StillRefreshMinutes <= 0 || _stillTimer.Enabled) return;
        int baseMs = (int)TimeSpan.FromMinutes(StillRefreshMinutes).TotalMilliseconds;
        int staggerMs = (_index % 12) * 3500;
        _stillTimer.Interval = baseMs + staggerMs;
        _stillTimer.Start();
    }

    /// <summary>Whether this cell is showing a picture rather than the running page.</summary>
    public bool IsStill => _frozen;

    /// <summary>
    /// Wake the page behind the current picture, optionally reload it, let it settle, take a new
    /// picture and put the page back to sleep. If the capture fails the page is left running —
    /// a live cell is better than a blank one.
    /// </summary>
    private async Task RefreshStillAsync(bool reload, int settleMs)
    {
        if (_web is null || !_webReady) return;
        int gen = ++_stillGen;
        var web = _web;

        // Out of sight (another cell is zoomed): waking it would only run a page nobody sees.
        if (!Visible)
        {
            if (!_frozen) Freeze();
            return;
        }

        // The page has to be on screen to paint; the old picture stays over it meanwhile.
        if (_still.Image is not null)
        {
            _still.Visible = true;
            _still.BringToFront();
            if (_placeholder.Visible) _placeholder.BringToFront();
        }
        Wake();

        try
        {
            bool loadOk = true;
            if (reload)
            {
                _loadWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try { ReloadPage(web); }
                catch
                {
                    _loadWaiter = null;
                    FinishFailedStillCapture(gen, web);
                    return;
                }
                var finished = await Task.WhenAny(_loadWaiter.Task, Task.Delay(30000)).ConfigureAwait(true);
                loadOk = finished == _loadWaiter.Task && _loadWaiter.Task.Result;
            }
            if (!loadOk && _still.Image is not null)
            {
                FinishFailedStillCapture(gen, web);
                return;
            }
            // The picture should show the page signed in and in the shape it was left in, not the
            // sign-in form or the shape it loads in.
            await WaitForPageWorkAsync().ConfigureAwait(true);
            await Task.Delay(settleMs).ConfigureAwait(true);
            if (gen != _stillGen || !_stillWanted || web != _web) return;
            // Hidden while it settled: a hidden page paints nothing, and a blank picture would
            // stay up until the next refresh. Back to sleep; the grid pictures it on return.
            if (!Visible)
            {
                Freeze();
                return;
            }

            using var stream = new MemoryStream();
            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream)
                .ConfigureAwait(true);
            if (gen != _stillGen || !_stillWanted || web != _web) return;

            var bytes = stream.ToArray();
            var targetSize = ClientSize;
            var frame = await Task.Run(() => DecodePreviewBitmap(bytes, targetSize)).ConfigureAwait(true);
            if (gen != _stillGen || !_stillWanted || web != _web)
            {
                frame.Dispose();
                return;
            }

            var old = _still.Image;
            _still.Image = frame;
            old?.Dispose();
            Freeze();
        }
        catch
        {
            FinishFailedStillCapture(gen, web);
        }
    }

    private static Bitmap DecodePreviewBitmap(byte[] jpegBytes, Size targetSize)
    {
        using var ms = new MemoryStream(jpegBytes, writable: false);
        using var decoded = Image.FromStream(ms);

        int w = decoded.Width, h = decoded.Height;
        // Downscale to the cell size (never upscale) so GDI+ paints 1:1 on the UI thread.
        if (targetSize.Width > 0 && targetSize.Height > 0 && (w > targetSize.Width || h > targetSize.Height))
        {
            double scale = Math.Min((double)targetSize.Width / w, (double)targetSize.Height / h);
            w = Math.Max(1, (int)Math.Round(w * scale));
            h = Math.Max(1, (int)Math.Round(h * scale));
        }

        var bitmap = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        g.InterpolationMode = w < decoded.Width || h < decoded.Height
            ? System.Drawing.Drawing2D.InterpolationMode.Bilinear
            : System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        g.DrawImage(decoded, new Rectangle(0, 0, w, h));
        return bitmap;
    }

    private void FinishFailedStillCapture(int gen, WebView2 web)
    {
        if (gen != _stillGen || web != _web) return;
        // Keep the last valid snapshot and put the page back to sleep instead of running invisibly
        // behind _still; if there is no snapshot yet, leave the live page visible rather than blank.
        if (_still.Image is not null && _stillWanted) Freeze();
        else Thaw();
    }

    private void Freeze()
    {
        if (_web is null) return;
        _still.Visible = true;
        _still.BringToFront();
        if (_placeholder.Visible) _placeholder.BringToFront();
        _web.Visible = false;
        _frozen = true;

        // A keep-alive cell must keep running — its timer is what holds the session — so it is
        // only hidden, which already stops it painting. Everything else sleeps outright.
        if (Config.PreventLogout || _suspended) return;
        try
        {
            _suspended = true;
            _ = _web.CoreWebView2.TrySuspendAsync();
            ApplyMemoryTarget(suspended: true);
        }
        catch { }
    }

    /// <summary>Bring the page back and show it, live.</summary>
    private void Thaw()
    {
        Wake();
        _frozen = false;
        _still.Visible = false;
        if (_web is not null) _web.BringToFront();
        if (_placeholder.Visible) _placeholder.BringToFront();
    }

    private void Wake()
    {
        if (_web is null) return;
        _web.Visible = true;
        ResumePage();
    }

    /// <summary>Let a suspended page run again without changing whether it is shown.</summary>
    private void ResumePage()
    {
        if (_web is null || !_suspended) return;
        _suspended = false;
        try
        {
            _web.CoreWebView2.Resume();
            ApplyMemoryTarget(suspended: false);
        }
        catch { }
        OnPageResumed();
    }

    /// <summary>Hand keyboard focus to the hosted content so typing reaches the app.</summary>
    public void FocusContent()
    {
        if (_web is not null && _webReady)
        {
            try { _web.Focus(); } catch { }
            return;
        }
        _native?.FocusChild();
    }

    /// <summary>
    /// Free the browser's memory while the cell is off-screen. Optional because resuming costs
    /// a visible beat, which is the wrong trade for a wall that is switched between constantly.
    /// </summary>
    /// <summary>
    /// Tell the browser how hard to trim this cell. Low belongs to a hidden cell only — see the
    /// note where the WebView is created.
    /// </summary>
    private void ApplyMemoryTarget(bool suspended)
    {
        if (_web is null) return;
        try
        {
            _web.CoreWebView2.MemoryUsageTargetLevel = TrimBrowserMemory && suspended
                ? CoreWebView2MemoryUsageTargetLevel.Low
                : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch
        {
            // Older runtime: the browser-wide switches still apply.
        }
    }

    public void SetSuspended(bool suspend)
    {
        // A cell asked to stay signed in must stay running — suspending it is exactly the idleness
        // the keep-alive exists to prevent.
        if (suspend && Config.PreventLogout) return;
        // A still cell manages its own sleep; resuming it here would leave it running unseen.
        if (_stillWanted) return;
        if (_web is null || !_webReady || suspend == _suspended) return;
        _suspended = suspend;
        try
        {
            if (suspend) _ = _web.CoreWebView2.TrySuspendAsync();
            else _web.CoreWebView2.Resume();
            ApplyMemoryTarget(suspend);
        }
        catch { }
        if (!suspend) OnPageResumed();
    }

    /// <summary>
    /// Stop everything for a cell hidden under a merged one. Its <see cref="Config"/> is left as
    /// it is — the set still holds it, and splitting the merge starts it again with
    /// <see cref="ApplyAsync"/> — so only the running content and the timers that would wake it go.
    /// </summary>
    public void Park()
    {
        Release();
        _recoverTimer.Stop();
        _netRetryTimer.Stop();
        _refreshTimer.Stop();
    }

    public void Release()
    {
        _keepAlive.Stop();
        _cookieTimer.Stop();
        _netRetryTimer.Stop();
        _netRetryAttempts = 0;
        _rebuildOnRecover = false;
        HasFault = false;
        IsProgramClosed = false;
        _frames.Clear();
        _returnTo = null;
        _needsReload = false;
        _reloadTo = null;
        ResetViewMemory();
        ResetLoginState();
        _stillTimer.Stop();
        _stillGen++;
        // _stillWanted is the wall's wish, not the content's state, so it outlives a restart of
        // the cell: the new page is pictured once it has loaded.
        _frozen = false;
        _firstLoadDone = false;
        _loadWaiter?.TrySetResult(false);
        _loadWaiter = null;
        _still.Visible = false;
        _still.Image?.Dispose();
        _still.Image = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _webReady = false;
        _suspended = false;
        _appliedZoom = 0;
        _navigating = false;
        LiveTitle = string.Empty;

        if (_native is not null)
        {
            _closingProgram = _native.Release(Config.CloseOnRelease);
            Controls.Remove(_native);
            _native.Dispose();
            _native = null;
        }

        if (_web is not null)
        {
            Controls.Remove(_web);
            _web.Dispose();
            _web = null;
        }

        StatusText = string.Empty;
        _placeholder.BringToFront();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Release();
            _keepAlive.Dispose();
            _cookieTimer.Dispose();
            _stillTimer.Dispose();
            _recoverTimer.Dispose();
            _netRetryTimer.Dispose();
            _refreshTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
