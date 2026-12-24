using GridDisplay.Controls;
using GridDisplay.Interop;
using GridDisplay.Models;
using GridDisplay.Services;
using Microsoft.Web.WebView2.Core;

namespace GridDisplay.Forms;

/// <summary>
/// The display wall itself.
///
/// Two interaction states:
///   view mode  — the grid owns the mouse. Clicking a cell zooms it to the whole monitor.
///                Hosted apps never see these clicks.
///   input mode — entered by zooming a cell. The mouse hook stands down and every keystroke
///                except Esc goes to the app; Esc leaves input mode and the zoom together.
///
/// Both states are enforced with low-level hooks rather than overlay windows, because the cells
/// host windows owned by other processes that would otherwise consume the input first.
/// </summary>
public sealed class MainForm : Form
{
    private static readonly Color BackgroundColor = Color.FromArgb(14, 14, 16);
    private static readonly Color AccentColor = Color.FromArgb(70, 160, 255);

    private readonly SetStore _store = new();
    private readonly InputHook _hook = new();
    private readonly List<CellHost> _cells = new();
    private readonly UpdateService _updates;

    private readonly Label _banner = new();
    private readonly System.Windows.Forms.Timer _bannerTimer = new();
    private readonly System.Windows.Forms.Timer _updateTimer = new();
    private readonly System.Windows.Forms.Timer _maintenanceTimer = new();
    private DateTime _lastHealthUtc = DateTime.UtcNow;
    private DateTime _lastRecycleUtc = DateTime.UtcNow;
    private bool _recycling;
    private int _recycleNext;
    private GridPreset? _recycleSet;
    private readonly ContextMenuStrip _menu = new();

    /// <summary>
    /// Kept as fields because their caption, check state or visibility depend on the cell or
    /// grid state when the menu opens.
    /// </summary>
    private ToolStripMenuItem _settingsItem = null!;
    private ToolStripMenuItem _reloadItem = null!;
    private ToolStripMenuItem _reloadAllItem = null!;
    private ToolStripMenuItem _copyItem = null!;
    private ToolStripMenuItem _pasteItem = null!;
    private ToolStripMenuItem _adoptUrlItem = null!;
    /// <summary>Shown only on a cell the user has zoomed with Ctrl+wheel.</summary>
    private ToolStripMenuItem _resetZoomItem = null!;
    private ToolStripMenuItem _restartItem = null!;
    /// <summary>Promoted to the top level when a range is selected.</summary>
    private ToolStripMenuItem _mergeItem = null!;
    /// <summary>Always inside "Edit grid", enabled with a range selected — its caption explains how.</summary>
    private ToolStripMenuItem _mergeSubItem = null!;
    /// <summary>Shown only on a merged cell.</summary>
    private ToolStripMenuItem _unmergeItem = null!;
    private ToolStripMenuItem _resetWeightsItem = null!;
    private ToolStripMenuItem _fullScreenItem = null!;
    private ToolStripMenuItem _clearItem = null!;

    private CellConfig? _copiedCell;

    private GridPreset _preset = null!;
    private CancellationTokenSource? _applyCts;

    // Written on the UI thread, read by the hook thread (and the reverse for the drag/hover
    // fields). All are int- or bool-sized, so volatile is enough to keep the two views in step —
    // see InputHook for why the callback runs on a thread of its own.
    private volatile int _zoomed = -1;
    private volatile int _selected;
    private volatile int _hover = -1;
    /// <summary>
    /// A spreadsheet-style range selection is up. The block itself lives in <see cref="_range"/>,
    /// which only the UI thread touches; the hook needs no more than this, to give Esc to it.
    /// </summary>
    private volatile bool _rangeActive;
    private volatile int _dragFrom = -1;
    private volatile int _dragOver = -1;
    private volatile bool _interactive;
    private volatile bool _closing;
    /// <summary>Bumped when the grid or mode changes, so the hook thread drops stale press/drag state.</summary>
    private volatile int _pointerEpoch;

    /// <summary>
    /// The window handle, cached for the hook thread. <c>Control.Handle</c> is a Control member
    /// and must not be touched from there — and going fullscreen changes FormBorderStyle, which
    /// makes WinForms destroy and recreate the handle underneath. Reading it off-thread across
    /// that recreation threw, the hook swallowed the exception, and every key stopped working
    /// the moment a cell was zoomed.
    /// </summary>
    private volatile IntPtr _formHandle;

    /// <summary>The cell menu is up. Set on the UI thread, read by the hook.</summary>
    private volatile bool _menuOpen;

    // Touched only by the hook thread, in press -> move -> release order.
    private int _hookPointerEpoch;
    private bool _swallowRelease;
    private MouseButtons _swallowButton;
    private int _pressedCell = -1;
    private Point _pressPoint;
    private MouseButtons _pressButton;
    /// <summary>Shift was down at the press: a range selection, never a cell drag.</summary>
    private bool _pressShift;

    private int _menuCell = -1;
    private bool _fullScreen;

    /// <summary>
    /// The selected block of grid positions (inclusive, row/column), always grown to whole
    /// merged cells and always holding <see cref="_selected"/>. Null when one cell is selected.
    /// </summary>
    private (int Top, int Left, int Bottom, int Right)? _range;

    private Rectangle _restoreBounds;
    private FormWindowState _restoreState = FormWindowState.Normal;
    private FormBorderStyle _restoreBorder = FormBorderStyle.Sizable;

    public MainForm()
    {
        _store.Load();

        _updates = new UpdateService(S);

        // The running version belongs in the title bar: a wall is usually read over
        // somebody's shoulder, and this is the one place it shows without opening a dialog.
        Text = $"Grid Display {AppVersion.Display}";
        BackColor = BackgroundColor;
        MinimumSize = new Size(640, 400);
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        ResizeRedraw = true;
        KeyPreview = true;

        var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        Bounds = Rectangle.Inflate(screen.WorkingArea, -60, -60);
        RestoreWindowPlacement();

        BuildBanner();
        BuildMenu();
        BuildCloseZoom();

        _hook.OnKeyDown = OnGlobalKeyDown;
        _hook.OnMouseDown = OnGlobalMouseDown;
        _hook.OnMouseUp = OnGlobalMouseUp;
        _hook.OnMouseMove = OnGlobalMouseMove;

        Load += async (_, _) => await OnLoadedAsync().ConfigureAwait(true);
        Resize += (_, _) => Relayout();
    }

    private void RestoreWindowPlacement()
    {
        var w = S.Window;
        if (w is null || w.Width < MinimumSize.Width || w.Height < MinimumSize.Height) return;
        var rect = new Rectangle(w.X, w.Y, w.Width, w.Height);
        bool onScreen = false;
        foreach (var scr in Screen.AllScreens)
        {
            var hit = Rectangle.Intersect(rect, scr.WorkingArea);
            if (hit.Width >= 100 && hit.Height >= 80)
            {
                onScreen = true;
                break;
            }
        }
        if (!onScreen) return;
        Bounds = rect;
        _restoreBounds = rect;
        if (w.Maximized)
        {
            _restoreState = FormWindowState.Maximized;
            if (!S.StartFullScreen) WindowState = FormWindowState.Maximized;
        }
    }

    private void CaptureWindowPlacement()
    {
        if (_setFromCommandLine && !AppPaths.HasProfile) return;
        var normalBounds = _fullScreen
            ? _restoreBounds
            : WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        bool maximized = (_fullScreen ? _restoreState : WindowState) == FormWindowState.Maximized;
        if (normalBounds.Width < MinimumSize.Width || normalBounds.Height < MinimumSize.Height) return;
        S.Window = new WindowPlacement
        {
            X = normalBounds.X,
            Y = normalBounds.Y,
            Width = normalBounds.Width,
            Height = normalBounds.Height,
            Maximized = maximized,
        };
    }

    /// <summary>
    /// A move changes no size, so no Relayout runs — but the hook hit-tests in screen
    /// coordinates, and a map left at the old position would let clicks through to the hosted
    /// pages, or zoom the wrong cell. Windowed mode is the default, so this is a plain title-bar drag.
    /// </summary>
    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        if (_deferLayout > 0 || WindowState == FormWindowState.Minimized) return;
        PublishHitTestMap();
    }

    private AppState S => _store.Settings;

    /// <summary>
    /// Which set to open. A wall that runs several copies names one per shortcut
    /// (<c>GridDisplay.exe --set "기업 관제"</c>); a single copy reopens whatever it had last.
    /// Naming it also stops that copy from writing the shared "last set" preference, which is
    /// the one thing three copies would otherwise still fight over.
    /// </summary>
    private GridPreset StartingSet()
    {
        var wanted = Program.RequestedSet;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var named = _store.Sets.FirstOrDefault(
                p => string.Equals(p.Name, wanted, StringComparison.CurrentCultureIgnoreCase));
            if (named is not null) { _setFromCommandLine = true; return named; }

            // Named a set that does not exist yet: make it rather than silently opening another.
            var created = _store.Add(new GridPreset { Name = wanted.Trim() });
            _setFromCommandLine = true;
            return created;
        }

        return _store.Sets.FirstOrDefault(p => p.Id == S.LastSetId) ?? _store.Sets[0];
    }

    private bool _setFromCommandLine;

    // ------------------------------------------------------------------ startup

    private async Task OnLoadedAsync()
    {
        // Whatever a previous update left behind, before anything else claims the disk.
        UpdateInstaller.CleanupStaging();

        // Before any cell exists: the first browser cell to start is the one that configures the
        // shared browser process, and it reads these.
        CellHost.BrowserArguments = S.BrowserArguments();
        CellHost.TrimBrowserMemory = S.BrowserMemorySaver;
        CellHost.StillRefreshMinutes = S.StillRefreshMinutes;

        _hook.Install();
        if (S.StartFullScreen) SetFullScreen(true);
        await LoadPresetAsync(StartingSet()).ConfigureAwait(true);
        StartUpdateWatch();
        StartMaintenance();
    }

    /// <summary>Swap the whole grid to <paramref name="preset"/> and bring its cells up.</summary>
    private async Task LoadPresetAsync(GridPreset preset)
    {
        _applyCts?.Cancel();
        _applyCts = new CancellationTokenSource();
        var ct = _applyCts.Token;

        preset.Normalize();
        if (preset.Cells.Any(c => c.Kind == CellKind.Browser))
            CellHost.PrewarmEnvironment();

        _preset = preset;
        if (!_setFromCommandLine)
        {
            S.LastSetId = preset.Id;
            _store.SaveSettings();
        }

        if (_interactive) SetInteractive(false);
        _zoomed = -1;
        _hover = -1;
        _pointerEpoch++;

        SuspendLayout();
        foreach (var cell in _cells) DisposeHost(cell);
        _cells.Clear();

        for (int i = 0; i < preset.CellCount; i++)
            _cells.Add(CreateHost(i, preset.Cells[i]));
        ResumeLayout(false);

        _selected = preset.OwnerOf(Math.Clamp(_selected, 0, Math.Max(0, _cells.Count - 1)));
        ClearRange();
        Relayout();
        Invalidate();
        UpdateTitle();
        _store.SaveSet(_preset);

        // Content comes up staggered: the window is already painted and clickable, and a
        // simultaneous launch of six browsers/processes would spike CPU and stall input.
        // Hidden under a merged cell: kept in the set, not started.
        await StartCellsAsync(preset, Enumerable.Range(0, _cells.Count), ct, presentEach: false).ConfigureAwait(true);
    }

    /// <summary>
    /// Start <paramref name="indices"/> staggered 60ms apart, then wait for all of them.
    ///
    /// The work is pinned as (host, config) pairs up front, and each is checked again just before
    /// it starts: the stagger leaves seconds in which the user can insert a column, merge, swap or
    /// switch set. A drag-swap or an insert moves host and config together, so the pair is
    /// still right wherever it went; a host that was disposed, parked under a merge, or belongs
    /// to a set that is no longer open is skipped rather than started on the wrong content.
    /// </summary>
    private async Task StartCellsAsync(GridPreset preset, IEnumerable<int> indices, CancellationToken ct, bool presentEach)
    {
        var work = indices
            .Where(i => i >= 0 && i < _cells.Count && i < preset.Cells.Count && !preset.IsCovered(i))
            .Select(i => (Host: _cells[i], Config: preset.Cells[i]))
            .ToList();

        var pending = new List<Task>();
        foreach (var (host, config) in work)
        {
            if (ct.IsCancellationRequested) break;
            if (!StillStartable(preset, host, config)) continue;
            pending.Add(host.ApplyAsync(config));
            if (presentEach) ApplyPresentation();
            try { await Task.Delay(60, ct).ConfigureAwait(true); }
            catch (OperationCanceledException) { break; }
        }

        try { await Task.WhenAll(pending).ConfigureAwait(true); }
        catch { /* per-cell failures are reported inside the cell */ }
    }

    private bool StillStartable(GridPreset preset, CellHost host, CellConfig config)
    {
        if (_closing || host.IsDisposed || !ReferenceEquals(_preset, preset)) return false;
        int i = host.Index;
        return i >= 0 && i < _cells.Count && i < preset.Cells.Count &&
               ReferenceEquals(_cells[i], host) && ReferenceEquals(preset.Cells[i], config) &&
               !preset.IsCovered(i);
    }

    /// <summary>A host for position <paramref name="index"/>, wired up and on the form but not started.</summary>
    private CellHost CreateHost(int index, CellConfig config)
    {
        var host = new CellHost(index, config);
        // Never reload the cell being read or typed into; it takes the next slot instead.
        host.RefreshAllowed = () => !_interactive && _zoomed != host.Index;
        host.StateChanged += OnCellStateChanged;
        host.TitleChanged += OnCellTitleChanged;
        host.UserZoomed += OnCellUserZoom;
        host.ViewRecorded += OnCellViewRecorded;
        host.LoginRecorded += OnCellLoginRecorded;
        host.SignedIn += OnCellSignedIn;
        host.ScriptDialogHost = OnCellScriptDialog;
        Controls.Add(host);
        return host;
    }

    private void DisposeHost(CellHost host)
    {
        host.StateChanged -= OnCellStateChanged;
        host.TitleChanged -= OnCellTitleChanged;
        host.UserZoomed -= OnCellUserZoom;
        host.Release();
        Controls.Remove(host);
        host.Dispose();
    }

    /// <summary>
    /// Bring the hosts in line with a set whose rows or columns were just inserted or deleted.
    /// <paramref name="map"/> gives, for each new position, the position it came from (-1 for a
    /// new one) — the hosts move with their content, so a page that only changed place is not
    /// reloaded, the same trade zooming and drag-swapping make. Only what changed starts or stops:
    /// new cells, deleted ones, and cells a changed merge newly hides or uncovers.
    /// </summary>
    private async Task RebuildCellsAsync(int[] map, bool[] wasCovered)
    {
        var old = _cells.ToList();
        var kept = new bool[old.Count];
        int oldSelected = _selected;

        SuspendLayout();
        _cells.Clear();
        var start = new List<int>();
        for (int i = 0; i < map.Length; i++)
        {
            int from = map[i];
            CellHost host;
            if (from >= 0 && from < old.Count)
            {
                host = old[from];
                kept[from] = true;
                host.Index = i;
                if (wasCovered[from] && !_preset.IsCovered(i)) start.Add(i);
            }
            else
            {
                host = CreateHost(i, _preset.Cells[i]);
                if (!_preset.IsCovered(i)) start.Add(i);
            }
            if (_preset.IsCovered(i) && !(from >= 0 && from < old.Count && wasCovered[from])) host.Park();
            _cells.Add(host);
        }
        for (int i = 0; i < old.Count; i++)
            if (!kept[i]) DisposeHost(old[i]);
        ResumeLayout(false);

        int moved = Array.IndexOf(map, oldSelected);
        _selected = _preset.OwnerOf(Math.Clamp(moved >= 0 ? moved : oldSelected, 0, _cells.Count - 1));
        _hover = -1;
        ClearRange();
        _store.SaveSet(_preset);
        Relayout();
        Invalidate();
        UpdateTitle();

        // Shares the set's token, so switching set stops it like it stops the set's own start.
        await StartCellsAsync(_preset, start, _applyCts?.Token ?? CancellationToken.None, presentEach: true)
            .ConfigureAwait(true);
    }

    private void OnCellStateChanged(CellHost cell)
    {
        // A browser reporting its address, not a user edit — let a redirect chain settle.
        _store.SaveSetSoon(_preset);
        if (cell.Index == _zoomed) UpdateTitle();
        // The name strip shows the page title and the zoom, both of which this reports.
        else InvalidateCellFrame(cell.Index);
    }

    /// <summary>A title is shown, never saved — repaint only.</summary>
    private void OnCellTitleChanged(CellHost cell)
    {
        if (cell.Index == _zoomed) UpdateTitle();
        else InvalidateCellFrame(cell.Index);
    }

    private void OnCellViewRecorded(CellHost cell, int steps)
    {
        int n = cell.Index + 1;
        ShowBanner(steps > 0
            ? L.T($"셀 {n} 화면 모양 {steps}단계를 기억했습니다 · 새로 고침·재시작 때 다시 맞춥니다",
                  $"Cell {n}: remembered {steps} layout step{(steps == 1 ? "" : "s")} · reapplied after every reload and restart")
            : cell.ViewStepCount > 0
                ? L.T($"셀 {n} 새로 누른 버튼이 없어 이전에 기억한 화면 모양을 그대로 씁니다",
                      $"Cell {n}: nothing new was clicked; the layout remembered before still applies")
                : L.T($"셀 {n} 기억할 버튼 클릭이 없었습니다", $"Cell {n}: no layout clicks to remember"));
    }

    private void OnCellLoginRecorded(CellHost cell, string? user)
    {
        int n = cell.Index + 1;
        if (user is not null && cell.Config.AutoLogin is { } recorded)
        {
            // The same account in other cells: one password, so a changed one is never tried again.
            foreach (var other in _cells)
            {
                if (ReferenceEquals(other, cell) || other.Config.AutoLogin is not { } theirs || ReferenceEquals(theirs, recorded)) continue;
                if (string.Equals(theirs.Origin, recorded.Origin, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(theirs.UserName, recorded.UserName, StringComparison.OrdinalIgnoreCase))
                    other.AdoptAutoLogin(recorded);
            }

            var shown = ShortUser(user);
            ShowBanner(shown.Length > 0
                ? L.T($"셀 {n} 자동 로그인을 저장했습니다 ({shown}) · 로그인 화면이 나오면 알아서 로그인합니다",
                      $"Cell {n}: sign-in saved ({shown}) · it signs in by itself whenever the sign-in page appears")
                : L.T($"셀 {n} 자동 로그인을 저장했습니다 · 로그인 화면이 나오면 알아서 로그인합니다",
                      $"Cell {n}: sign-in saved · it signs in by itself whenever the sign-in page appears"));
            return;
        }
        ShowBanner(cell.HasAutoLogin
            ? L.T($"셀 {n} 새 로그인을 확인하지 못해, 전에 저장한 자동 로그인을 그대로 씁니다",
                  $"Cell {n}: no new sign-in was confirmed; the one saved before still applies")
            : L.T($"셀 {n} 로그인을 확인하지 못해 저장하지 않았습니다 · 로그인을 마친 다음 Esc를 누르세요",
                  $"Cell {n}: no sign-in was confirmed, nothing saved · press Esc after signing in"));
    }

    /// <summary>
    /// A cell got past a sign-in page; every cell of the same browser profile shares its cookies,
    /// so the ones waiting on that site's sign-in page go back to their pages.
    /// </summary>
    private void OnCellSignedIn(CellHost cell, string signInOrigin)
    {
        if (string.IsNullOrEmpty(signInOrigin)) return;
        foreach (var other in _cells)
        {
            if (ReferenceEquals(other, cell) || other.Config.Kind != CellKind.Browser) continue;
            if (!string.Equals(other.ProfileKey, cell.ProfileKey, StringComparison.OrdinalIgnoreCase)) continue;
            other.FollowSignIn(signInOrigin);
        }
    }

    private static string ShortUser(string user) => user.Length > 30 ? user[..30] + "…" : user;

    /// <summary>
    /// A page's alert/confirm/prompt in a cell that signs in by itself, whose default dialogs are
    /// off so its sign-in can answer them (see CellHost.SyncScriptDialogs). Outside a sign-in they
    /// are shown here, through the wall's own modal path, as the browser would have shown them.
    /// </summary>
    private bool OnCellScriptDialog(CellHost cell, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        // Leaving: let pages unload without asking.
        if (_closing) return true;
        string caption = Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : L.T($"셀 {cell.Index + 1}", $"Cell {cell.Index + 1}");
        switch (e.Kind)
        {
            case CoreWebView2ScriptDialogKind.Alert:
                ShowMessage(e.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.None);
                return true;
            case CoreWebView2ScriptDialogKind.Confirm:
                return ShowMessage(e.Message, caption, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
            case CoreWebView2ScriptDialogKind.Beforeunload:
                return ShowMessage(
                    L.T("이 페이지에서 나갈까요? 입력한 내용이 저장되지 않을 수 있습니다.", "Leave this page? Changes you made may not be saved."),
                    caption, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK;
            case CoreWebView2ScriptDialogKind.Prompt:
                var answer = Prompt(string.IsNullOrWhiteSpace(e.Message) ? caption : e.Message, e.DefaultText ?? string.Empty);
                if (answer is null) return false;
                e.ResultText = answer;
                return true;
            default:
                return false;
        }
    }

    private void OnCellUserZoom(CellHost cell)
    {
        var c = cell.Config;
        double factor = c.FitToCell ? c.ZoomScale : c.ZoomFactor;
        ShowBanner(L.T($"셀 {cell.Index + 1} 배율 {factor * 100:0}% · 다음에 켜도 유지됩니다 (우클릭 › 배율 원래대로)",
                       $"Cell {cell.Index + 1} zoom {factor * 100:0}% · kept after a restart (right-click › Reset zoom)"));
    }

    // ------------------------------------------------------------------ layout

    private Rectangle GridArea()
    {
        var r = ClientRectangle;
        return r;
    }

    /// <summary>
    /// Height of the name strip under each grid cell, 0 when zoomed or turned off. Height, never
    /// width: fit zoom is cell width over grid-area width, so only height is free. Settled by
    /// <see cref="Relayout"/>, which also shrinks it on a grid too dense to spare 24px.
    /// </summary>
    private int LabelStripHeight => _zoomed < 0 ? _labelStrip : 0;
    private int _labelStrip;

    /// <summary>
    /// The cell plus its name strip — the whole slot it owns. Frames, hit testing and
    /// invalidation use this, so a click on the strip counts as a click on the cell.
    /// </summary>
    private Rectangle CellSlot(int index)
    {
        var b = _cells[index].Bounds;
        return new Rectangle(b.Left, b.Top, b.Width, b.Height + LabelStripHeight);
    }

    private void Relayout()
    {
        if (_cells.Count == 0 || _preset is null || _deferLayout > 0) return;
        // Minimizing raises Resize with an empty client area. Laying out to it would drop every
        // cell to width 0, its fit zoom to the 1.0 fallback, and reflow every page twice — once
        // going down, once coming back. Nothing is on screen; the restore lays out again.
        if (WindowState == FormWindowState.Minimized || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;

        var area = GridArea();
        int gap = Math.Max(0, S.CellGap);

        SuspendLayout();
        if (_zoomed >= 0 && _zoomed < _cells.Count)
        {
            var zoomArea = area;

            for (int i = 0; i < _cells.Count; i++)
            {
                bool on = i == _zoomed;
                if (on) _cells[i].Bounds = zoomArea;
                if (_cells[i].Visible != on) _cells[i].Visible = on;
                if (S.SuspendHiddenCells) _cells[i].SetSuspended(!on);
            }
        }
        else
        {
            int cols = _preset.Columns, rows = _preset.Rows;
            int innerW = Math.Max(0, area.Width - gap * (cols + 1));
            int innerH = Math.Max(0, area.Height - gap * (rows + 1));
            // Edges from the dragged sizes, rounded once each, so neighbouring cells always meet.
            var colEdges = _preset.ColumnEdges();
            var rowEdges = _preset.RowEdges();
            var colX = colEdges.Select(f => (int)Math.Round(innerW * f)).ToArray();
            var rowY = rowEdges.Select(f => (int)Math.Round(innerH * f)).ToArray();
            int shortestRow = Enumerable.Range(0, rows).Min(r => rowY[r + 1] - rowY[r]);
            _grid = new GridGeometry(area, gap, colX, rowY);
            _labelStrip = S.ShowCellLabels ? Math.Min(Scaled(24), shortestRow / 3) : 0;

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int i = r * cols + c;
                    if (i >= _cells.Count) continue;

                    // Under a merged cell: out of sight and out of the hit-test map, which skips
                    // invisible cells. Its content was parked when the merge was made.
                    if (_preset.IsCovered(i))
                    {
                        if (_cells[i].Visible) _cells[i].Visible = false;
                        continue;
                    }

                    // A merged cell runs from its first column's left edge to its last column's
                    // right edge, so the gaps it spans become part of it.
                    var merge = _preset.MergeAt(i);
                    int lastC = c + (merge?.ColumnSpan ?? 1) - 1;
                    int lastR = r + (merge?.RowSpan ?? 1) - 1;
                    int left = area.Left + gap * (c + 1) + colX[c];
                    int right = area.Left + gap * (lastC + 1) + colX[lastC + 1];
                    int top = area.Top + gap * (r + 1) + rowY[r];
                    int bottom = area.Top + gap * (lastR + 1) + rowY[lastR + 1];
                    _cells[i].Bounds = Rectangle.FromLTRB(left, top, right, bottom - _labelStrip);
                    if (!_cells[i].Visible) _cells[i].Visible = true;
                    if (S.SuspendHiddenCells) _cells[i].SetSuspended(false);
                }
            }
        }

        // Fit zoom is cell width measured against the full grid area, so it has to be refreshed
        // wherever cells move: zooming a cell, toggling the toolbar, resizing the window.
        foreach (var cell in _cells) cell.SetFitReference(area.Width);

        PositionBanner();
        ResumeLayout(true);

        // Cells just moved, so the hook's cached copy is stale until this runs.
        PublishHitTestMap();
        ApplyPresentation();
    }

    // ------------------------------------------------------------------ resizing by dragging a gap

    /// <summary>
    /// Where the last grid layout put the column and row edges, in pixels inside the gaps'
    /// share-out (<see cref="Relayout"/>'s colX/rowY). What the gap-dragging below measures against.
    /// </summary>
    private sealed record GridGeometry(Rectangle Area, int Gap, int[] ColX, int[] RowY)
    {
        /// <summary>Pixel range of the gap before column (or row) <paramref name="k"/>, k ≥ 1.</summary>
        public (int From, int To) ColumnGap(int k) => (Area.Left + Gap * k + ColX[k], Area.Left + Gap * (k + 1) + ColX[k]);
        public (int From, int To) RowGap(int k) => (Area.Top + Gap * k + RowY[k], Area.Top + Gap * (k + 1) + RowY[k]);
    }

    private GridGeometry? _grid;

    /// <summary>
    /// A gap being dragged: which axis, which boundary (between k-1 and k), and the sizes and
    /// geometry as they were at the press — the pair being resized keeps its combined size, so
    /// measuring against the starting layout stays right however far the drag goes.
    /// </summary>
    private bool _sizingColumns;
    private int _sizingBoundary;
    private List<double>? _sizingWeights;
    private GridGeometry? _sizingFrom;
    private long _sizingLastTicks;
    /// <summary>Where the gap was pressed, and whether the pointer has since travelled far enough to count as a drag.</summary>
    private Point _sizingPress;
    private bool _sizingMoved;
    /// <summary>Read by the hook, so hover frames do not flicker over cells the drag passes.</summary>
    private volatile bool _sizing;

    private bool CanResizeGrid => _preset is not null && _grid is not null && _zoomed < 0 && !_interactive && _cells.Count > 0;

    /// <summary>The gap under a point in the form: (columns?, boundary k), or k = 0 for none.</summary>
    private (bool Columns, int Boundary) GapAt(Point p)
    {
        var g = _grid;
        if (g is null || !CanResizeGrid || !g.Area.Contains(p)) return (false, 0);
        // A little slack either side, so a narrow gap is still easy to catch.
        int slack = Scaled(3);
        if (p.Y >= g.Area.Top + g.Gap && p.Y < g.Area.Bottom - g.Gap)
        {
            for (int k = 1; k < _preset.Columns; k++)
            {
                if (IsColumnGapCovered(k)) continue;
                var (from, to) = g.ColumnGap(k);
                if (p.X >= from - slack && p.X < to + slack) return (true, k);
            }
        }
        if (p.X >= g.Area.Left + g.Gap && p.X < g.Area.Right - g.Gap)
        {
            for (int k = 1; k < _preset.Rows; k++)
            {
                if (IsRowGapCovered(k)) continue;
                var (from, to) = g.RowGap(k);
                if (p.Y >= from - slack && p.Y < to + slack) return (false, k);
            }
        }
        return (false, 0);
    }

    private bool IsColumnGapCovered(int k)
    {
        for (int r = 0; r < _preset.Rows; r++)
        {
            bool covered = false;
            foreach (var m in _preset.Merges)
            {
                if (m.Row <= r && m.Bottom >= r && m.Column < k && m.Right >= k)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) return false;
        }
        return true;
    }

    private bool IsRowGapCovered(int k)
    {
        for (int c = 0; c < _preset.Columns; c++)
        {
            bool covered = false;
            foreach (var m in _preset.Merges)
            {
                if (m.Column <= c && m.Right >= c && m.Row < k && m.Bottom >= k)
                {
                    covered = true;
                    break;
                }
            }
            if (!covered) return false;
        }
        return true;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_sizing && Cursor != Cursors.Default) Cursor = Cursors.Default;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_sizing)
        {
            // A click on a gap is not a resize: without this, the release would snap the boundary
            // to the pointer and turn "equal" into concrete weights a few pixels off.
            if (!_sizingMoved &&
                Math.Abs(e.X - _sizingPress.X) < DragThreshold && Math.Abs(e.Y - _sizingPress.Y) < DragThreshold)
                return;
            _sizingMoved = true;
            DragGap(e.Location, final: false);
            return;
        }

        var (columns, k) = GapAt(e.Location);
        Cursor = k == 0 ? Cursors.Default : columns ? Cursors.VSplit : Cursors.HSplit;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        var (columns, k) = GapAt(e.Location);
        if (k == 0) return;

        _sizingColumns = columns;
        _sizingBoundary = k;
        _sizingWeights = _preset.ConcreteWeights(columns);
        _sizingFrom = _grid;
        _sizingPress = e.Location;
        _sizingMoved = false;
        _sizing = true;
        ClearRange();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_sizing) return;
        if (_sizingMoved) DragGap(e.Location, final: true);
        _sizing = false;
        _sizingWeights = null;
        _sizingFrom = null;
        if (_sizingMoved) _store.SaveSet(_preset);
    }

    /// <summary>Alt+Tab or a dialog mid-drag: keep what was dragged so far rather than a half-state.</summary>
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!_sizing || Capture) return;
        _sizing = false;
        _sizingWeights = null;
        _sizingFrom = null;
        if (_sizingMoved) _store.SaveSet(_preset);
    }

    /// <summary>Double-click a gap: every column (or row) the same size again.</summary>
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left) return;

        var (columns, k) = GapAt(e.Location);
        if (k == 0) return;

        _sizing = false;
        (columns ? _preset.ColumnWeights : _preset.RowWeights).Clear();
        _store.SaveSet(_preset);
        Relayout();
        Invalidate();
        ShowBanner(columns ? L.T("열 너비를 모두 같게 했습니다", "Columns set to equal widths")
                           : L.T("행 높이를 모두 같게 했습니다", "Rows set to equal heights"));
    }

    /// <summary>
    /// Move the dragged boundary to the pointer. Only the two neighbours change, and they keep
    /// their combined share, so nothing else on the wall moves. Live rather than a guide line —
    /// the form cannot paint over hosted windows, so a line would only show in the gaps — but
    /// throttled, since every step resizes real pages.
    /// </summary>
    private void DragGap(Point p, bool final)
    {
        if (_sizingWeights is not { } w || _sizingFrom is not { } g) return;
        long now = Environment.TickCount64;
        if (!final && now - _sizingLastTicks < 30) return;
        _sizingLastTicks = now;

        int k = _sizingBoundary;
        var edges = _sizingColumns ? g.ColX : g.RowY;
        int origin = _sizingColumns ? g.Area.Left : g.Area.Top;
        int pos = _sizingColumns ? p.X : p.Y;

        // The pointer in the gap-free coordinates edges are measured in: the middle of gap k
        // sits at origin + gap*k + edges[k] + gap/2.
        int b = pos - origin - g.Gap * k - g.Gap / 2;
        int start = edges[k - 1], end = edges[k + 1];
        int min = Scaled(60);
        if (end - start < 2 * min) return;
        b = Math.Clamp(b, start + min, end - min);

        double f = (b - start) / (double)(end - start);
        double pair = w[k - 1] + w[k];
        var next = w.ToList();
        next[k - 1] = pair * f;
        next[k] = pair * (1 - f);

        if (_sizingColumns) _preset.ColumnWeights = next;
        else _preset.RowWeights = next;
        Relayout();
        Invalidate();
    }

    /// <summary>
    /// Live or still for every cell. The zoomed cell is always live; in the grid only the cells
    /// set to stay live are, and the rest show a picture while their page sleeps. Cells hidden
    /// behind a zoom are left as they were — they are not on screen either way.
    /// </summary>
    private void ApplyPresentation()
    {
        for (int i = 0; i < _cells.Count; i++)
        {
            // Parked under a merged cell; there is nothing running to wake or picture.
            if (_preset.IsCovered(i)) continue;

            if (_zoomed >= 0)
            {
                if (i == _zoomed) _cells[i].SetLive(true);
                else _cells[i].SetHidden();
            }
            else
            {
                _cells[i].SetLive(_cells[i].Config.LiveInGrid);
            }
        }
    }

    /// <summary>Refresh the hook thread's copy every time WinForms hands us a new window.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _formHandle = Handle;
        PublishHitTestMap();
    }

    private static readonly Pen IdlePen = new(Color.FromArgb(42, 42, 48), 1);
    private static readonly Pen SelectedPen = new(Color.FromArgb(120, 120, 135), 2);
    private static readonly Pen HoverPen = new(AccentColor, 3);
    // Drag feedback lives in the frames because the form cannot paint over child windows —
    // the gap between cells is the only canvas it owns.
    private static readonly Pen DropTargetPen = new(Color.FromArgb(110, 210, 140), 3);
    private static readonly Pen DragSourcePen = new(Color.FromArgb(110, 210, 140), 2)
    {
        DashStyle = System.Drawing.Drawing2D.DashStyle.Dash,
    };
    private static readonly Pen RangePen = new(Color.FromArgb(150, 200, 255), 2);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        if (_interactive || _zoomed >= 0 || _cells.Count == 0) return;

        var clip = e.ClipRectangle;
        for (int i = 0; i < _cells.Count; i++)
        {
            if (!_cells[i].Visible) continue;
            var slot = CellSlot(i);
            if (!Rectangle.Inflate(slot, 4, 4).IntersectsWith(clip)) continue;
            if (LabelStripHeight > 0) DrawCellLabel(e.Graphics, clip, i);
            var pen = _dragFrom >= 0
                ? i == _dragOver && i != _dragFrom ? DropTargetPen : i == _dragFrom ? DragSourcePen : IdlePen
                : i == _hover ? HoverPen : i == _selected ? SelectedPen : IdlePen;
            int inflate = (int)Math.Ceiling(pen.Width / 2f);
            var r = Rectangle.Inflate(slot, inflate, inflate);
            e.Graphics.DrawRectangle(pen, r.Left, r.Top, r.Width - 1, r.Height - 1);
        }

        // A range selection is one frame around the whole block, drawn further out than the
        // cells' own frames so both stay readable in the gap.
        if (_range is not null && _dragFrom < 0)
        {
            var block = Rectangle.Empty;
            for (int i = 0; i < _cells.Count; i++)
            {
                if (!_cells[i].Visible || !InRange(i)) continue;
                block = block.IsEmpty ? CellSlot(i) : Rectangle.Union(block, CellSlot(i));
            }
            if (!block.IsEmpty)
            {
                int pad = Math.Max(3, S.CellGap / 2 + 1);
                var r = Rectangle.Inflate(block, pad, pad);
                e.Graphics.DrawRectangle(RangePen, r.Left, r.Top, r.Width - 1, r.Height - 1);
            }
        }
    }

    private static readonly Color LabelStripColor = Color.FromArgb(28, 28, 33);
    private static readonly Color LabelTextColor = Color.FromArgb(230, 230, 235);
    private static readonly Color LabelDimColor = Color.FromArgb(154, 154, 166);
    private static readonly Color LabelOnColor = Color.FromArgb(63, 182, 139);
    private static readonly SolidBrush LabelStripBrush = new(LabelStripColor);
    private static readonly SolidBrush BadgeLiveBrush = new(Color.FromArgb(240, 120, 110));
    private static readonly SolidBrush BadgeWarnBrush = new(Color.FromArgb(240, 185, 80));
    private static readonly SolidBrush BadgeZoomBrush = new(AccentColor);
    private static readonly SolidBrush BadgeDimBrush = new(LabelDimColor);
    private static readonly SolidBrush BadgeOnBrush = new(LabelOnColor);

    /// <summary>
    /// Number, name and the settings worth seeing from across the room, painted into the strip
    /// under the cell. Painted rather than hosted in a Label: the form owns this canvas, so a
    /// hosted window cannot cover it the way it could a sibling control.
    /// </summary>
    private void DrawCellLabel(Graphics g, Rectangle clip, int index)
    {
        var cell = _cells[index];
        var b = cell.Bounds;
        var strip = new Rectangle(b.Left, b.Bottom, b.Width, LabelStripHeight);
        if (strip.Height <= 0 || !strip.IntersectsWith(clip)) return;

        g.FillRectangle(LabelStripBrush, strip);

        const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                                      TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        int pad = Scaled(8), x = strip.Left + pad, right = strip.Right - pad;

        // Badges from the right, so the name gets whatever room is left over.
        foreach (var (text, dotBrush) in CellBadges(cell))
        {
            // Measured and drawn without ellipsis, plus slack: measuring and drawing round
            // differently, and with EndEllipsis a badge came out as "로…".
            const TextFormatFlags badgeFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                                               TextFormatFlags.NoPadding;
            int w = TextRenderer.MeasureText(g, text, Font, Size.Empty, badgeFlags).Width + Scaled(4);
            int dot = Scaled(7);
            if (right - w - dot - Scaled(5) < x + Scaled(80)) break;
            right -= w;
            TextRenderer.DrawText(g, text, Font, new Rectangle(right, strip.Top, w, strip.Height), LabelDimColor, badgeFlags);
            right -= dot + Scaled(5);
            var smooth = g.SmoothingMode;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(dotBrush, right, strip.Top + (strip.Height - dot) / 2, dot, dot);
            g.SmoothingMode = smooth;
            right -= Scaled(12);
        }

        string number = (index + 1).ToString();
        int nw = TextRenderer.MeasureText(g, number, Font, Size.Empty, flags).Width;
        TextRenderer.DrawText(g, number, Font, new Rectangle(x, strip.Top, nw, strip.Height), LabelDimColor, flags);
        x += nw + Scaled(8);

        string name = cell.Config.IsConfigured ? cell.HeaderText : L.T("비어 있음", "Empty");
        if (right > x)
            TextRenderer.DrawText(g, name, Font, new Rectangle(x, strip.Top, right - x, strip.Height),
                cell.Config.IsConfigured ? LabelTextColor : LabelDimColor, flags);
    }

    private static IEnumerable<(string Text, Brush Brush)> CellBadges(CellHost cell)
    {
        var c = cell.Config;
        if (c.Kind == CellKind.Program)
        {
            if (cell.IsProgramClosed) yield return (L.T("종료됨", "Closed"), BadgeLiveBrush);
            yield break;
        }
        if (c.Kind != CellKind.Browser) yield break;
        if (cell.HasFault) yield return (L.T("재시도", "Retry"), BadgeWarnBrush);
        if (c.LiveInGrid) yield return (L.T("실시간", "Live"), BadgeLiveBrush);
        if (c.ViewSteps is { Count: > 0 }) yield return (L.T("화면 기억", "Layout"), BadgeDimBrush);
        if (c.AutoLogin is not null)
            yield return cell.HasLoginFault
                ? (L.T("자동 로그인 실패", "Sign-in failed"), BadgeWarnBrush)
                : (L.T("자동 로그인", "Auto sign-in"), BadgeOnBrush);
        if (cell.HasUserZoom) yield return (L.T($"배율 {c.ZoomScale * 100:0}%", $"Zoom {c.ZoomScale * 100:0}%"), BadgeZoomBrush);
        if (c.RefreshMinutes > 0) yield return (L.T($"{c.RefreshMinutes}분", $"{c.RefreshMinutes} min"), BadgeDimBrush);
        if (c.PreventLogout) yield return (L.T("로그아웃 방지", "Prevent sign-out"), BadgeOnBrush);
        if (c.KeepSignedIn) yield return (L.T("로그인 유지", "Stay signed in"), BadgeOnBrush);
    }

    private void InvalidateCellFrame(int index)
    {
        if (index < 0 || index >= _cells.Count) return;
        int pad = Math.Max(4, S.CellGap);
        Invalidate(Rectangle.Inflate(CellSlot(index), pad, pad), false);
    }

    // ------------------------------------------------------------------ input routing

    /// <summary>
    /// Hand work back to the UI thread from the hook thread.
    ///
    /// The hook now runs on its own thread, so the window can be gone by the time a callback
    /// gets here — during shutdown especially. Swallowing that is right: the alternative is an
    /// exception on a thread whose stall would freeze input for the whole desktop.
    /// </summary>
    private void Post(Action action)
    {
        if (_closing) return;
        try
        {
            if (IsHandleCreated) BeginInvoke(action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Publish what the hook needs to hit-test without touching a single Control.
    /// Called wherever the cells move or the mode changes.
    /// </summary>
    private void PublishHitTestMap()
    {
        if (!IsHandleCreated) return;
        _formHandle = Handle;

        var cells = new Rectangle[_cells.Count];
        var configured = new bool[_cells.Count];
        for (int i = 0; i < _cells.Count; i++)
        {
            cells[i] = _cells[i].Visible ? RectangleToScreen(CellSlot(i)) : Rectangle.Empty;
            configured[i] = _preset is not null && i < _preset.Cells.Count && _preset.Cells[i].IsConfigured;
        }

        _hook.SetMap(new HitTestMap
        {
            FormHandle = Handle,
            GridBounds = RectangleToScreen(GridArea()),
            Cells = cells,
            Configured = configured,
            DragThreshold = DragThreshold,
            ClicksEnabled = !_closing && !_interactive && _cells.Count > 0,
            HoverEnabled = !_closing && !_interactive && _zoomed < 0 && _cells.Count > 0,
        });
    }

    /// <summary>How many of our own modal dialogs are open; read by the hook (see OnGlobalMouseDown).</summary>
    private volatile int _modal;

    /// <summary>Run one of our modal dialogs. Every ShowDialog and MessageBox of the form goes through here.</summary>
    private T RunModal<T>(Func<T> show)
    {
        _modal++;
        try { return show(); }
        finally { _modal--; }
    }

    private DialogResult ShowMessage(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) =>
        RunModal(() => MessageBox.Show(this, text, caption, buttons, icon));

    private void SyncHookPointerEpoch()
    {
        int epoch = _pointerEpoch;
        if (_hookPointerEpoch == epoch) return;
        _hookPointerEpoch = epoch;
        _pressedCell = -1;
        _swallowRelease = false;
        _dragFrom = -1;
        _dragOver = -1;
    }

    private bool OnGlobalMouseDown(MouseButtons button, Point screen, int index)
    {
        SyncHookPointerEpoch();
        if (_interactive || _closing) return false;
        if (index < 0) return false;

        // Do not let another button press clobber an active drag gesture.
        if (_dragFrom >= 0) return true;

        // One of our modal dialogs (cell settings, set manager, a message box) is open. Acting on
        // a press now would run a zoom, swap or set switch inside the dialog's modal loop and
        // pull the set out from under the dialog — EditCell writes back by index when it closes.
        // Swallow the press and its release, do nothing. A counter of our own dialogs rather
        // than the form's enabled state: an embedded program's own message box disables the
        // form too (it is that window's root), and the wall must stay usable meanwhile.
        if (_modal > 0)
        {
            _pressedCell = -1;
            _swallowRelease = true;
            _swallowButton = button;
            return true;
        }

        // The menu never sees a click that lands on a cell — the hook takes it first — so it
        // would stay open. A click outside it closes it and does nothing else, as menus do.
        if (_menuOpen)
        {
            _swallowRelease = true;
            _swallowButton = button;
            _pressedCell = -1;
            Post(() => _menu.Close(ToolStripDropDownCloseReason.AppClicked));
            return true;
        }

        _pressedCell = index;
        _pressPoint = screen;
        _pressButton = button;
        _pressShift = ShiftDown();
        return true;
    }

    /// <summary>Read in the hook like every other modifier — see InputHook.CurrentModifiers.</summary>
    private static bool ShiftDown() => (NativeMethods.GetAsyncKeyState(0x10) & 0x8000) != 0;   // VK_SHIFT

    private bool OnGlobalMouseUp(MouseButtons button, Point screen, int index)
    {
        SyncHookPointerEpoch();
        if (_interactive || _closing) return false;
        if (_swallowRelease && button == _swallowButton)
        {
            // The release of the click that closed the menu or landed on a modal dialog.
            _swallowRelease = false;
            return true;
        }

        // Ignore releases from other buttons while a left-button drag is in progress.
        if (_dragFrom >= 0 && button != MouseButtons.Left) return true;

        int pressed = _pressedCell;
        _pressedCell = -1;

        // Reset the drag synchronously: the hook can fire again before BeginInvoke runs.
        int from = _dragFrom, over = _dragOver;
        _dragFrom = -1;
        _dragOver = -1;
        if (from >= 0)
        {
            Post(() =>
            {
                InvalidateCellFrame(from);
                InvalidateCellFrame(over);
                if (index >= 0 && index != from) SwapCells(from, index);
            });
            return true;
        }

        if (pressed >= 0 && button != _pressButton) return false;

        if (index < 0) return false;

        // A release we never saw the press for is not ours to eat. Dragging the window by its
        // title bar is exactly that: the press lands on the caption, the cursor then travels
        // over the cells, and swallowing the release leaves Windows in its move loop with the
        // window stuck to the pointer.
        if (pressed < 0) return false;

        // Shift+click selects a range, as in a spreadsheet — and Shift+drag does too, since the
        // release marks the far corner wherever it lands.
        if (button == MouseButtons.Left && _pressShift)
        {
            Post(() => ExtendRangeTo(index));
            return true;
        }

        // Pressed on one cell and released on another: consume it, but do nothing.
        if (pressed != index) return true;

        // The hook must return promptly; do the real work back on the message loop.
        Post(() =>
        {
            if (button == MouseButtons.Right) ShowCellMenu(index, screen);
            else if (button == MouseButtons.Left) ActivateCell(index);
        });
        return true;
    }

    private void OnGlobalMouseMove(Point screen, int index)
    {
        SyncHookPointerEpoch();
        // Throttling and the hit test both happen in the hook now; this only reacts.
        if (_interactive || _closing || _zoomed >= 0 || _sizing) return;

        // A left press that travels far enough becomes a cell drag. WinForms drag-and-drop is not
        // an option here: the hosted windows belong to other processes and consume the input
        // before any managed control sees it, which is why the hooks exist in the first place.
        // Everything read here comes from the published map, never from _preset or a Control:
        // this runs on the hook thread (see HitTestMap).
        var map = _hook.Map;
        int pressedCell = _pressedCell;
        if (_dragFrom < 0 && pressedCell >= 0 && _pressButton == MouseButtons.Left && !_pressShift &&
            pressedCell < map.Configured.Length && map.Configured[pressedCell] &&
            (Math.Abs(screen.X - _pressPoint.X) >= map.DragThreshold ||
             Math.Abs(screen.Y - _pressPoint.Y) >= map.DragThreshold))
        {
            _dragFrom = pressedCell;
            int stale = _hover;
            _hover = -1;
            Post(() => InvalidateCellFrame(stale));
        }

        if (_dragFrom >= 0)
        {
            if (index == _dragOver) return;
            int previousTarget = _dragOver;
            _dragOver = index;
            int source = _dragFrom;
            Post(() =>
            {
                InvalidateCellFrame(previousTarget);
                InvalidateCellFrame(index);
                InvalidateCellFrame(source);
            });
            return;
        }

        if (index == _hover) return;
        int previous = _hover;
        _hover = index;
        Post(() =>
        {
            InvalidateCellFrame(previous);
            InvalidateCellFrame(_hover);
        });
    }

    private bool OnGlobalKeyDown(Keys key)
    {
        if (_closing) return false;
        // Cached: see _formHandle. Never Handle, which belongs to the UI thread.
        if (NativeMethods.GetForegroundWindow() != _formHandle) return false;

        if (_interactive)
        {
            // Esc is the one key kept back: it leaves input mode and the zoom together, straight
            // back to the grid. Everything else belongs to the hosted app.
            if (key == Keys.Escape)
            {
                Post(LeaveZoom);
                return true;
            }
            return false;
        }

        // The cell menu never takes the foreground, so the check above still passes while it is
        // open. Its keys are its own: arrows move through its items and Enter picks one. Only Esc
        // is handled here, since the menu would otherwise not see it.
        if (_menuOpen)
        {
            if ((key & Keys.KeyCode) != Keys.Escape) return false;
            Post(() => _menu.Close(ToolStripDropDownCloseReason.Keyboard));
            return true;
        }

        switch (key)
        {
            case Keys.Escape:
                if (_dragFrom >= 0)
                {
                    int from = _dragFrom, over = _dragOver;
                    _dragFrom = -1;
                    _dragOver = -1;
                    _pressedCell = -1;
                    Post(() =>
                    {
                        InvalidateCellFrame(from);
                        InvalidateCellFrame(over);
                    });
                    return true;
                }
                if (_rangeActive && _zoomed < 0)
                {
                    Post(ClearRange);
                    return true;
                }
                if (_zoomed >= 0)
                {
                    Post(LeaveZoom);
                    return true;
                }
                return false;

            case Keys.Enter:
                Post(() => ActivateCell(_selected));
                return true;

            case Keys.F2:
                if (_zoomed >= 0) return false;
                Post(() => EditCell(_selected));
                return true;

            case Keys.F5:
                Post(() => CellAt(_selected)?.Reload());
                return true;

            case Keys.Delete:
                if (_zoomed >= 0) return false;
                Post(() =>
                {
                    if (CellAt(_selected)?.Config.IsConfigured == true) ClearCell(_selected);
                });
                return true;

            case Keys.Apps:
                if (_zoomed >= 0) return false;
                Post(() => OpenMenuForCell(_selected));
                return true;

            case Keys.Tab:
                if (_zoomed >= 0) return false;
                Post(() => CycleSelection(+1));
                return true;

            case Keys.Home:
                if (_zoomed >= 0) return false;
                Post(() => JumpSelection(last: false));
                return true;

            case Keys.End:
                if (_zoomed >= 0) return false;
                Post(() => JumpSelection(last: true));
                return true;

            case Keys.Left:
            case Keys.Right:
            case Keys.Up:
            case Keys.Down:
                if (_zoomed >= 0) return false;
                Post(() => MoveSelection(key));
                return true;

            case Keys.F11:
                Post(ToggleFullScreenByUser);
                return true;

        }

        if ((key & Keys.Modifiers) == Keys.Alt && (key & Keys.KeyCode) == Keys.Enter && _zoomed < 0)
        {
            Post(() => EditCell(_selected));
            return true;
        }

        if ((key & Keys.Modifiers) == Keys.Shift && _zoomed < 0)
        {
            var code = key & Keys.KeyCode;
            if (code is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            {
                Post(() => ExtendRangeBy(code));
                return true;
            }
            if (code == Keys.Tab)
            {
                Post(() => CycleSelection(-1));
                return true;
            }
            if (code == Keys.F10)
            {
                Post(() => OpenMenuForCell(_selected));
                return true;
            }
        }

        if ((key & Keys.Modifiers) == (Keys.Control | Keys.Shift) && (key & Keys.KeyCode) == Keys.R)
        {
            Post(() => _ = ReloadAllCellsAsync());
            return true;
        }

        if ((key & Keys.Modifiers) == Keys.Control)
        {
            var code = key & Keys.KeyCode;
            if (code >= Keys.D1 && code <= Keys.D9)
            {
                int slot = code - Keys.D1;
                Post(() =>
                {
                    if (slot < _store.Sets.Count) _ = LoadPresetAsync(_store.Sets[slot]);
                });
                return true;
            }
            if (code == Keys.R)
            {
                Post(() => CellAt(_selected)?.Reload());
                return true;
            }
            if (code == Keys.C && _zoomed < 0)
            {
                Post(() => CopyCell(_selected));
                return true;
            }
            if (code == Keys.V && _zoomed < 0)
            {
                Post(() => PasteCell(_selected));
                return true;
            }
        }

        return false;
    }

    private CellHost? CellAt(int index) => index >= 0 && index < _cells.Count ? _cells[index] : null;

    private void CycleSelection(int delta)
    {
        if (_cells.Count == 0 || _preset is null) return;
        var visible = new List<int>();
        for (int i = 0; i < _cells.Count; i++)
            if (!_preset.IsCovered(i)) visible.Add(i);
        if (visible.Count == 0) return;

        int pos = visible.IndexOf(_selected);
        int nextPos = pos < 0 ? 0 : (pos + delta + visible.Count) % visible.Count;
        SelectSingleCell(visible[nextPos]);
    }

    private void JumpSelection(bool last)
    {
        if (_cells.Count == 0 || _preset is null) return;
        int target = -1;
        if (last)
        {
            for (int i = _cells.Count - 1; i >= 0; i--)
                if (!_preset.IsCovered(i)) { target = i; break; }
        }
        else
        {
            for (int i = 0; i < _cells.Count; i++)
                if (!_preset.IsCovered(i)) { target = i; break; }
        }
        if (target >= 0) SelectSingleCell(target);
    }

    private void SelectSingleCell(int index)
    {
        ClearRange();
        if (index == _selected) return;
        int previous = _selected;
        _selected = index;
        InvalidateCellFrame(previous);
        InvalidateCellFrame(_selected);
    }

    private void OpenMenuForCell(int index)
    {
        var cell = CellAt(index);
        if (cell is null) return;
        var slot = CellSlot(index);
        var screen = PointToScreen(new Point(slot.Left + Math.Min(Scaled(24), slot.Width / 2), slot.Top + Math.Min(Scaled(24), slot.Height / 2)));
        ShowCellMenu(index, screen);
    }

    private void MoveSelection(Keys key)
    {
        if (_cells.Count == 0) return;
        ClearRange();
        int cols = _preset.Columns, rows = _preset.Rows;

        // Step off the edge of the selected cell's whole box, so a merged cell is crossed in one
        // press, and land on whatever shows at that position.
        var box = BoxOf(_selected);
        int r = box.Top, c = box.Left;
        switch (key)
        {
            case Keys.Left: c = box.Left - 1; break;
            case Keys.Right: c = box.Right + 1; break;
            case Keys.Up: r = box.Top - 1; break;
            case Keys.Down: r = box.Bottom + 1; break;
        }
        if (c < 0 || c >= cols || r < 0 || r >= rows) return;

        int next = _preset.OwnerOf(Math.Clamp(r * cols + c, 0, _cells.Count - 1));
        if (next == _selected) return;
        int previous = _selected;
        _selected = next;
        InvalidateCellFrame(previous);
        InvalidateCellFrame(_selected);
    }

    // ------------------------------------------------------------------ range selection, merging

    /// <summary>The block of positions the cell at <paramref name="index"/> occupies.</summary>
    private (int Top, int Left, int Bottom, int Right) BoxOf(int index)
    {
        int cols = Math.Max(1, _preset.Columns);
        var m = _preset.MergeAt(index);
        if (m is not null) return (m.Row, m.Column, m.Bottom, m.Right);
        int r = index / cols, c = index % cols;
        return (r, c, r, c);
    }

    /// <summary>Shift+click: the block from the selected cell to <paramref name="index"/>.</summary>
    private void ExtendRangeTo(int index)
    {
        if (_preset is null || index < 0 || index >= _cells.Count || _zoomed >= 0) return;
        var a = BoxOf(_selected);
        var b = BoxOf(index);
        SetRange(Math.Min(a.Top, b.Top), Math.Min(a.Left, b.Left),
                 Math.Max(a.Bottom, b.Bottom), Math.Max(a.Right, b.Right));
    }

    /// <summary>
    /// Shift+arrow: move the edge away from the selected cell, growing the block past it or
    /// shrinking back toward it, as a spreadsheet does. A step that snapping to a merged cell
    /// would undo is taken again, so the key never seems to do nothing.
    /// </summary>
    private void ExtendRangeBy(Keys arrow)
    {
        if (_preset is null || _cells.Count == 0 || _zoomed >= 0) return;
        int cols = _preset.Columns, rows = _preset.Rows;
        var a = BoxOf(_selected);
        var before = _range ?? a;
        var r = before;

        for (int step = 0; step < Math.Max(cols, rows); step++)
        {
            switch (arrow)
            {
                case Keys.Right: if (r.Left < a.Left) r.Left++; else r.Right++; break;
                case Keys.Left: if (r.Right > a.Right) r.Right--; else r.Left--; break;
                case Keys.Down: if (r.Top < a.Top) r.Top++; else r.Bottom++; break;
                case Keys.Up: if (r.Bottom > a.Bottom) r.Bottom--; else r.Top--; break;
            }
            if (r.Left < 0 || r.Top < 0 || r.Right >= cols || r.Bottom >= rows) return;

            var snapped = _preset.ExpandToMerges(r.Top, r.Left, r.Bottom, r.Right);
            if (snapped != before)
            {
                SetRange(snapped.Top, snapped.Left, snapped.Bottom, snapped.Right);
                return;
            }
        }
    }

    private void SetRange(int top, int left, int bottom, int right)
    {
        var block = _preset.ExpandToMerges(top, left, bottom, right);        // A block that is just the selected cell is no range at all.
        if (block == BoxOf(_selected))
        {
            ClearRange();
            return;
        }
        _range = block;
        _rangeActive = true;
        Invalidate();
    }

    private void ClearRange()
    {
        if (_range is null && !_rangeActive) return;
        _range = null;
        _rangeActive = false;
        Invalidate();
    }

    private bool InRange(int index)
    {
        if (_range is not { } b) return false;
        int cols = Math.Max(1, _preset.Columns);
        int r = index / cols, c = index % cols;
        return r >= b.Top && r <= b.Bottom && c >= b.Left && c <= b.Right;
    }

    /// <summary>
    /// Make the selected block one cell, as a spreadsheet's Merge does. The top-left position is
    /// the one that shows. If it is empty and another cell in the block has content, that content
    /// moves into it first — a spreadsheet would keep only the top-left value, but losing a
    /// configured cell to an empty one is never what was meant. Anything else in the block is
    /// hidden rather than deleted, and comes back when the cell is split again.
    /// </summary>
    private void MergeRange()
    {
        if (_preset is null || _range is not { } b) return;
        if (_zoomed >= 0) ToggleZoom(_zoomed);
        int cols = _preset.Columns;
        int anchor = b.Top * cols + b.Left;

        // What shows in the block now, in reading order: the anchor, then the rest.
        var shown = new List<int>();
        for (int r = b.Top; r <= b.Bottom; r++)
            for (int c = b.Left; c <= b.Right; c++)
            {
                int i = r * cols + c;
                if (!_preset.IsCovered(i)) shown.Add(i);
            }

        // Every configured cell but one ends up hidden, whichever one that is.
        int hidden = Math.Max(0, shown.Count(i => _preset.Cells[i].IsConfigured) - 1);
        if (hidden > 0 && ShowMessage(
                L.T($"합치면 왼쪽 위 칸의 화면만 보입니다.\n나머지 {hidden}개 칸의 화면은 숨겨지며, 셀 나누기를 하면 다시 나타납니다.",
                    $"Only the top-left cell's content shows after merging.\nThe other {hidden} cell(s) are hidden, and come back when you split the cell."),
                L.T("셀 합치기", "Merge cells"), MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
        {
            return;
        }

        if (!_preset.Cells[anchor].IsConfigured)
        {
            int donor = shown.FirstOrDefault(i => i != anchor && _preset.Cells[i].IsConfigured, -1);
            if (donor >= 0) ExchangeHosts(anchor, donor);
        }

        _preset.Merge(b.Top, b.Left, b.Bottom, b.Right);
        foreach (int i in shown)
            if (i != anchor) _cells[i].Park();

        _selected = anchor;
        _hover = -1;
        ClearRange();
        _store.SaveSet(_preset);
        Relayout();
        Invalidate();
        ShowBanner(L.T($"셀 {(b.Bottom - b.Top + 1) * (b.Right - b.Left + 1)}칸을 합쳤습니다",
                       $"Merged {(b.Bottom - b.Top + 1) * (b.Right - b.Left + 1)} cells"));
    }

    /// <summary>Split a merged cell back into its positions and start whatever they held.</summary>
    private async void UnmergeCell(int index)
    {
        if (_preset is null) return;
        var merge = _preset.MergeAt(index);
        if (merge is null) return;
        if (_zoomed >= 0) ToggleZoom(_zoomed);

        int cols = _preset.Columns;
        int anchor = merge.Row * cols + merge.Column;
        _preset.Unmerge(index);
        _store.SaveSet(_preset);
        ClearRange();
        Relayout();
        Invalidate();
        ShowBanner(L.T("셀을 나눴습니다", "Cell split"));

        // Staggered for the same reason a set starts staggered.
        var uncovered = new List<int>();
        for (int r = merge.Row; r <= merge.Bottom; r++)
            for (int c = merge.Column; c <= merge.Right; c++)
            {
                int i = r * cols + c;
                if (i != anchor) uncovered.Add(i);
            }
        try
        {
            await StartCellsAsync(_preset, uncovered, _applyCts?.Token ?? CancellationToken.None, presentEach: true)
                .ConfigureAwait(true);
        }
        catch { /* a cell that fails reports it itself */ }
    }

    // ------------------------------------------------------------------ modes

    private void ActivateCell(int index)
    {
        var cell = CellAt(index);
        if (cell is null) return;
        ClearRange();

        int previous = _selected;
        _selected = index;
        InvalidateCellFrame(previous);
        InvalidateCellFrame(index);

        // An unconfigured cell has nothing to zoom into; go straight to its settings.
        if (!_preset.Cells[index].IsConfigured)
        {
            EditCell(index);
            return;
        }
        bool zoomingIn = _zoomed != index;
        ToggleZoom(index);

        // A cell is zoomed to be used, so hand it the input straight away.
        if (zoomingIn && _zoomed == index) SetInteractive(true);
    }

    /// <summary>Back to the grid from a zoomed cell, leaving input mode on the way.</summary>
    private void LeaveZoom()
    {
        if (_zoomed < 0)
        {
            if (_interactive) SetInteractive(false);
            return;
        }
        ToggleZoom(_zoomed);
        ShowBanner(L.T("격자 보기", "Grid view"));
    }

    private int DragThreshold => Math.Max(SystemInformation.DragSize.Width, Scaled(6));

    /// <summary>
    /// Exchange two cells' places. The hosts are swapped rather than their content: a reparented
    /// window or a live WebView2 only gets new bounds, so rearranging never reloads a cell — the
    /// same trade zooming already makes. Both lists move together to keep
    /// <c>_cells[i].Config</c> and <c>_preset.Cells[i]</c> the same object.
    /// </summary>
    private void SwapCells(int a, int b)
    {
        if (_preset is null || a == b) return;
        if (a < 0 || b < 0 || a >= _cells.Count || b >= _cells.Count) return;

        // Merges belong to positions, so a merged cell keeps its size and only the content moves.
        ExchangeHosts(a, b);
        ClearRange();

        _selected = b;
        _hover = -1;
        _store.SaveSet(_preset);
        Relayout();
        Invalidate();
        UpdateTitle();
        ShowBanner(L.T($"셀 {a + 1} ↔ {b + 1} 자리 교환", $"Swapped cells {a + 1} ↔ {b + 1}"));
    }

    /// <summary>
    /// Trade two positions' hosts and configs together, keeping <c>_cells[i].Config</c> and
    /// <c>_preset.Cells[i]</c> the same object. Nothing is laid out or saved here.
    /// </summary>
    private void ExchangeHosts(int a, int b)
    {
        (_cells[a], _cells[b]) = (_cells[b], _cells[a]);
        (_preset.Cells[a], _preset.Cells[b]) = (_preset.Cells[b], _preset.Cells[a]);
        _cells[a].Index = a;
        _cells[b].Index = b;
    }

    private void ToggleZoom(int index)
    {
        if (index < 0 || index >= _cells.Count) return;
        bool wasInteractive = _interactive;
        if (wasInteractive) SetInteractive(false, publish: false);

        if (_zoomed == index)
        {
            _zoomed = -1;
            if (!S.StartFullScreen) SetFullScreen(false, relayout: false);
        }
        else
        {
            _zoomed = index;
            _selected = index;
            SetFullScreen(true, relayout: false);
        }

        _hover = -1;
        Relayout();
        Invalidate();
        UpdateTitle();

        // Focus must be restored after SetFullScreen / Relayout so it targets the recreated handle.
        if (wasInteractive && _zoomed < 0)
        {
            Activate();
            NativeMethods.ForceFocus(Handle);
        }

        if (_zoomed >= 0) _closeZoomTimer.Start();
        else UpdateCloseZoom();
    }

    private void SetInteractive(bool on, bool publish = true)
    {
        if (on)
        {
            // Input mode is a fullscreen concept; asking for it from the grid zooms first.
            if (_zoomed < 0)
            {
                if (!_preset.Cells[Math.Clamp(_selected, 0, _preset.Cells.Count - 1)].IsConfigured) return;
                ToggleZoom(_selected);
            }
            if (_zoomed < 0) return;
            _pointerEpoch++;
        }

        _interactive = on;
        _hook.MouseCaptureEnabled = !on;

        if (publish)
        {
            Invalidate();
            PublishHitTestMap();
        }

        // Keep-alive goes on in input mode — a zoomed cell is often just left on screen. Only the
        // cell being worked in is told, so it can keep its synthetic keys out of the user's typing.
        var working = on ? CellAt(_zoomed) : null;
        foreach (var cell in _cells) cell.SetTakingInput(cell == working);

        if (on)
        {
            CellAt(_zoomed)?.FocusContent();
            // Nothing is announced over a cell being worked in; clear whatever was showing.
            _bannerTimer.Stop();
            _banner.Visible = false;
        }
        else if (publish)
        {
            // Focus currently sits in another process's window; a plain Focus() will not move it.
            Activate();
            NativeMethods.ForceFocus(Handle);
        }
        if (publish) UpdateTitle();
    }

    /// <summary>
    /// F11 and the menu item both land here, and only here does the choice
    /// stick. <see cref="SetFullScreen"/> itself must stay silent: zooming a cell also goes
    /// fullscreen, and that is a view state, not a preference about how the app should start.
    /// </summary>
    private void ToggleFullScreenByUser()
    {
        SetFullScreen(!_fullScreen);
        S.StartFullScreen = _fullScreen;
        CaptureWindowPlacement();
        _store.SaveSettings();
        ShowBanner(_fullScreen
            ? L.T("전체 화면 — 다음 실행에도 이 상태로 시작합니다", "Full screen — the next start opens this way too")
            : L.T("창 모드 — 다음 실행에도 이 상태로 시작합니다", "Windowed — the next start opens this way too"));
    }

    private void SetFullScreen(bool on, bool relayout = true)
    {
        if (on == _fullScreen) return;

        // WindowState, FormBorderStyle and Bounds each raise Resize, and each Resize would run a
        // whole Relayout — fit zoom pushed to every page, presentation, hit-test map — for a size
        // that is gone a moment later. Hold them back and lay out once, at the final size.
        _deferLayout++;
        try
        {
            ApplyFullScreen(on);
        }
        finally
        {
            _deferLayout--;
        }

        _fullScreen = on;
        if (relayout) Relayout();
    }

    private void ApplyFullScreen(bool on)
    {
        if (on)
        {
            _restoreState = WindowState;
            _restoreBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _restoreBorder = FormBorderStyle;

            var screen = Screen.FromControl(this);
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen.Bounds;
            TopMost = S.TopMostInFullScreen;
        }
        else
        {
            TopMost = false;
            FormBorderStyle = _restoreBorder;
            Bounds = _restoreBounds;
            WindowState = _restoreState;
        }
    }

    /// <summary>Non-zero while <see cref="SetFullScreen"/> is mid-change; see there.</summary>
    private int _deferLayout;

    // ------------------------------------------------------------------ chrome

    private int Scaled(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

    private void BuildBanner()
    {
        _banner.AutoSize = true;
        _banner.Visible = false;
        _banner.BackColor = Color.FromArgb(40, 40, 48);
        _banner.ForeColor = Color.White;
        _banner.Padding = new Padding(14, 8, 14, 8);
        _banner.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        Controls.Add(_banner);

        _bannerTimer.Interval = 2200;
        _bannerTimer.Tick += (_, _) =>
        {
            _bannerTimer.Stop();
            _banner.Visible = false;
        };
    }

    private void ShowBanner(string text)
    {
        // Input mode shows the hosted app and nothing else over it.
        if (_interactive) return;
        _banner.Text = text;
        _banner.Visible = true;
        _banner.BringToFront();
        PositionBanner();
        _bannerTimer.Stop();
        _bannerTimer.Start();
    }

    private void PositionBanner()
    {
        if (!_banner.Visible) return;
        var area = GridArea();
        _banner.Location = new Point(
            area.Left + Math.Max(0, (area.Width - _banner.Width) / 2),
            area.Top + 24);
    }

    private ToolStripLabel _menuHeader = null!;
    private ToolStripMenuItem _labelsItem = null!;
    private ToolStripMenuItem _liveItem = null!;
    private ToolStripMenuItem _rememberViewItem = null!;
    private ToolStripMenuItem _forgetViewItem = null!;
    private ToolStripMenuItem _autoLoginItem = null!;
    private ToolStripMenuItem _retryLoginItem = null!;
    private ToolStripMenuItem _clearLoginItem = null!;

    /// <summary>
    /// The mouse's way out of a zoomed cell, as a browser's fullscreen shows one: a round ✕ at the
    /// top centre that appears only while the pointer is near the top edge, so it never sits over
    /// the page otherwise. A sibling control rather than painting — the form cannot paint over the
    /// hosted window, but a control brought to front sits above it.
    /// </summary>
    private readonly Button _closeZoom = new();
    private readonly ToolTip _closeZoomTip = new();
    /// <summary>
    /// Polls the pointer while a cell is zoomed. The hook cannot help: in input mode it stands
    /// down for the mouse, and it must not touch controls anyway.
    /// </summary>
    private readonly System.Windows.Forms.Timer _closeZoomTimer = new() { Interval = 150 };

    private void BuildCloseZoom()
    {
        _closeZoom.Text = "✕";
        _closeZoom.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
        _closeZoom.FlatStyle = FlatStyle.Flat;
        _closeZoom.FlatAppearance.BorderSize = 0;
        _closeZoom.FlatAppearance.MouseOverBackColor = Color.FromArgb(70, 70, 80);
        _closeZoom.BackColor = Color.FromArgb(40, 40, 48);
        _closeZoom.ForeColor = Color.White;
        _closeZoom.TabStop = false;
        _closeZoom.Visible = false;
        UpdateCloseZoomSize();
        _closeZoom.Click += (_, _) => LeaveZoom();
        _closeZoomTip.SetToolTip(_closeZoom, L.T("격자로 돌아가기 (Esc)", "Back to grid (Esc)"));
        Controls.Add(_closeZoom);

        _closeZoomTimer.Tick += (_, _) => UpdateCloseZoom();
    }

    private void UpdateCloseZoomSize()
    {
        int size = Scaled(48);
        _closeZoom.Size = new Size(size, size);
        var old = _closeZoom.Region;
        using var round = new System.Drawing.Drawing2D.GraphicsPath();
        round.AddEllipse(0, 0, size, size);
        _closeZoom.Region = new Region(round);
        old?.Dispose();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UpdateCloseZoomSize();
        Relayout();
    }

    private void UpdateCloseZoom()
    {
        if (_zoomed < 0)
        {
            _closeZoomTimer.Stop();
            _closeZoom.Visible = false;
            return;
        }

        var area = GridArea();
        var pointer = PointToClient(Cursor.Position);
        int bw = Math.Max(Scaled(320), area.Width / 3);
        var band = new Rectangle(area.Left + (area.Width - bw) / 2, area.Top, bw, Scaled(64));
        var fg = NativeMethods.GetForegroundWindow();
        bool active = fg == Handle || (fg != IntPtr.Zero && NativeMethods.GetAncestor(fg, NativeMethods.GA_ROOT) == Handle);
        bool show = band.Contains(pointer) && active;
        if (show)
        {
            _closeZoom.Location = new Point(area.Left + (area.Width - _closeZoom.Width) / 2, area.Top + Scaled(16));
            if (!_closeZoom.Visible)
            {
                _closeZoom.Visible = true;
                _closeZoom.BringToFront();
            }
        }
        else if (_closeZoom.Visible && !_closeZoom.Bounds.Contains(pointer))
        {
            _closeZoom.Visible = false;
        }
    }

    /// <summary>
    /// Three groups — this cell, the arrangement, the app — with the one destructive cell action
    /// kept apart at the bottom, so it is never the item next to the ones clicked every day.
    /// </summary>
    private void BuildMenu()
    {
        _menu.Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()) { RoundedEdges = false };
        _menu.BackColor = DarkMenuColors.Background;
        _menu.ForeColor = LabelTextColor;
        _menu.ShowImageMargin = false;
        // Room for the tick on "셀 이름표 표시" and "전체 화면".
        _menu.ShowCheckMargin = true;
        _menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            // The menu reads its keys from this thread's queue. If keyboard focus sits in a hosted
            // window (a WebView2 page or a reparented program, both other processes), arrows and
            // Enter would reach that window under the menu instead. View mode gives hosted apps
            // no input anyway, so the form takes focus while the menu is up.
            if (!_interactive)
            {
                ActiveControl = null;
                Focus();
            }
        };
        _menu.Closed += (_, _) => _menuOpen = false;

        _menuHeader = new ToolStripLabel { ForeColor = LabelDimColor, Margin = new Padding(4, 4, 4, 2) };
        _menu.Items.Add(_menuHeader);
        _settingsItem = new ToolStripMenuItem(L.T("셀 설정…", "Cell settings…"), null, (_, _) => EditCell(_menuCell))
        {
            ShortcutKeyDisplayString = "F2",
        };
        _menu.Items.Add(_settingsItem);
        _reloadItem = new ToolStripMenuItem(L.T("새로 고침", "Reload"), null, (_, _) => CellAt(_menuCell)?.Reload())
        {
            ShortcutKeyDisplayString = "F5",
        };
        _menu.Items.Add(_reloadItem);
        _reloadAllItem = new ToolStripMenuItem(L.T("모든 셀 새로 고침", "Reload all cells"), null, (_, _) => _ = ReloadAllCellsAsync())
        {
            ShortcutKeyDisplayString = "Ctrl+Shift+R",
        };
        _menu.Items.Add(_reloadAllItem);
        _resetZoomItem = new ToolStripMenuItem(L.T("배율 원래대로", "Reset zoom"), null, (_, _) => CellAt(_menuCell)?.ResetZoom());
        _menu.Items.Add(_resetZoomItem);
        _liveItem = new ToolStripMenuItem(L.T("격자에서도 실시간 표시", "Live in grid"), null, (_, _) => ToggleLiveInGrid(_menuCell));
        _menu.Items.Add(_liveItem);
        _rememberViewItem = new ToolStripMenuItem(L.T("화면 모양 기억하기…", "Remember page layout…"), null, (_, _) => RememberPageLayout(_menuCell));
        _menu.Items.Add(_rememberViewItem);
        _forgetViewItem = new ToolStripMenuItem(L.T("화면 모양 기억 지우기", "Forget page layout"), null, (_, _) => ForgetPageLayout(_menuCell));
        _menu.Items.Add(_forgetViewItem);
        _autoLoginItem = new ToolStripMenuItem(L.T("자동 로그인 설정…", "Set up automatic sign-in…"), null, (_, _) => SetUpAutoLogin(_menuCell));
        _menu.Items.Add(_autoLoginItem);
        _retryLoginItem = new ToolStripMenuItem(L.T("자동 로그인 다시 시도", "Retry automatic sign-in"), null, (_, _) => CellAt(_menuCell)?.RetryAutoLogin());
        _menu.Items.Add(_retryLoginItem);
        _clearLoginItem = new ToolStripMenuItem(L.T("자동 로그인 지우기", "Remove automatic sign-in"), null, (_, _) => RemoveAutoLogin(_menuCell));
        _menu.Items.Add(_clearLoginItem);
        _adoptUrlItem = new ToolStripMenuItem(L.T("현재 주소를 이 칸의 주소로", "Use current page as this cell's address"), null, (_, _) => AdoptCurrentUrl(_menuCell));
        _menu.Items.Add(_adoptUrlItem);
        _copyItem = new ToolStripMenuItem(L.T("셀 설정 복사", "Copy cell settings"), null, (_, _) => CopyCell(_menuCell))
        {
            ShortcutKeyDisplayString = "Ctrl+C",
        };
        _menu.Items.Add(_copyItem);
        _pasteItem = new ToolStripMenuItem(L.T("셀 설정 붙여넣기", "Paste cell settings"), null, (_, _) => PasteCell(_menuCell))
        {
            ShortcutKeyDisplayString = "Ctrl+V",
        };
        _menu.Items.Add(_pasteItem);
        _restartItem = new ToolStripMenuItem(L.T("셀 다시 시작", "Restart cell"), null, (_, _) => RestartCell(_menuCell));
        _menu.Items.Add(_restartItem);
        _menu.Items.Add(new ToolStripSeparator());
        _mergeItem = new ToolStripMenuItem(L.T("셀 합치기", "Merge cells"), null, (_, _) => MergeRange());
        _menu.Items.Add(_mergeItem);
        _unmergeItem = new ToolStripMenuItem(L.T("셀 나누기", "Split cell"), null, (_, _) => UnmergeCell(_menuCell));
        _menu.Items.Add(_unmergeItem);
        _menu.Items.Add(BuildEditGridMenu());
        _menu.Items.Add(BuildSetMenu());
        _menu.Items.Add(new ToolStripSeparator());
        _fullScreenItem = new ToolStripMenuItem(L.T("전체 화면", "Full screen"), null, (_, _) => ToggleFullScreenByUser())
        {
            ShortcutKeyDisplayString = "F11",
        };
        _menu.Items.Add(_fullScreenItem);
        _menu.Items.Add(BuildSettingsMenu());
        _menu.Items.Add(new ToolStripSeparator());
        _clearItem = new ToolStripMenuItem(L.T("셀 비우기", "Clear cell"), null, (_, _) => ClearCell(_menuCell))
        {
            ForeColor = Color.FromArgb(240, 154, 154),
        };
        _menu.Items.Add(_clearItem);
        _menu.Items.Add(L.T("종료", "Exit"), null, (_, _) => Close());

        foreach (ToolStripItem item in _menu.Items)
            if (item is ToolStripMenuItem m && m.ForeColor == SystemColors.ControlText) m.ForeColor = LabelTextColor;
    }

    /// <summary>
    /// Every set, the open one ticked, each with its Ctrl+N, plus set management and save-as.
    /// Rebuilt on open — sets are added, renamed and reordered underneath this menu.
    /// </summary>
    private ToolStripMenuItem BuildSetMenu()
    {
        var item = new ToolStripMenuItem(L.T("세트 바꾸기", "Switch set")) { ForeColor = LabelTextColor };
        StyleDropDown(item);
        // A placeholder so the arrow shows before the first open fills it.
        item.DropDownItems.Add(new ToolStripMenuItem("…"));
        item.DropDownOpening += (_, _) =>
        {
            item.DropDownItems.Clear();
            var sets = _store.Sets.ToList();
            for (int i = 0; i < sets.Count; i++)
            {
                var set = sets[i];
                var entry = new ToolStripMenuItem($"{set.Name}  ({set.Columns}×{set.Rows})", null,
                    (_, _) => { if (set.Id != _preset?.Id) _ = LoadPresetAsync(set); })
                {
                    Checked = set.Id == _preset?.Id,
                    ShortcutKeyDisplayString = i < 9 ? $"Ctrl+{i + 1}" : string.Empty,
                    ForeColor = LabelTextColor,
                };
                item.DropDownItems.Add(entry);
            }
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(new ToolStripMenuItem(L.T("세트 관리…", "Manage sets…"), null, (_, _) => ManagePresets()) { ForeColor = LabelTextColor });
            item.DropDownItems.Add(new ToolStripMenuItem(L.T("현재 배치를 새 세트로 저장…", "Save layout as new set…"), null, (_, _) => SaveAsNewPreset()) { ForeColor = LabelTextColor });
        };
        return item;
    }

    /// <summary>
    /// Structural grid operations gathered in one submenu: merge, insert/delete row/column,
    /// grid size presets, and reset dragged column/row sizes.
    /// </summary>
    private ToolStripMenuItem BuildEditGridMenu()
    {
        var item = new ToolStripMenuItem(L.T("격자 편집", "Edit grid")) { ForeColor = LabelTextColor };
        StyleDropDown(item);

        _mergeSubItem = new ToolStripMenuItem(L.T("셀 합치기", "Merge cells"), null, (_, _) => MergeRange()) { ForeColor = LabelTextColor };
        var left = new ToolStripMenuItem(L.T("왼쪽에 열 삽입", "Column to the left"), null, (_, _) => InsertColumn(_menuCell, after: false)) { ForeColor = LabelTextColor };
        var right = new ToolStripMenuItem(L.T("오른쪽에 열 삽입", "Column to the right"), null, (_, _) => InsertColumn(_menuCell, after: true)) { ForeColor = LabelTextColor };
        var above = new ToolStripMenuItem(L.T("위에 행 삽입", "Row above"), null, (_, _) => InsertRow(_menuCell, after: false)) { ForeColor = LabelTextColor };
        var below = new ToolStripMenuItem(L.T("아래에 행 삽입", "Row below"), null, (_, _) => InsertRow(_menuCell, after: true)) { ForeColor = LabelTextColor };
        var deleteCol = new ToolStripMenuItem(L.T("이 열 삭제", "This column"), null, (_, _) => DeleteColumn(_menuCell)) { ForeColor = LabelTextColor };
        var deleteRow = new ToolStripMenuItem(L.T("이 행 삭제", "This row"), null, (_, _) => DeleteRow(_menuCell)) { ForeColor = LabelTextColor };
        _resetWeightsItem = new ToolStripMenuItem(L.T("열·행 크기 같게", "Reset column & row sizes"), null, (_, _) => ResetGridWeights()) { ForeColor = LabelTextColor };

        item.DropDownItems.Add(_mergeSubItem);
        item.DropDownItems.Add(new ToolStripSeparator());
        item.DropDownItems.Add(left);
        item.DropDownItems.Add(right);
        item.DropDownItems.Add(above);
        item.DropDownItems.Add(below);
        item.DropDownItems.Add(new ToolStripSeparator());
        item.DropDownItems.Add(deleteCol);
        item.DropDownItems.Add(deleteRow);
        item.DropDownItems.Add(new ToolStripSeparator());
        item.DropDownItems.Add(BuildGridSizeMenu());
        item.DropDownItems.Add(_resetWeightsItem);

        item.DropDownOpening += (_, _) =>
        {
            _mergeSubItem.Enabled = _range is not null;
            _mergeSubItem.Text = _range is not null
                ? L.T("셀 합치기", "Merge cells")
                : L.T("셀 합치기  (Shift+클릭으로 여러 칸 선택)", "Merge cells  (Shift+click to select several)");
            left.Enabled = right.Enabled = _preset.Columns < 12;
            above.Enabled = below.Enabled = _preset.Rows < 12;
            deleteCol.Enabled = _preset.Columns > 1;
            deleteRow.Enabled = _preset.Rows > 1;
            _resetWeightsItem.Enabled = _preset.ColumnWeights.Count > 0 || _preset.RowWeights.Count > 0;
        };
        return item;
    }

    private ToolStripMenuItem BuildSettingsMenu()
    {
        var item = new ToolStripMenuItem(L.T("설정 및 정보", "Settings & info")) { ForeColor = LabelTextColor };
        StyleDropDown(item);
        item.DropDownItems.Add(new ToolStripMenuItem(L.T("환경 설정…", "Wall settings…"), null, (_, _) => ShowWallSettings()) { ForeColor = LabelTextColor });
        _labelsItem = new ToolStripMenuItem(L.T("셀 이름표 표시", "Show cell labels"), null, (_, _) => ToggleCellLabels()) { ForeColor = LabelTextColor };
        item.DropDownItems.Add(_labelsItem);
        item.DropDownItems.Add(BuildLanguageMenu());
        item.DropDownItems.Add(BuildShortcutMenu());
        item.DropDownItems.Add(new ToolStripSeparator());
        item.DropDownItems.Add(new ToolStripMenuItem(
            L.T($"버전 및 업데이트…  (v{AppVersion.Display})", $"Version and updates…  (v{AppVersion.Display})"),
            null,
            (_, _) => ShowUpdateDialog()) { ForeColor = LabelTextColor });
        return item;
    }

    private void ResetGridWeights()
    {
        if (_preset is null) return;
        _preset.ColumnWeights.Clear();
        _preset.RowWeights.Clear();
        _store.SaveSet(_preset);
        Relayout();
        Invalidate();
        ShowBanner(L.T("열·행 크기를 모두 같게 했습니다", "Columns and rows set to equal sizes"));
    }

    /// <summary>The keys there are, for whoever has not learned them yet.</summary>
    private ToolStripMenuItem BuildShortcutMenu()
    {
        var item = new ToolStripMenuItem(L.T("단축키", "Shortcuts")) { ForeColor = LabelTextColor };
        StyleDropDown(item);
        foreach (var (key, what) in new[]
                 {
                     (L.T("클릭 · Enter", "Click · Enter"), L.T("크게 보고 바로 입력", "Zoom in and start typing")),
                     ("Esc", L.T("격자로 돌아가기 · 메뉴 닫기", "Back to grid · close menu")),
                     ("F2", L.T("선택한 셀 설정", "Edit selected cell")),
                     ("F5 / Ctrl+R", L.T("선택한 셀 새로 고침", "Reload selected cell")),
                     ("Ctrl+Shift+R", L.T("모든 셀 새로 고침", "Reload all cells")),
                     ("Ctrl+C / V", L.T("셀 설정 복사 / 붙여넣기", "Copy / paste cell settings")),
                     ("Delete", L.T("선택한 셀 비우기", "Clear selected cell")),
                     (L.T("방향키 · Tab", "Arrows · Tab"), L.T("셀 고르기", "Select a cell")),
                     (L.T("Shift+클릭 · Shift+방향키", "Shift+click · Shift+arrows"), L.T("여러 칸 고르기 (셀 합치기)", "Select several cells (to merge)")),
                     (L.T("칸 사이 틈 끌기", "Drag a gap"), L.T("열 너비 · 행 높이 조정 (두 번 클릭: 같게)", "Resize columns · rows (double-click: equal)")),
                     ("Ctrl+1~9", L.T("세트 바꾸기", "Switch set")),
                     ("F11", L.T("전체 화면", "Full screen")),
                     (L.T("우클릭 · Shift+F10", "Right-click · Shift+F10"), L.T("이 메뉴", "This menu")),
                 })
        {
            item.DropDownItems.Add(new ToolStripMenuItem(what) { ShortcutKeyDisplayString = key, ForeColor = LabelTextColor });
        }
        return item;
    }

    private void StyleDropDown(ToolStripMenuItem item)
    {
        // A submenu draws with its own renderer, not its parent's.
        item.DropDown.Renderer = _menu.Renderer;
        item.DropDown.BackColor = DarkMenuColors.Background;
        if (item.DropDown is ToolStripDropDownMenu dd) { dd.ShowImageMargin = false; dd.ShowCheckMargin = true; }
    }

    /// <summary>
    /// Automatic, Korean or English. Captions are read once as controls are built, so the choice
    /// is saved and applies from the next start rather than switching half the UI now.
    /// </summary>
    private ToolStripMenuItem BuildLanguageMenu()
    {
        var item = new ToolStripMenuItem("언어 / Language") { ForeColor = LabelTextColor };
        StyleDropDown(item);
        foreach (var (code, caption) in new[]
                 {
                     ("", L.T("자동 (Windows 설정)", "Automatic (Windows setting)")),
                     ("ko", "한국어"),
                     ("en", "English"),
                 })
        {
            item.DropDownItems.Add(new ToolStripMenuItem(caption, null, (_, _) => SetLanguage(code))
            {
                Tag = code,
                ForeColor = LabelTextColor,
            });
        }

        // Ticks are refreshed on open, the same as the grid-size menu.
        item.DropDownOpening += (_, _) =>
        {
            string current = (S.Language ?? string.Empty).Trim().ToLowerInvariant();
            if (current is not ("ko" or "en")) current = string.Empty;
            foreach (ToolStripMenuItem entry in item.DropDownItems)
                entry.Checked = (string)entry.Tag! == current;
        };
        return item;
    }

    private void SetLanguage(string code)
    {
        S.Language = code;
        _store.SaveSettings();
        ShowBanner(L.T("다시 시작하면 적용됩니다", "Takes effect after a restart"));
    }

    private void ToggleCellLabels()
    {
        S.ShowCellLabels = !S.ShowCellLabels;
        _store.SaveSettings();
        Relayout();
        Invalidate();
    }

    /// <summary>The menu in the wall's own colours rather than the light system default.</summary>
    private sealed class DarkMenuColors : ProfessionalColorTable
    {
        public static readonly Color Background = Color.FromArgb(35, 35, 41);
        private static readonly Color Border = Color.FromArgb(52, 52, 60);
        private static readonly Color Selected = Color.FromArgb(52, 64, 90);

        public override Color ToolStripDropDownBackground => Background;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Selected;
        public override Color MenuItemSelected => Selected;
        public override Color MenuItemSelectedGradientBegin => Selected;
        public override Color MenuItemSelectedGradientEnd => Selected;
        public override Color MenuItemPressedGradientBegin => Selected;
        public override Color MenuItemPressedGradientEnd => Selected;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Background;
        public override Color CheckBackground => Selected;
        public override Color CheckSelectedBackground => Selected;
        public override Color CheckPressedBackground => Selected;
    }

    /// <summary>
    /// Common shapes, so reshaping the wall does not require the set dialog. Arbitrary sizes up
    /// to 12×12 stay available there.
    /// </summary>
    private ToolStripMenuItem BuildGridSizeMenu()
    {
        var item = new ToolStripMenuItem(L.T("격자 크기", "Grid size"));
        foreach (var (cols, rows) in new[] { (1, 1), (2, 1), (2, 2), (3, 2), (3, 3), (4, 2), (4, 3), (4, 4) })
            item.DropDownItems.Add($"{cols} × {rows}", null, (_, _) => SetGridSize(cols, rows));

        StyleDropDown(item);
        foreach (ToolStripItem entry in item.DropDownItems) entry.ForeColor = LabelTextColor;

        // Ticks are refreshed on open — the open set changes underneath this menu.
        item.DropDownOpening += (_, _) =>
        {
            foreach (ToolStripMenuItem entry in item.DropDownItems)
                entry.Checked = entry.Text == $"{_preset?.Columns} × {_preset?.Rows}";
        };
        return item;
    }

    private void ShowCellMenu(int index, Point screen)
    {
        _menuCell = index;
        // Right-clicking inside the range keeps it, so it can be merged; anywhere else starts over
        // from the cell clicked, as in a spreadsheet.
        if (!InRange(index))
        {
            ClearRange();
            int previous = _selected;
            _selected = index;
            InvalidateCellFrame(previous);
            InvalidateCellFrame(index);
        }

        var host = CellAt(index);
        bool isConfigured = host?.Config.IsConfigured == true;
        bool isBrowser = host?.Config.Kind == CellKind.Browser;
        int browserCount = _preset.Cells.Where((c, i) => c.Kind == CellKind.Browser && !_preset.IsCovered(i)).Count();

        _settingsItem.Text = isConfigured
            ? L.T("셀 설정…", "Cell settings…")
            : L.T("이 칸에 화면 추가…", "Add content…");
        _reloadItem.Available = isBrowser;
        _reloadAllItem.Available = browserCount >= 2;
        _copyItem.Available = isConfigured;
        _pasteItem.Available = _copiedCell is not null;
        _restartItem.Available = isConfigured;
        _clearItem.Available = isConfigured;

        if (_range is { } range)
        {
            int rangeCount = (range.Bottom - range.Top + 1) * (range.Right - range.Left + 1);
            _mergeItem.Available = true;
            _mergeItem.Text = L.T($"선택한 {rangeCount}칸 합치기", $"Merge {rangeCount} cells");
        }
        else
        {
            _mergeItem.Available = false;
        }
        _unmergeItem.Available = _range is null && _preset.MergeAt(index) is not null;

        UpdateAdoptUrlItem(index);
        _labelsItem.Checked = S.ShowCellLabels;
        _fullScreenItem.Checked = _fullScreen;
        _liveItem.Available = isBrowser;
        _liveItem.Checked = host?.Config.LiveInGrid == true;
        _rememberViewItem.Available = isBrowser;
        int viewSteps = isBrowser ? host!.ViewStepCount : 0;
        _forgetViewItem.Available = viewSteps > 0;
        _autoLoginItem.Available = isBrowser;
        bool hasLogin = isBrowser && host!.HasAutoLogin;
        _retryLoginItem.Available = hasLogin && host!.HasLoginFault;
        _clearLoginItem.Available = hasLogin;
        if (hasLogin)
        {
            var user = ShortUser(host!.Config.AutoLogin!.UserName);
            _clearLoginItem.Text = user.Length > 0
                ? L.T($"자동 로그인 지우기  ({user})", $"Remove automatic sign-in  ({user})")
                : L.T("자동 로그인 지우기", "Remove automatic sign-in");
        }
        if (viewSteps > 0)
            _forgetViewItem.Text = L.T($"화면 모양 기억 지우기  ({viewSteps}단계)", $"Forget page layout  ({viewSteps} step{(viewSteps == 1 ? "" : "s")})");

        string name = host is null ? string.Empty : isConfigured ? host.HeaderText : L.T("비어 있음", "Empty");
        if (name.Length > 40) name = name[..40] + "…";
        _menuHeader.Text = L.T($"셀 {index + 1} · {name}", $"Cell {index + 1} · {name}");
        _resetZoomItem.Available = host?.HasUserZoom == true;
        if (host?.HasUserZoom == true)
            _resetZoomItem.Text = L.T($"배율 원래대로  (현재 {host.Config.ZoomScale * 100:0}%)", $"Reset zoom  (now {host.Config.ZoomScale * 100:0}%)");
        _menu.Show(screen);
    }

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// Offer to adopt the address only when there is something to adopt: a browser cell that has
    /// wandered somewhere other than the address it was configured with. Showing the address in
    /// the caption saves opening the settings window to see what would be saved.
    /// </summary>
    private void UpdateAdoptUrlItem(int index)
    {
        var cell = index >= 0 && index < _preset.Cells.Count ? _preset.Cells[index] : null;
        bool drifted = cell is { Kind: CellKind.Browser }
            && !string.IsNullOrWhiteSpace(cell.LastUrl)
            && !string.Equals(cell.LastUrl, cell.Url, StringComparison.OrdinalIgnoreCase);

        _adoptUrlItem.Available = drifted;
        if (!drifted) return;

        var shown = cell!.LastUrl.Length > 60 ? cell.LastUrl[..60] + "…" : cell.LastUrl;
        _adoptUrlItem.Text = L.T($"현재 주소를 이 칸의 주소로  ({shown})", $"Use current page as this cell's address  ({shown})");
    }

    /// <summary>Make where the cell is now the address it is configured with.</summary>
    private void AdoptCurrentUrl(int index)
    {
        if (index < 0 || index >= _preset.Cells.Count) return;
        var cell = _preset.Cells[index];
        if (cell.Kind != CellKind.Browser || string.IsNullOrWhiteSpace(cell.LastUrl)) return;

        cell.Url = cell.LastUrl;
        _store.SaveSet(_preset);
        Invalidate();
        UpdateTitle();
        ShowBanner(L.T($"셀 {index + 1}의 주소를 현재 화면으로 바꿨습니다", $"Cell {index + 1} now uses the current page as its address"));
    }

    private void CopyCell(int index)
    {
        if (_preset is null || index < 0 || index >= _preset.Cells.Count) return;
        var cell = _preset.Cells[index];
        if (!cell.IsConfigured) return;
        _copiedCell = cell.Clone();
        ShowBanner(L.T($"셀 {index + 1} 설정을 복사했습니다", $"Copied cell {index + 1} settings"));
    }

    private async void PasteCell(int index)
    {
        if (_preset is null || _copiedCell is null || index < 0 || index >= _cells.Count) return;
        if (_preset.Cells[index].IsConfigured && ShowMessage(
                L.T($"셀 {index + 1}의 기존 설정을 덮어쓸까요?", $"Replace the current settings of cell {index + 1}?"),
                L.T("셀 설정 붙여넣기", "Paste cell settings"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        var copy = _copiedCell.Clone();
        _preset.Cells[index] = copy;
        _store.SaveSet(_preset);
        PublishHitTestMap();
        UpdateTitle();
        InvalidateCellFrame(index);

        try
        {
            var applying = _cells[index].UpdateConfigAsync(copy);
            ApplyPresentation();
            await applying.ConfigureAwait(true);
            ShowBanner(L.T($"셀 {index + 1}에 설정을 붙여넣었습니다", $"Pasted settings into cell {index + 1}"));
        }
        catch { }
    }

    private async Task ReloadAllCellsAsync()
    {
        if (_preset is null) return;
        var preset = _preset;
        ShowBanner(L.T("모든 브라우저 셀을 순서대로 새로 고침합니다", "Reloading all browser cells…"));
        for (int i = 0; i < _cells.Count; i++)
        {
            if (_closing || !ReferenceEquals(_preset, preset)) return;
            if (i >= preset.Cells.Count || preset.Cells[i].Kind != CellKind.Browser || preset.IsCovered(i)) continue;
            try { _cells[i].Reload(); } catch { }
            try { await Task.Delay(250, _applyCts?.Token ?? CancellationToken.None).ConfigureAwait(true); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void ShowWallSettings()
    {
        bool changed, restartNeeded;
        using (var dialog = new WallSettingsForm(S))
        {
            if (RunModal(() => dialog.ShowDialog(this)) != DialogResult.OK) return;
            changed = dialog.Changed;
            restartNeeded = dialog.RestartNeeded;
        }

        if (!changed) return;
        _store.SaveSettings();

        CellHost.BrowserArguments = S.BrowserArguments();
        CellHost.TrimBrowserMemory = S.BrowserMemorySaver;
        CellHost.StillRefreshMinutes = S.StillRefreshMinutes;
        foreach (var cell in _cells) cell.SyncStillTimer();

        if (_fullScreen) TopMost = S.TopMostInFullScreen;
        Relayout();
        Invalidate();

        ShowBanner(restartNeeded
            ? L.T("환경 설정 저장됨 · 일부 브라우저 옵션은 다시 시작 후 적용됩니다",
                  "Settings saved · browser options take effect after a restart")
            : L.T("환경 설정을 적용했습니다", "Wall settings applied"));
    }

    private async void EditCell(int index)
    {
        if (index < 0 || index >= _cells.Count) return;

        CellConfig updated;
        using (var dialog = new CellSettingsForm(index, _preset.Cells[index]))
        {
            if (RunModal(() => dialog.ShowDialog(this)) != DialogResult.OK) return;
            updated = dialog.Result;
        }

        _preset.Cells[index] = updated;
        _store.SaveSet(_preset);
        // The hook decides "may this press become a drag" from the map's Configured flags.
        PublishHitTestMap();
        UpdateTitle();
        Invalidate();

        try
        {
            var applying = _cells[index].UpdateConfigAsync(updated);
            // The new settings may have turned live-in-grid on or off.
            ApplyPresentation();
            await applying.ConfigureAwait(true);
        }
        catch { }
    }

    /// <summary>
    /// Show the cell its layout: zoom it into input mode, reload it to the shape it loads in, and
    /// record the user's clicks on the page's own view toggles until Esc (see CellHost.ViewMemory).
    /// </summary>
    private void RememberPageLayout(int index)
    {
        var cell = CellAt(index);
        if (cell is null || cell.Config.Kind != CellKind.Browser) return;
        var answer = ShowMessage(
            L.T("이 셀을 크게 열고, 페이지를 처음 열릴 때의 모양으로 다시 불러옵니다.\n\n" +
                "사이트의 '전체 보기', '메뉴 숨기기' 같은 버튼을 평소처럼 누른 다음 Esc를 누르세요.\n" +
                "누른 버튼을 기억해 두었다가 새로 고침하거나 다시 켤 때마다 같은 모양으로 맞춥니다.\n\n" +
                "다른 페이지로 가는 링크와 입력 칸은 기억하지 않습니다. 이미 그 모양이면 다시 누르지 않습니다.",
                "The cell opens full size and the page reloads in the shape it first loads in.\n\n" +
                "Click the site's own buttons such as \"full view\" or \"hide menu\" as you normally would, then press Esc.\n" +
                "Those clicks are remembered and replayed after every reload and restart.\n\n" +
                "Links to other pages and input fields are not recorded. A step already in place is not clicked again."),
            L.T("화면 모양 기억하기", "Remember page layout"),
            MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (answer != DialogResult.OK) return;

        if (_zoomed != index) ActivateCell(index);
        else if (!_interactive) SetInteractive(true);
        if (_zoomed != index || !_interactive) return;
        cell.BeginViewRecording();
    }

    /// <summary>
    /// Show the cell a sign-in: zoom it into input mode and watch the user sign in once, until Esc
    /// (see CellHost.AutoLogin).
    /// </summary>
    private void SetUpAutoLogin(int index)
    {
        var cell = CellAt(index);
        if (cell is null || cell.Config.Kind != CellKind.Browser) return;
        var answer = ShowMessage(
            L.T("이 셀을 크게 엽니다. 평소처럼 아이디와 비밀번호를 넣고 로그인해서, 로그인이 된 것을 확인한 다음 Esc를 누르세요.\n" +
                "이미 로그인되어 있다면 사이트에서 먼저 로그아웃한 뒤 다시 로그인하세요.\n\n" +
                "그다음부터는 이 셀에 로그인 화면이 나오면(프로그램을 다시 켰을 때, 로그인이 풀렸을 때) 같은 방법으로 알아서 로그인합니다. " +
                "같은 사이트를 보여주는 다른 셀들도 이 셀이 로그인하면 함께 원래 화면으로 돌아갑니다.\n\n" +
                "비밀번호는 이 PC의 지금 Windows 사용자만 풀 수 있게 암호화해서 저장합니다.\n" +
                "계정이 잠기지 않도록, 로그인에 실패하면 30분 뒤에 한 번만 다시 해 보고 두 번 실패하면 멈춥니다. 멈춘 셀은 메뉴의 \"자동 로그인 다시 시도\"로 다시 시작합니다.",
                "The cell opens full size. Sign in with your ID and password as usual, check that you are signed in, then press Esc.\n" +
                "If you are already signed in, sign out on the site first, then sign in again.\n\n" +
                "From then on, whenever the sign-in page appears in this cell (after a restart, or when the session ends) it signs in the same way by itself. " +
                "Other cells showing the same site go back to their pages once this cell has signed in.\n\n" +
                "The password is stored encrypted so that only the current Windows user on this PC can read it.\n" +
                "So that the account is not locked, a failed sign-in is tried once more after 30 minutes, and two failures stop it; \"Retry automatic sign-in\" in the cell menu starts it again."),
            L.T("자동 로그인 설정", "Set up automatic sign-in"),
            MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (answer != DialogResult.OK) return;

        if (_zoomed != index) ActivateCell(index);
        else if (!_interactive) SetInteractive(true);
        if (_zoomed != index || !_interactive) return;
        cell.BeginLoginRecording();
    }

    private void RemoveAutoLogin(int index)
    {
        var cell = CellAt(index);
        if (cell is null || !cell.HasAutoLogin) return;
        cell.ClearAutoLogin();
        ShowBanner(L.T($"셀 {index + 1} 자동 로그인을 지웠습니다", $"Cell {index + 1}: automatic sign-in removed"));
    }

    private void ForgetPageLayout(int index)
    {
        var cell = CellAt(index);
        if (cell is null || cell.ViewStepCount == 0) return;
        cell.ClearViewSteps();
        ShowBanner(L.T($"셀 {index + 1} 화면 모양 기억을 지웠습니다", $"Cell {index + 1}: page layout forgotten"));
    }

    private void ToggleLiveInGrid(int index)
    {
        var cell = CellAt(index);
        if (cell is null || cell.Config.Kind != CellKind.Browser) return;
        cell.Config.LiveInGrid = !cell.Config.LiveInGrid;
        _store.SaveSet(_preset);
        ApplyPresentation();
        InvalidateCellFrame(index);
        ShowBanner(cell.Config.LiveInGrid
            ? L.T($"셀 {index + 1} 격자에서도 실시간으로 표시", $"Cell {index + 1} is live in the grid")
            : L.T($"셀 {index + 1} 격자에서는 정지 화면으로 표시", $"Cell {index + 1} shows a still in the grid"));
    }

    private async void RestartCell(int index)
    {
        if (index < 0 || index >= _cells.Count) return;
        try { await _cells[index].ApplyAsync(_preset.Cells[index]).ConfigureAwait(true); }
        catch { }
    }

    private async void ClearCell(int index)
    {
        if (index < 0 || index >= _cells.Count) return;
        if (_preset.Cells[index].IsConfigured && ShowMessage(
                L.T($"셀 {index + 1}의 설정을 비울까요?", $"Clear cell {index + 1}?"),
                L.T("셀 비우기", "Clear cell"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }
        var empty = new CellConfig();
        _preset.Cells[index] = empty;
        _store.SaveSet(_preset);
        PublishHitTestMap();
        try { await _cells[index].ApplyAsync(empty).ConfigureAwait(true); }
        catch { }
        Invalidate();
    }

    /// <summary>
    /// Reshape the open set's grid. Cells keep their (row, column), so growing preserves
    /// everything and shrinking discards only what falls outside the new bounds.
    /// </summary>
    private void SetGridSize(int cols, int rows)
    {
        if (_preset is null) return;
        cols = Math.Clamp(cols, 1, 12);
        rows = Math.Clamp(rows, 1, 12);
        if (cols == _preset.Columns && rows == _preset.Rows)
        {
            return;
        }

        int dropped = ConfiguredCellsOutside(cols, rows);
        if (dropped > 0 && ShowMessage(
                L.T($"격자를 {cols}×{rows}로 줄이면 설정된 셀 {dropped}개가 삭제됩니다.\n계속할까요?",
                    $"Shrinking the grid to {cols}×{rows} deletes {dropped} configured cell(s).\nContinue?"),
                L.T("격자 크기", "Grid size"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        ChangeGrid(() => _preset.Resize(cols, rows), L.T($"격자 {cols}×{rows}", $"Grid {cols}×{rows}"));
    }

    private void InsertColumn(int index, bool after)
    {
        if (_preset is null || index < 0 || _preset.Columns >= 12) return;
        var box = BoxOf(index);
        int at = after ? box.Right + 1 : box.Left;
        ChangeGrid(() => _preset.InsertColumn(at), L.T("열을 삽입했습니다", "Column inserted"));
    }

    private void InsertRow(int index, bool after)
    {
        if (_preset is null || index < 0 || _preset.Rows >= 12) return;
        var box = BoxOf(index);
        int at = after ? box.Bottom + 1 : box.Top;
        ChangeGrid(() => _preset.InsertRow(at), L.T("행을 삽입했습니다", "Row inserted"));
    }

    private void DeleteColumn(int index)
    {
        if (_preset is null || index < 0 || _preset.Columns <= 1) return;
        int cols = _preset.Columns, col = index % cols;
        int lost = Enumerable.Range(0, _preset.Rows).Count(r => _preset.Cells[r * cols + col].IsConfigured);
        if (!ConfirmDelete(lost, L.T("열 삭제", "Delete column"))) return;
        ChangeGrid(() => _preset.DeleteColumn(col), L.T("열을 삭제했습니다", "Column deleted"));
    }

    private void DeleteRow(int index)
    {
        if (_preset is null || index < 0 || _preset.Rows <= 1) return;
        int cols = _preset.Columns, row = index / cols;
        int lost = Enumerable.Range(0, cols).Count(c => _preset.Cells[row * cols + c].IsConfigured);
        if (!ConfirmDelete(lost, L.T("행 삭제", "Delete row"))) return;
        ChangeGrid(() => _preset.DeleteRow(row), L.T("행을 삭제했습니다", "Row deleted"));
    }

    private bool ConfirmDelete(int configured, string title) =>
        configured == 0 || ShowMessage(
            L.T($"설정된 셀 {configured}개가 함께 삭제됩니다.\n계속할까요?",
                $"{configured} configured cell(s) will be deleted with it.\nContinue?"),
            title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

    /// <summary>Apply an insert or delete to the set, then move the running cells to match.</summary>
    private void ChangeGrid(Func<int[]> change, string banner)
    {
        if (_zoomed >= 0) ToggleZoom(_zoomed);
        var wasCovered = Enumerable.Range(0, _cells.Count).Select(_preset.IsCovered).ToArray();
        var map = change();
        ShowBanner(banner);
        _ = RebuildCellsAsync(map, wasCovered);
    }

    /// <summary>Configured cells that a shrink to <paramref name="cols"/>×<paramref name="rows"/> would throw away.</summary>
    private int ConfiguredCellsOutside(int cols, int rows)
    {
        int oldCols = Math.Max(1, _preset.Columns), oldRows = Math.Max(1, _preset.Rows);
        int count = 0;
        for (int r = 0; r < oldRows; r++)
        {
            for (int c = 0; c < oldCols; c++)
            {
                if (r < rows && c < cols) continue;
                int i = r * oldCols + c;
                if (i < _preset.Cells.Count && _preset.Cells[i].IsConfigured) count++;
            }
        }
        return count;
    }

    private void ManagePresets()
    {
        // Remembered so an edit to the open set's dimensions is noticed even when the user
        // dismisses the dialog without pressing "open".
        var openId = _preset.Id;
        int openCols = _preset.Columns, openRows = _preset.Rows;

        GridPreset? chosen;
        DialogResult result;
        using (var dialog = new PresetManagerForm(_store, _preset.Id))
        {
            result = RunModal(() => dialog.ShowDialog(this));
            chosen = dialog.Selected;
        }

        _store.SaveSet(_preset);
        UpdateTitle();

        if (result == DialogResult.OK && chosen is not null && chosen.Id != openId)
        {
            _ = LoadPresetAsync(chosen);
            return;
        }

        var open = _store.Sets.FirstOrDefault(p => p.Id == openId);
        if (open is not null && (open.Columns != openCols || open.Rows != openRows))
            _ = LoadPresetAsync(open);
        else if (open is null)
            _ = LoadPresetAsync(StartingSet());
    }

    private void SaveAsNewPreset()
    {
        var name = Prompt(L.T("새 세트 이름", "New set name"), _preset.Name + L.T(" 사본", " copy"));
        if (string.IsNullOrWhiteSpace(name)) return;

        var copy = _store.Add(_preset.Duplicate(name.Trim()));
        ShowBanner(L.T($"'{copy.Name}' 세트로 저장했습니다", $"Saved as set '{copy.Name}'"));
    }

    private void UpdateTitle()
    {
        string mode = _interactive ? L.T("입력", "input") : _zoomed >= 0 ? L.T("확대", "zoom") : L.T("격자", "grid");
        string cell = _zoomed >= 0 && _zoomed < _cells.Count ? $" · {_cells[_zoomed].HeaderText}" : string.Empty;
        string profile = AppPaths.HasProfile ? $" ({AppPaths.ProfileName})" : string.Empty;
        // Version stays in the title: a wall is usually read over somebody's shoulder, and
        // this is the one place it shows without opening a dialog.
        Text = $"Grid Display {AppVersion.Display}{profile} — {_preset?.Name} [{mode}]{cell}";
    }


    /// <summary>Minimal single-line text prompt; WinForms has no built-in one.</summary>
    private string? Prompt(string caption, string initial)
    {
        using var promptFont = new Font("Segoe UI", 9f);
        using var form = new Form
        {
            Text = caption,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(Scaled(360), Scaled(108)),
            MinimizeBox = false,
            MaximizeBox = false,
            Font = promptFont,
        };
        var box = new TextBox { Text = initial, Bounds = new Rectangle(Scaled(12), Scaled(16), Scaled(336), Scaled(23)) };
        var ok = new Button { Text = L.T("확인", "OK"), DialogResult = DialogResult.OK, Bounds = new Rectangle(Scaled(176), Scaled(62), Scaled(84), Scaled(30)) };
        var cancel = new Button { Text = L.T("취소", "Cancel"), DialogResult = DialogResult.Cancel, Bounds = new Rectangle(Scaled(264), Scaled(62), Scaled(84), Scaled(30)) };
        form.Controls.AddRange(new Control[] { box, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return RunModal(() => form.ShowDialog(this)) == DialogResult.OK ? box.Text : null;
    }

    // ------------------------------------------------------------------ shutdown

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        PublishHitTestMap();
        CaptureWindowPlacement();
        _store.SaveSet(_preset);
        _store.SaveSettings();
        _maintenanceTimer.Stop();
        _closeZoomTimer.Stop();
        _updateTimer.Stop();
        _applyCts?.Cancel();
        _hook.Dispose();

        foreach (var cell in _cells)
        {
            cell.StateChanged -= OnCellStateChanged;
            cell.TitleChanged -= OnCellTitleChanged;
            cell.UserZoomed -= OnCellUserZoom;
            cell.Release();
        }

        // Program cells set to close with the wall end their programs in the background; give
        // them the same 1.5s each used to get one after another, but all at once.
        NativeAppHost.WaitForPendingCloses(TimeSpan.FromSeconds(2));

        _store.SaveSet(_preset);
        base.OnFormClosing(e);
    }

    // ------------------------------------------------------------------ long-run upkeep

    /// <summary>
    /// One slow timer for everything that only matters after days of uptime. Five minutes is
    /// coarse enough to cost nothing and fine enough that the two jobs below never drift far
    /// from the schedule the user asked for.
    /// </summary>
    private void StartMaintenance()
    {
        _maintenanceTimer.Interval = (int)TimeSpan.FromMinutes(5).TotalMilliseconds;
        _maintenanceTimer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;

            if (now - _lastHealthUtc >= HealthMonitor.Interval)
            {
                _lastHealthUtc = now;
                HealthMonitor.Sample($"set '{_preset?.Name}' · {_cells.Count} cells" +
                    string.Empty);
            }

            int hours = S.CellRecycleHours;
            if (hours > 0 && now - _lastRecycleUtc >= TimeSpan.FromHours(hours))
            {
                // Not while anyone is looking closely: a zoomed or interactive cell would blink.
                // Leaving _lastRecycleUtc alone means the next tick tries again — and since it is
                // only set once a pass completes, that holds for a pass cut short half-way too.
                if (!_interactive && _zoomed < 0 && !_recycling) _ = RecycleBrowserCellsAsync();
            }
        };
        _maintenanceTimer.Start();

        HealthMonitor.Sample("startup");
    }

    /// <summary>
    /// Reload every browser cell, staggered. The address is already remembered, so this costs a
    /// redraw and buys back whatever the page accumulated since the last one.
    /// </summary>
    private async Task RecycleBrowserCellsAsync()
    {
        _recycling = true;
        try
        {
            if (await RecyclePassAsync().ConfigureAwait(true)) _lastRecycleUtc = DateTime.UtcNow;
        }
        finally
        {
            _recycling = false;
        }
    }

    /// <summary>One staggered pass; false when it was cut short and should run again.</summary>
    private async Task<bool> RecyclePassAsync()
    {
        // A set switched mid-pass has just loaded fresh; reloading it again would only blink.
        var preset = _preset;
        if (!ReferenceEquals(preset, _recycleSet)) _recycleNext = 0;
        _recycleSet = preset;

        // Resumes where a cut-short pass stopped, so a wall that keeps being zoomed still gets
        // round to its last cells instead of reloading the first ones over and over.
        for (int i = _recycleNext; i < _cells.Count; i++)
        {
            _recycleNext = i;
            if (_closing || _interactive || _zoomed >= 0) return false;
            if (!ReferenceEquals(preset, _preset)) { _recycleNext = 0; return true; }
            if (i >= _preset.Cells.Count || _preset.Cells[i].Kind != CellKind.Browser) continue;
            if (_preset.IsCovered(i)) continue;
            // A cell with its own interval refreshes on that; leave it alone.
            if (_preset.Cells[i].RefreshMinutes > 0) continue;

            try { _cells[i].Reload(); }
            catch { /* a cell that cannot reload reports it itself */ }

            // Same reason the cells start staggered: reloading six pages at once spikes CPU
            // and would stall input for everyone.
            try { await Task.Delay(2000).ConfigureAwait(true); }
            catch { return false; }
        }

        _recycleNext = 0;
        HealthMonitor.Sample("browser cells recycled");
        return true;
    }

    // ------------------------------------------------------------------ updates

    /// <summary>
    /// Watch for a new version in the background. Deliberately quiet: the first look waits a
    /// minute so it never competes with cells coming up, a found update only raises the banner,
    /// and nothing installs until the user presses a button in the dialog — the wall can be
    /// mid-presentation at any moment.
    /// </summary>
    private void StartUpdateWatch()
    {
        _updateTimer.Interval = 60_000;
        _updateTimer.Tick += async (_, _) => await PollForUpdateAsync().ConfigureAwait(true);
        _updateTimer.Start();
    }

    private async Task PollForUpdateAsync()
    {
        // Re-arm long after the first shot. Whether a check is due is UpdateService's decision;
        // this timer only wakes it often enough to notice the interval passing.
        _updateTimer.Interval = 30 * 60_000;
        if (_closing || !_updates.IsCheckDue()) return;
        try
        {
            var result = await _updates.CheckAsync().ConfigureAwait(true);
            if (_closing) return;
            if (result.Status is UpdateStatus.UpToDate or UpdateStatus.Available) _store.SaveSettings();
            if (result.HasUpdate) ShowBanner(L.T($"{result.Message} 우클릭 메뉴 › 버전 및 업데이트", $"{result.Message} Right-click menu › Version and updates"));
        }
        catch
        {
            // Same rule as a failing cell: an update check never takes the wall down with it.
        }
    }

    private void ShowUpdateDialog()
    {
        bool restart;
        using (var dialog = new UpdateForm(S, _updates))
        {
            RunModal(() => dialog.ShowDialog(this));
            if (dialog.SettingsChanged) _store.SaveSettings();
            restart = dialog.RestartRequested;
        }
        // The staged copy is waiting for this process to exit before it copies the new version
        // in and starts it again. Closing saves the set and takes the hooks down on the way.
        if (restart) Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hook.Dispose();
            _bannerTimer.Dispose();
            _updateTimer.Dispose();
            _maintenanceTimer.Dispose();
            _closeZoomTimer.Dispose();
            _closeZoomTip.Dispose();
            _closeZoom.Region?.Dispose();
            _closeZoom.Font?.Dispose();
            _banner.Font?.Dispose();
            _menu.Dispose();
            _store.Dispose();
            _applyCts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
