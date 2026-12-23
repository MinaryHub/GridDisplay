using GridDisplay.Services;
using GridDisplay.Models;

namespace GridDisplay.Forms;

/// <summary>Manage saved sets: create, duplicate, rename, resize the grid, delete, apply.</summary>
public sealed class PresetManagerForm : Form
{
    private readonly SetStore _store;
    private readonly ListBox _list = new() { IntegralHeight = false };
    private readonly TextBox _name = new();
    private readonly NumericUpDown _cols = new() { Minimum = 1, Maximum = 12, Value = 3 };
    private readonly NumericUpDown _rows = new() { Minimum = 1, Maximum = 12, Value = 2 };
    private readonly TextBox _summary = new()
    {
        Multiline = true,
        ReadOnly = true,
        BorderStyle = BorderStyle.None,
        ScrollBars = ScrollBars.Vertical,
        ForeColor = SystemColors.GrayText,
        TabStop = false,
        WordWrap = false,
    };

    /// <summary>
    /// Set while the form is writing to its own controls, so the resulting change events are
    /// recognised as echoes rather than user edits. Both directions must honour it — see
    /// <see cref="LoadSelected"/>.
    /// </summary>
    private bool _loading;

    /// <summary>
    /// A grid resize discards every cell outside the new bounds, and a NumericUpDown raises
    /// ValueChanged on each digit — typing "12" over "3" would pass through 1 column and destroy
    /// four cells on the way. Let the edits settle first, the same way MainForm does.
    /// </summary>
    private readonly System.Windows.Forms.Timer _resizeDebounce = new() { Interval = 600 };
    private GridPreset? _resizeTarget;
    private int _resizeCols, _resizeRows;

    public PresetManagerForm(SetStore store, string? initialSetId = null)
    {
        _store = store;
        Text = L.T("세트 관리", "Manage sets");
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        Font = new Font("Segoe UI", 9f);
        // Every coordinate below is authored at 96 DPI and scaled through S(): the app runs
        // PerMonitorV2, so the font grows with the monitor's scaling while raw pixel bounds do
        // not, and the captions clipped at 150%. Same approach as CellSettingsForm.
        ClientSize = new Size(S(620), S(380));

        _resizeDebounce.Tick += (_, _) => FlushResize();

        _list.Bounds = new Rectangle(S(12), S(12), S(240), S(320));
        _list.SelectedIndexChanged += (_, _) => LoadSelected();
        _list.DoubleClick += (_, _) =>
        {
            if (Selected is null) return;
            DialogResult = DialogResult.OK;
            Close();
        };
        Controls.Add(_list);

        Controls.AddRange(new Control[]
        {
            Button(L.T("새로 만들기", "New"), S(264), S(12), (_, _) => AddPreset()),
            Button(L.T("복제", "Duplicate"), S(264), S(46), (_, _) => DuplicatePreset()),
            Button(L.T("삭제", "Delete"), S(264), S(80), (_, _) => DeletePreset()),
            Button(L.T("▲ 위로", "▲ Move up"), S(264), S(130), (_, _) => MovePreset(-1)),
            Button(L.T("▼ 아래로", "▼ Move down"), S(264), S(164), (_, _) => MovePreset(+1)),
            Button(L.T("가져오기…", "Import…"), S(264), S(214), (_, _) => ImportPresets()),
            Button(L.T("내보내기…", "Export…"), S(264), S(248), (_, _) => ExportPreset()),
        });

        // Alt+Up/Down moves the selected set without leaving the list.
        _list.KeyDown += (_, e) =>
        {
            if (!e.Alt || (e.KeyCode != Keys.Up && e.KeyCode != Keys.Down)) return;
            MovePreset(e.KeyCode == Keys.Up ? -1 : +1);
            e.Handled = e.SuppressKeyPress = true;
        };

        // Caption column wide enough for "Columns"; the Korean captions are one or two glyphs.
        Controls.Add(new Label { Text = L.T("이름", "Name"), Bounds = new Rectangle(S(400), S(15), S(56), S(20)) });
        _name.Bounds = new Rectangle(S(458), S(12), S(150), S(23));
        _name.TextChanged += (_, _) => ApplyEdits();
        Controls.Add(_name);

        Controls.Add(new Label { Text = L.T("열", "Columns"), Bounds = new Rectangle(S(400), S(49), S(56), S(20)) });
        _cols.Bounds = new Rectangle(S(458), S(46), S(52), S(23));
        _cols.ValueChanged += (_, _) => ApplyEdits();
        Controls.Add(_cols);

        Controls.Add(new Label { Text = L.T("행", "Rows"), Bounds = new Rectangle(S(516), S(49), S(38), S(20)) });
        _rows.Bounds = new Rectangle(S(556), S(46), S(52), S(23));
        _rows.ValueChanged += (_, _) => ApplyEdits();
        Controls.Add(_rows);

        _summary.BackColor = BackColor;
        _summary.Bounds = new Rectangle(S(400), S(84), S(208), S(240));
        Controls.Add(_summary);

        var apply = new Button
        {
            Text = L.T("이 세트 열기", "Open this set"),
            DialogResult = DialogResult.OK,
            Bounds = new Rectangle(S(400), S(340), S(116), S(30)),
        };
        var close = new Button
        {
            Text = L.T("닫기", "Close"),
            DialogResult = DialogResult.Cancel,
            Bounds = new Rectangle(S(524), S(340), S(84), S(30)),
        };
        Controls.Add(apply);
        Controls.Add(close);
        AcceptButton = apply;
        CancelButton = close;

        Refill(initialSetId ?? (_store.Sets.Count > 0 ? _store.Sets[0].Id : null));
    }

    /// <summary>The set the user chose to open, when the dialog returns OK.</summary>
    public GridPreset? Selected => _list.SelectedIndex >= 0 && _list.SelectedIndex < _store.Sets.Count
        ? _store.Sets[_list.SelectedIndex]
        : null;

    private Button Button(string text, int x, int y, EventHandler onClick)
    {
        var b = new Button { Text = text, Bounds = new Rectangle(x, y, S(120), S(28)) };
        b.Click += onClick;
        return b;
    }

    private static string RowLabel(GridPreset p) => $"{p.Name}  ({p.Columns}×{p.Rows})";

    private void Refill(string? selectId)
    {
        _loading = true;
        _list.Items.Clear();
        foreach (var p in _store.Sets) _list.Items.Add(RowLabel(p));
        int index = Math.Max(0, _store.Sets.ToList().FindIndex(p => p.Id == selectId));
        if (_list.Items.Count > 0) _list.SelectedIndex = Math.Min(index, _list.Items.Count - 1);
        _loading = false;
        LoadSelected();
    }

    /// <summary>
    /// Pull the selected set into the editor fields.
    ///
    /// The <see cref="_loading"/> guard is what makes renaming work: replacing a row's text in
    /// <see cref="ApplyEdits"/> makes the ListBox re-raise SelectedIndexChanged, which lands
    /// here. Without the guard that wrote <c>_name.Text</c> back on every keystroke, which reset
    /// the caret to the start and left Korean IME composition wedged mid-syllable.
    /// </summary>
    private void LoadSelected()
    {
        if (_loading) return;

        // Moving to another set commits whatever resize the previous one was still waiting on.
        FlushResize();

        var p = Selected;
        if (p is null) return;

        _loading = true;
        _name.Text = p.Name;
        _cols.Value = Math.Clamp(p.Columns, 1, 12);
        _rows.Value = Math.Clamp(p.Rows, 1, 12);
        _loading = false;

        ShowSummary(p);
    }

    private void ShowSummary(GridPreset p) =>
        _summary.Text = string.Join(
            Environment.NewLine,
            p.Cells.Select((c, i) => p.IsCovered(i)
                ? $"{i + 1}. " + L.T($"↳ {p.OwnerOf(i) + 1}번과 합쳐짐", $"↳ merged into {p.OwnerOf(i) + 1}")
                : $"{i + 1}. {Truncate(c.DisplayName, 26)}"));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>
    /// Push the editor fields into the selected set. Deliberately one-way: it refreshes the row
    /// label and the cell summary but never the name or size inputs, because the user is typing
    /// in them.
    /// </summary>
    private void ApplyEdits()
    {
        if (_loading) return;

        var p = Selected;
        if (p is null) return;

        var name = string.IsNullOrWhiteSpace(_name.Text) ? p.Name : _name.Text.Trim();
        if (name != p.Name)
        {
            p.Name = name;
            _edited.Add(p);
        }

        int cols = (int)_cols.Value, rows = (int)_rows.Value;
        if (cols != p.Columns || rows != p.Rows)
        {
            // Remember which set the pending resize belongs to: the user may pick another one
            // before the timer fires, and resizing whatever happens to be selected then would
            // reshape the wrong grid.
            _resizeTarget = p;
            _resizeCols = cols;
            _resizeRows = rows;
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }
        else if (ReferenceEquals(_resizeTarget, p))
        {
            // Back at the original size before the timer fired — nothing left to apply.
            _resizeDebounce.Stop();
            _resizeTarget = null;
        }

        RefreshRow(p);
        ShowSummary(p);
    }

    /// <summary>Repaint one row's label without disturbing the selection or the editor fields.</summary>
    private void RefreshRow(GridPreset p)
    {
        int index = _store.Sets.ToList().IndexOf(p);
        if (index < 0 || index >= _list.Items.Count) return;

        int selected = _list.SelectedIndex;
        _loading = true;
        _list.Items[index] = RowLabel(p);
        // Rewriting an item can drop the selection; put it back before anything reads Selected.
        if (selected >= 0 && _list.SelectedIndex != selected) _list.SelectedIndex = selected;
        _loading = false;
    }

    /// <summary>
    /// Apply a resize that is still waiting on the debounce. Called before anything that reads
    /// or reorders the sets, and before the dialog closes, so a pending edit is never lost.
    /// </summary>
    private void FlushResize()
    {
        _resizeDebounce.Stop();

        var p = _resizeTarget;
        _resizeTarget = null;
        if (p is null) return;
        if (_resizeCols == p.Columns && _resizeRows == p.Rows) return;

        int dropped = CountConfiguredOutside(p, _resizeCols, _resizeRows);
        if (dropped > 0 && MessageBox.Show(
                this,
                L.T($"격자를 {_resizeCols}×{_resizeRows}로 줄이면 설정된 셀 {dropped}개가 삭제됩니다.\n계속할까요?",
                    $"Shrinking the grid to {_resizeCols}×{_resizeRows} deletes {dropped} configured cell(s).\nContinue?"),
                L.T("격자 크기", "Grid size"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            if (ReferenceEquals(p, Selected))
            {
                _loading = true;
                _cols.Value = Math.Clamp(p.Columns, 1, 12);
                _rows.Value = Math.Clamp(p.Rows, 1, 12);
                _loading = false;
            }
            return;
        }

        p.Resize(_resizeCols, _resizeRows);
        _edited.Add(p);
        RefreshRow(p);
        if (ReferenceEquals(p, Selected)) ShowSummary(p);
    }

    private static int CountConfiguredOutside(GridPreset p, int cols, int rows)
    {
        int oldCols = Math.Max(1, p.Columns), oldRows = Math.Max(1, p.Rows);
        int count = 0;
        for (int r = 0; r < oldRows; r++)
        {
            for (int c = 0; c < oldCols; c++)
            {
                if (r < rows && c < cols) continue;
                int i = r * oldCols + c;
                if (i < p.Cells.Count && p.Cells[i].IsConfigured) count++;
            }
        }
        return count;
    }

    private void AddPreset()
    {
        FlushResize();
        var p = GridPreset.CreateDefault();
        p.Name = L.T($"세트 {_store.Sets.Count + 1}", $"Set {_store.Sets.Count + 1}");
        _store.Add(p);
        Refill(p.Id);
    }

    private void DuplicatePreset()
    {
        FlushResize();
        var p = Selected;
        if (p is null) return;
        var copy = p.Duplicate(p.Name + L.T(" 사본", " copy"));
        _store.Add(copy);
        Refill(copy.Id);
    }

    private void MovePreset(int delta)
    {
        FlushResize();
        var p = Selected;
        if (p is null) return;
        if (_store.Move(p, delta)) Refill(p.Id);
        _list.Focus();
    }

    private void DeletePreset()
    {
        FlushResize();
        var p = Selected;
        if (p is null) return;
        if (_store.Sets.Count <= 1)
        {
            MessageBox.Show(this, L.T("마지막 세트는 삭제할 수 없습니다.", "The last set cannot be deleted."), L.T("확인", "GridDisplay"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, L.T($"'{p.Name}' 세트를 삭제할까요?", $"Delete the set '{p.Name}'?"), L.T("삭제", "Delete"), MessageBoxButtons.YesNo, MessageBoxIcon.Question)
            != DialogResult.Yes) return;

        _store.Delete(p);
        Refill(_store.Sets.Count > 0 ? _store.Sets[0].Id : null);
    }

    private static readonly System.Text.Json.JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private void ExportPreset()
    {
        FlushResize();
        var p = Selected;
        if (p is null) return;

        using var dlg = new SaveFileDialog
        {
            Title = L.T("세트 내보내기", "Export set"),
            Filter = L.T("세트 파일 (*.json)|*.json|모든 파일 (*.*)|*.*", "Set files (*.json)|*.json|All files (*.*)|*.*"),
            FileName = SetStore.SafeFileName(p.Name) + ".json",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(p, ExportJsonOptions);
            File.WriteAllText(dlg.FileName, json, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                L.T($"세트를 내보내지 못했습니다: {ex.Message}", $"Could not export the set: {ex.Message}"),
                L.T("세트 내보내기", "Export set"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void ImportPresets()
    {
        FlushResize();
        using var dlg = new OpenFileDialog
        {
            Title = L.T("세트 가져오기", "Import sets"),
            Filter = L.T("세트 파일 (*.json)|*.json|모든 파일 (*.*)|*.*", "Set files (*.json)|*.json|All files (*.*)|*.*"),
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string? lastId = null;
        var failed = new List<string>();
        foreach (var path in dlg.FileNames)
        {
            try
            {
                var set = System.Text.Json.JsonSerializer.Deserialize<GridPreset>(File.ReadAllText(path), ExportJsonOptions);
                if (set is null)
                {
                    failed.Add(Path.GetFileName(path));
                    continue;
                }
                set.Id = Guid.NewGuid().ToString("N");
                if (string.IsNullOrWhiteSpace(set.Name)) set.Name = Path.GetFileNameWithoutExtension(path);
                set.Normalize();
                _store.Add(set);
                lastId = set.Id;
            }
            catch
            {
                failed.Add(Path.GetFileName(path));
            }
        }

        if (lastId is not null) Refill(lastId);
        if (failed.Count > 0)
        {
            MessageBox.Show(
                this,
                L.T($"다음 파일을 읽지 못했습니다:\n{string.Join("\n", failed)}",
                    $"Could not read the following file(s):\n{string.Join("\n", failed)}"),
                L.T("세트 가져오기", "Import sets"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    /// <summary>A pending resize must survive the dialog closing, however it is dismissed.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        FlushResize();

        // Renames and resizes change the set in memory only. The main window saves the set it
        // has open, so an edit to any *other* set used to be lost at the next restart. A set
        // deleted after being edited is no longer listed and is skipped.
        foreach (var p in _edited)
            if (_store.Sets.Contains(p)) _store.SaveSet(p);
        _edited.Clear();

        base.OnFormClosing(e);
    }

    /// <summary>Sets renamed or resized in this dialog, written when it closes.</summary>
    private readonly HashSet<GridPreset> _edited = new(ReferenceEqualityComparer.Instance);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _resizeDebounce.Dispose();
        base.Dispose(disposing);
    }

    private int S(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);
}
