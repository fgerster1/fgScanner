using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FgScanner.App.Services;
using FgScanner.Core.Index;
using FgScanner.Data;
using FgScanner.Ocr;
using FgScanner.Scanning.Capture;
using Microsoft.Win32;
using Serilog;

namespace FgScanner.App.Views;

/// <summary>Entry grid + commit for one group: rows, pending values for the next scan, trash, missed pages.</summary>
public sealed partial class GroupDetailViewModel : ObservableObject
{
    private readonly GroupService _groupService;
    private readonly ProfileService _profileService;
    private readonly IndexingService _indexingService;
    private readonly TrashService _trashService;
    private readonly ActiveGroupStore _activeGroup;
    private readonly PageEditingToolset _toolset;

    /// <summary>Undo/redo for edits and reorders in this group (deletions excluded — they go to Trash).</summary>
    public UndoRedoService UndoRedo { get; } = new();

    public GroupDetailViewModel(
        Group group,
        GroupService groupService,
        ProfileService profileService,
        IndexingService indexingService,
        TrashService trashService,
        ActiveGroupStore activeGroup,
        PageEditingToolset toolset)
    {
        Group = group;
        _groupService = groupService;
        _profileService = profileService;
        _indexingService = indexingService;
        _trashService = trashService;
        _activeGroup = activeGroup;
        _toolset = toolset;
        // Set here, not as an initializer: the viewer's "OCR this page" calls back into this instance.
        ShowOcrViewer = (rows, start) => Dialogs.OcrViewerWindow.ShowModal(rows, start, OcrPageAsync);
        UndoRedo.Changed += () =>
        {
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        };
    }

    public Group Group { get; }

    /// <summary>The app settings store, for views that remember their own sizes.</summary>
    public AppSettingsService Settings => _toolset.Settings;

    /// <summary>Exposed the way <see cref="Settings"/> is, so a send can be walked without a window.</summary>
    public EmailSender Email => _toolset.Email;

    public ObservableCollection<DocumentRow> Rows { get; } = [];

    /// <summary>Field editors for "values for the next scan" (pre-scan entry, PLAN §5.4). Row-scoped only — a batch field belongs to <see cref="BatchFields"/> instead.</summary>
    public ObservableCollection<PendingFieldEditor> PendingFields { get; } = [];

    /// <summary>
    /// Editors for this group's batch-scoped fields (Phase 19) — answered once per group, not once
    /// per page. Reuses PendingFieldEditor: it already does the "one editor per field" job; only
    /// what happens when a value changes differs (persisted to Group.BatchFieldsJson, not queued
    /// for the next scan).
    /// </summary>
    public ObservableCollection<PendingFieldEditor> BatchFields { get; } = [];

    public IReadOnlyList<FieldDefinition> Fields { get; private set; } = [];

    [ObservableProperty]
    private DocumentRow? _selectedRow;

    /// <summary>Multi-selection from the grid (kept in sync by the view) for apply-to-selected edits.</summary>
    public ObservableCollection<DocumentRow> SelectedRows { get; } = [];

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _validationSummary = "";

    /// <summary>
    /// Set when this group is pinned to an older field layout than its profile's newest. Empty
    /// otherwise. A group created before its fields were defined resolves zero of them and renders
    /// an empty pane; saying nothing leaves the user to conclude the feature is broken.
    /// </summary>
    [ObservableProperty]
    private string _schemaNotice = "";

    public event Action? SchemaLoaded;

    /// <summary>
    /// Re-reads the field definitions and the schema notice for a group that is already open,
    /// after the profile was edited in Settings (SPEC-2026-004 §04 row 9).
    ///
    /// It deliberately does NOT reload the rows: nothing about a profile change alters a page,
    /// and reloading would discard an edit in progress. Values the operator has typed for the
    /// next scan are carried across by field name, because rebuilding the editors is otherwise
    /// indistinguishable — to the operator — from the app quietly throwing their typing away.
    /// </summary>
    public async Task RefreshSchemaAsync()
    {
        var typedRow = PendingFields.ToDictionary(p => p.Field.Name, p => p.Value, StringComparer.Ordinal);
        var typedBatch = BatchFields.ToDictionary(p => p.Field.Name, p => p.Value, StringComparer.Ordinal);

        await LoadSchemaAsync();
        BuildFieldEditors(typedRow, typedBatch);

        var dropped = typedRow.Count(v =>
            !string.IsNullOrEmpty(v.Value) && PendingFields.All(p => p.Field.Name != v.Key));
        if (dropped > 0)
        {
            StatusText = dropped == 1
                ? "Field layout reloaded — 1 typed value was dropped; its field no longer exists."
                : $"Field layout reloaded — {dropped} typed values were dropped; their fields no longer exist.";
        }

        SchemaLoaded?.Invoke();
        PushPendingValues();
    }

    private async Task LoadSchemaAsync()
    {
        Fields = [];
        SchemaNotice = "";
        if (Group.ProfileId is not null)
        {
            var schema = await _profileService.GetSchemaAsync(Group.ProfileId.Value, Group.SchemaVersion);
            Fields = schema.Fields;

            var latest = await _profileService.GetLatestSchemaAsync(Group.ProfileId.Value);
            if (latest.Version != Group.SchemaVersion)
            {
                SchemaNotice = Fields.Count == 0
                    ? $"This group uses field layout v{Group.SchemaVersion}, which has no fields. "
                        + $"\"{Group.Profile?.Name ?? "The profile"}\" now defines {latest.Fields.Count}."
                    : $"This group uses field layout v{Group.SchemaVersion}; "
                        + $"\"{Group.Profile?.Name ?? "the profile"}\" is on v{latest.Version}.";
            }
        }
    }

    /// <summary>
    /// Rebuilds the pre-scan and batch editors from <see cref="Fields"/>. Passing the values the
    /// previous editors held carries them over by name; passing null is a fresh load.
    ///
    /// Batch defaults are NOT re-expanded here. They are expanded once, when the group is created,
    /// so that $(user) and $(today) record who was at the scanner and when — re-running the token
    /// expander would rewrite that as whoever opened the group later.
    /// </summary>
    private void BuildFieldEditors(
        Dictionary<string, string?>? typedRow, Dictionary<string, string?>? typedBatch)
    {
        foreach (var stale in PendingFields)
        {
            stale.PropertyChanged -= OnPendingFieldChanged;
        }

        PendingFields.Clear();
        // NoteState is owned by the annotated capture sequence: pending values persist across scans,
        // so one typed here stamped every later sheet (SPEC-2026-009 AC-1f).
        foreach (var field in Fields.Where(f => f.Scope != FieldScope.Batch && !IsNoteState(f.Name)))
        {
            var editor = new PendingFieldEditor(field);
            if (typedRow?.TryGetValue(field.Name, out var carried) == true)
            {
                editor.Value = carried;
            }

            editor.PropertyChanged += OnPendingFieldChanged;
            PendingFields.Add(editor);
        }

        foreach (var stale in BatchFields)
        {
            stale.PropertyChanged -= OnBatchFieldChanged;
        }

        BatchFields.Clear();
        var batchBag = JsonSerializer.Deserialize<Dictionary<string, string?>>(Group.BatchFieldsJson) ?? [];
        foreach (var field in Fields.Where(f => f.Scope == FieldScope.Batch))
        {
            var value = typedBatch is not null && typedBatch.TryGetValue(field.Name, out var carried)
                ? carried
                : batchBag.GetValueOrDefault(field.Name);
            var editor = new PendingFieldEditor(field) { Value = value };
            editor.PropertyChanged += OnBatchFieldChanged;
            BatchFields.Add(editor);
        }
    }

    private static bool IsNoteState(string fieldName) =>
        string.Equals(fieldName, "NoteState", StringComparison.OrdinalIgnoreCase);

    public async Task LoadAsync()
    {
        await LoadSchemaAsync();
        BuildFieldEditors(null, null);

        await ReloadRowsAsync();
        SchemaLoaded?.Invoke();
        PushPendingValues();

        // Files from an "Open with FG Scanner" launch land in the first group the user opens.
        if (_activeGroup.PendingOpenFiles is { Count: > 0 } openFiles)
        {
            _activeGroup.PendingOpenFiles = null;
            await ImportFilePathsAsync(openFiles);
        }
    }

    /// <summary>
    /// Raised before a reload replaces the rows, so the record editor can commit the box being typed
    /// in: OCR and AI reload on finishing, and the rebound form would refresh the box from the new
    /// row and throw the half-typed text away (Revision C C6).
    /// </summary>
    public event Action? ReloadStarting;

    public Task ReloadRowsAsync()
    {
        Task<Task> start;
        Task reload;
        lock (_writeLock)
        {
            // Recorded before it runs: its first steps run on this call, and a reload started from
            // inside them (the grid's reset) must chain after this one, not beside it (Revision C C7).
            var previous = _reload;
            start = new Task<Task>(() => ReloadAfterAsync(previous));
            reload = _reload = start.Unwrap();
        }

        start.RunSynchronously();
        return reload;
    }

    private async Task ReloadAfterAsync(Task previous)
    {
        try
        {
            await previous;
        }
        catch (Exception)
        {
            // Already seen by that reload's own caller; this one still runs.
        }

        // A row reloaded before its queued write lands shows the old value (Revision B B3). The box
        // being typed in is committed, and committed again after each wait, until nothing is
        // queued: the clear then follows with no await between, so nothing typed meanwhile can be
        // refreshed away (Revision C C6, Revision D D1).
        while (true)
        {
            ReloadStarting?.Invoke();
            lock (_writeLock)
            {
                if (!_draining && _pendingWrites.Count == 0)
                {
                    break;
                }
            }

            await FlushRowWritesAsync(retryFailed: false);
        }

        await ReloadRowsCoreAsync();
    }

    private async Task ReloadRowsCoreAsync()
    {
        // Captured before the clear: the grid drops its selection the moment its items reset, and
        // WPF writes that back into SelectedRow and SelectedRows. Background OCR and AI batches
        // reload on completion, so without this a Ctrl-selection vanished mid-task and the next
        // Email — where no selection means the whole group — sent every page.
        var selectedPages = SelectedRows.Select(r => r.PageId).ToHashSet();
        var focusedPage = SelectedRow?.PageId;
        Rows.Clear();
        var pages = await _groupService.GetPagesAsync(Group.Id);
        // Read stored values straight from the documents, keyed by id. Sourcing them from the
        // export projection skipped blank-flagged rows entirely (BUG-3).
        var storedValues = await _indexingService.GetStoredFieldValuesAsync(Group.Id);
        // A batch field has no entry in the document's own JSON — it lives only in the group's
        // bag (Entities.cs). Merging with the same helper the exporter uses means the grid and
        // the export agree by construction: what an operator sees is what index.csv gets.
        var batchValues = JsonSerializer.Deserialize<Dictionary<string, string?>>(Group.BatchFieldsJson) ?? [];
        var indexFields = Fields
            .Select(f => f.ToIndexFieldDef())
            .ToList();
        // A failed write is still the operator's value: shown from the database instead, the screen
        // said it was gone, and nothing told them otherwise (Revision C C2).
        Dictionary<Guid, Dictionary<string, string?>> unsaved;
        lock (_writeLock)
        {
            unsaved = _failedWrites.ToDictionary(kv => kv.Key, kv => new Dictionary<string, string?>(kv.Value, StringComparer.OrdinalIgnoreCase));
        }

        var sequence = 0;
        foreach (var page in pages)
        {
            sequence++;
            var values = new RowValues(Fields);
            var documentValues = storedValues.TryGetValue(page.DocumentId, out var stored)
                ? stored
                : new Dictionary<string, string?>();
            var effective = BatchFieldMerge.Effective(indexFields, batchValues, documentValues);
            if (unsaved.TryGetValue(page.DocumentId, out var typed))
            {
                var shown = new Dictionary<string, string?>(effective, StringComparer.OrdinalIgnoreCase);
                foreach (var (field, value) in typed)
                {
                    shown[field] = value;
                }

                effective = shown;
            }

            values.Load(effective);

            var documentRow = new DocumentRow
            {
                DocumentId = page.DocumentId,
                PageId = page.Id,
                Sequence = sequence,
                ImageName = page.FileName,
                ImagePath = Path.Combine(Group.DirectoryPath, page.FileName),
                Folder = Group.DirectoryPath,
                OcrStatus = FormatOcrStatus(page),
                OcrState = page.OcrStatus,
                IsBlank = page.IsBlank,
                AiStatus = page.AiStatus.ToString(),
                OcrText = page.OcrText,
                AiDescription = page.AiDescription,
                Values = values,
            };
            values.ValueChanged += field => PersistRow(documentRow, field);
            Rows.Add(documentRow);
        }

        RestoreSelection(selectedPages, focusedPage);
        StatusText = UnsavedFailure() is { } failure
            ? $"Save failed: {failure.Message} — press Save to try again."
            : Group.State == GroupState.Committed
                ? $"{Rows.Count} page(s) · Committed."
                : $"{Rows.Count} page(s) · Open — not committed yet.";
    }

    /// <summary>The failure behind a value not yet in the database, if one is waiting to be retried.</summary>
    private Exception? UnsavedFailure()
    {
        lock (_writeLock)
        {
            return (_failedWrites.Count > 0 ? _lastWriteFailure : null)
                ?? (_reexportOwed ? _lastWriteFailure : null)
                ?? _batchFailure;
        }
    }

    /// <summary>
    /// Raised after a reload with the rows that were selected before it, now as the new instances,
    /// so the view can put them back into the grid's multi-selection. SelectedRow is set first,
    /// because setting a selector's SelectedItem replaces the whole selection.
    /// </summary>
    public event Action<IReadOnlyList<DocumentRow>>? SelectionRestored;

    private void RestoreSelection(HashSet<Guid> selectedPages, Guid? focusedPage)
    {
        var restored = Rows.Where(r => selectedPages.Contains(r.PageId)).ToList();
        if (focusedPage is { } focused && Rows.FirstOrDefault(r => r.PageId == focused) is { } row)
        {
            SelectedRow = row;
        }

        SelectedRows.Clear();
        foreach (var kept in restored)
        {
            SelectedRows.Add(kept);
        }

        if (restored.Count > 0)
        {
            SelectionRestored?.Invoke(restored);
        }
    }

    /// <summary>
    /// Moves this group onto its profile's newest field layout. Offered rather than performed
    /// silently: the new layout's required fields land on rows that were filled under the old one,
    /// so the user is told how many rows that affects before agreeing.
    /// </summary>
    [RelayCommand]
    private async Task UseLatestFieldLayoutAsync()
    {
        if (Group.ProfileId is null)
        {
            return;
        }

        try
        {
            var latest = await _profileService.GetLatestSchemaAsync(Group.ProfileId.Value);
            var required = latest.Fields.Count(f => f.Required);
            var warning = required > 0 && Rows.Count > 0
                ? $"\n\n{required} of them are required, so the {Rows.Count} existing row(s) will "
                    + "need values before this group can be committed. Fill them in one step with "
                    + "\"Apply to all rows\"."
                : "";

            // A field the new layout made batch-scoped stops being read from the rows, so saying
            // only "values are kept" would be a half-truth about where they went.
            var becomingBatch = latest.Fields
                .Where(f => f.Scope == FieldScope.Batch)
                .Where(f => Fields.FirstOrDefault(c =>
                    string.Equals(c.Name, f.Name, StringComparison.OrdinalIgnoreCase))?.Scope != FieldScope.Batch)
                .Select(f => f.Name)
                .ToList();
            var scopeNote = becomingBatch.Count == 0
                ? "\n\nValues already entered are kept."
                : $"\n\nValues already entered are kept, except that {string.Join(", ", becomingBatch)} "
                    + $"become box-level value{(becomingBatch.Count == 1 ? "" : "s")} for the whole group, "
                    + "entered once in the Batch values panel. The first value already on a row is "
                    + "carried up there — check it before committing.";
            var answer = System.Windows.MessageBox.Show(
                $"Move this group from field layout v{Group.SchemaVersion} to v{latest.Version} "
                    + $"({latest.Fields.Count} field(s))?{warning}{scopeNote}",
                "Use latest field layout",
                System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Question);
            if (answer != System.Windows.MessageBoxResult.OK)
            {
                return;
            }

            await _groupService.UpgradeSchemaVersionAsync(Group.Id, latest.Version);
            Group.SchemaVersion = latest.Version;
            // The upgrade may have seeded the group's bag, and this view model holds its own Group
            // instance — reloading without re-reading it would show an empty Batch values panel.
            if (await _groupService.FindAsync(Group.Id) is { } refreshed)
            {
                Group.BatchFieldsJson = refreshed.BatchFieldsJson;
            }

            await LoadAsync();
            StatusText = $"Now using field layout v{latest.Version}.";
        }
        catch (InvalidOperationException ex)
        {
            StatusText = $"Could not change the field layout: {ex.Message}";
        }
    }

    /// <summary>
    /// Writes the values typed above onto every row that does not already have one. This is the
    /// way out for pages scanned before the fields existed — the pre-scan values only ever reach
    /// pages adopted afterwards.
    /// </summary>
    [RelayCommand]
    private async Task ApplyValuesToAllRowsAsync()
    {
        var values = PendingFields
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .ToDictionary(p => p.Field.Name, p => (string?)p.Value);
        if (values.Count == 0)
        {
            StatusText = "Type a value above first, then apply it to the rows.";
            return;
        }

        if (Rows.Count == 0)
        {
            StatusText = "This group has no pages yet — these values will apply to the next scan.";
            return;
        }

        try
        {
            var answer = System.Windows.MessageBox.Show(
                $"Apply {values.Count} value(s) to the {Rows.Count} row(s) in this group?\n\n"
                    + "Rows that already have a value keep it.",
                "Apply to all rows",
                System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Question);
            if (answer != System.Windows.MessageBoxResult.OK)
            {
                return;
            }

            // Fills blanks only, so a queued or failed blank landing afterwards would erase the fill
            // (Revision D D2): everything is saved first, and nothing is filled while a save fails.
            if ((await FlushRowWritesAsync()).Failure is { } unsaved)
            {
                StatusText = $"Could not apply those values: {unsaved.Message} — a value could not be saved; press Save first.";
                return;
            }

            var filled = await _indexingService.ApplyValuesToAllAsync(Group.Id, values, overwrite: false);
            await ReloadRowsAsync();
            StatusText = filled == 0
                ? "Every row already had a value for those fields."
                : $"Filled {filled} row(s).";
        }
        catch (InvalidOperationException ex)
        {
            StatusText = $"Could not apply those values: {ex.Message}";
        }
    }

    /// <summary>
    /// Opens the selected page full size, with the rest of the group a key away. Modal, like every
    /// other dialog here: the grid underneath would be re-sorted or reloaded by an edit while the
    /// viewer held references to its rows.
    /// </summary>
    [RelayCommand]
    private void OpenPageViewer()
    {
        if (Rows.Count == 0)
        {
            return;
        }

        var start = SelectedRow is null ? 0 : Rows.IndexOf(SelectedRow);
        var shown = Rows.ToList();
        var landed = ShowPageViewer([.. shown.Select(r => r.ImagePath)], start);

        // The grid follows the viewer, so closing on page 7 does not drop the user back on page 1.
        if (landed >= 0 && landed < shown.Count)
        {
            SelectedRow = Rows.FirstOrDefault(r => r.DocumentId == shown[landed].DocumentId) ?? shown[landed];
        }
    }

    /// <summary>
    /// Shows the viewer over these paths from a start index and returns the index it closed on.
    /// Replaceable so the viewer's effect on the grid can be tested without a window.
    /// </summary>
    public Func<IReadOnlyList<string>, int, int> ShowPageViewer { get; set; } = Dialogs.PageViewerWindow.ShowModal;

    /// <summary>
    /// Opens the selected page beside its OCR text (SPEC-2026-009 §08-5), with the rest of the group a
    /// key away; the grid follows the page it closed on, as it does for the page viewer.
    /// </summary>
    [RelayCommand]
    private void OpenOcrViewer()
    {
        if (Rows.Count == 0)
        {
            return;
        }

        var start = SelectedRow is null ? 0 : Rows.IndexOf(SelectedRow);
        var shown = Rows.ToList();
        var landed = ShowOcrViewer(shown, Math.Max(0, start));
        if (landed >= 0 && landed < shown.Count)
        {
            SelectedRow = Rows.FirstOrDefault(r => r.DocumentId == shown[landed].DocumentId) ?? shown[landed];
        }
    }

    /// <summary>Replaceable so View OCR's effect on the grid can be tested without a window.</summary>
    public Func<IReadOnlyList<DocumentRow>, int, int> ShowOcrViewer { get; set; }

    /// <summary>
    /// Opens the record editor on the selected page. Modal for the viewer's reason: the editor works
    /// on this view model's rows, and a second surface editing them at once would show stale values.
    /// </summary>
    [RelayCommand]
    private void OpenRecordEditor()
    {
        // The editor subscribes to this view model; once its window closes it must stop following it.
        using var editor = new RecordEditorViewModel(this);
        ShowRecordEditor(editor);

        // The grid follows the editor, so closing on page 7 does not drop the user back on page 1.
        // By id, not by instance: a reload while the editor was open replaced every row.
        if (editor.CurrentDocumentId is { } documentId)
        {
            SelectedRow = Rows.FirstOrDefault(r => r.DocumentId == documentId) ?? SelectedRow;
        }
    }

    /// <summary>
    /// Shows the record editor and returns when it closes. Replaceable so the editor's effect on the
    /// grid can be tested without a window.
    /// </summary>
    public Action<RecordEditorViewModel> ShowRecordEditor { get; set; } = Dialogs.RecordEditorWindow.ShowModal;

    /// <summary>
    /// Asks before "Propose documents" writes anything. Replaceable so the proposal can be tested
    /// without a window.
    /// </summary>
    public Func<string, bool> ConfirmProposal { get; set; } = Dialogs.ProposalDialog.Confirm;

    /// <summary>Shows why nothing was proposed. Replaceable for the same reason.</summary>
    public Action<string> ShowProposalRefusal { get; set; } = Dialogs.ProposalDialog.Inform;

    // A committed folder may already be on the transfer drive; regrouping it is the post-commit
    // rewrite SPEC-2026-009 R11 exists to prevent.
    private bool CanProposeDocuments() => Group.State != GroupState.Committed;

    /// <summary>
    /// Fills a blank DocNo from runs of sheets sharing Title, DocType and DocDate (SPEC-2026-009
    /// Q1). The portal import makes each DocNo run one document and mints permanent page ids from
    /// that grouping, so the runs are shown first and nothing is written without a yes.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanProposeDocuments))]
    private async Task ProposeDocumentsAsync()
    {
        if (Fields.FirstOrDefault(f => f.Name == "DocNo") is not { } docNoField)
        {
            StatusText = "This group's field layout has no DocNo field to propose.";
            return;
        }

        if (docNoField.Scope == FieldScope.Batch)
        {
            StatusText = "DocNo is a batch field in this layout — one value for the whole group — so it cannot mark where each document starts.";
            return;
        }

        if (Rows.All(r => !string.IsNullOrWhiteSpace(r.Values["DocNo"])))
        {
            StatusText = "Every sheet already has a DocNo — nothing to propose.";
            return;
        }

        var rows = Rows.ToList();
        var input = rows.Select(r => new Core.Capture.DocumentRunRow(
            Value(r, "Title"), Value(r, "DocType"), Value(r, "DocDate"), Value(r, "DocNo"),
            Value(r, "NoteState"))).ToList();
        var proposal = Core.Capture.DocumentRunProposer.Propose(input);
        if (proposal.Malformed.Count > 0)
        {
            ShowProposalRefusal(
                $"Nothing was proposed. {proposal.Malformed.Count} sticky-note sheet(s) are not an as-found capture "
                + "followed by its clean capture, and the portal import would refuse this whole group "
                + "or attach a note to the wrong sheet.\n\n"
                + "Look at each sheet below and correct its NoteState (or clear it if the sheet has no note), "
                + "then propose again:\n\n"
                + string.Join("\n", proposal.Malformed.Select(i =>
                    $"  {rows[i].ImageName}  {input[i].NoteState}  {input[i].Title}")));
            StatusText = $"Not proposed: {proposal.Malformed.Count} sticky-note sheet(s) need their NoteState fixed first.";
            return;
        }

        var docNos = proposal.DocNos;
        var (records, notes) = Core.Capture.DocumentRunProposer.ImportDocuments(input, docNos);
        var message = $"{Documents(records)}"
            + (notes > 0 ? $" and {notes} sticky-note capture{(notes == 1 ? "" : "s")}" : "")
            + $" from {rows.Count} sheets.\n\n"
            + string.Join("\n", Runs())
            + "\n\nSheets that already have a DocNo keep it. Sheets scanned into this group afterwards "
            + "continue the last document unless a new DocNo is typed before scanning. Apply?";
        if (!ConfirmProposal(message))
        {
            return;
        }

        try
        {
            // A queued or failed blank DocNo landing after this fill would write the blank back
            // over the proposed number (Revision B B3, Revision D D2), so everything is saved first —
            // and nothing is filled while a value is still failing to save.
            if ((await FlushRowWritesAsync()).Failure is { } unsaved)
            {
                StatusText = $"DocNo was not filled in: {unsaved.Message} — a value could not be saved; press Save, then Propose again.";
                return;
            }

            var filled = await _indexingService.FillBlankFieldAsync(
                Group.Id, "DocNo",
                rows.Zip(docNos)
                    .Where(p => string.IsNullOrWhiteSpace(p.First.Values["DocNo"]))
                    .ToDictionary(p => p.First.DocumentId, p => p.Second));
            // Like Split and Combine: undo would replay an earlier reorder under the new numbers.
            UndoRedo.Clear();
            await ReloadRowsAsync();
            StatusText = $"DocNo filled in on {filled} sheet(s): {Documents(records)}.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Proposing documents");
            StatusText = $"DocNo was not filled in: {ex.Message}";
        }

        static string Documents(int n) => n == 1 ? "1 document" : $"{n} documents";

        IEnumerable<string> Runs()
        {
            for (var start = 0; start < rows.Count;)
            {
                var end = start;
                while (end + 1 < rows.Count && docNos[end + 1] == docNos[start])
                {
                    end++;
                }

                var count = end - start + 1;
                var title = input.Skip(start).Take(count)
                    .Select(r => r.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? "(no title)";
                yield return $"  DocNo {docNos[start]}: {title} ({count} sheet{(count == 1 ? "" : "s")})";
                start = end + 1;
            }
        }

        static string? Value(DocumentRow row, string name) =>
            row.Values.Snapshot().GetValueOrDefault(name);
    }

    /// <summary>
    /// Reviews suspected duplicates in this group. Deletion goes through the Trash, so a wrong
    /// answer to an image hint stays recoverable.
    /// </summary>
    [RelayCommand]
    private async Task CheckDuplicatesAsync()
    {
        try
        {
            StatusText = "Checking for duplicates…";
            var candidates = await _toolset.Duplicates.FindAsync(
                Group.Id, ImageHasher.Compute, ImageHasher.DefaultThreshold);
            if (candidates.Count == 0)
            {
                StatusText = "No duplicates found.";
                return;
            }

            var dialog = new Dialogs.DuplicateReviewDialog(candidates, Group.Name)
            {
                Owner = System.Windows.Application.Current?.MainWindow,
            };
            if (dialog.ShowDialog() != true || dialog.ToDelete.Count == 0)
            {
                StatusText = $"{candidates.Count} suspected duplicate(s) — nothing deleted.";
                return;
            }

            foreach (var candidate in dialog.ToDelete)
            {
                await _trashService.DeleteDocumentAsync(candidate.RightDocumentId);
            }

            await ReloadRowsAsync();
            if (Group.State == GroupState.Committed)
            {
                await _indexingService.ReexportAsync(Group.Id);
            }

            StatusText = $"Moved {dialog.ToDelete.Count} duplicate page(s) to Trash.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Checking duplicates in {Group}", Group.Name);
            StatusText = $"Duplicate check failed: {ex.Message}";
        }
    }

    /// <summary>Opens Explorer at the selected page, since the grid now shows where files live.</summary>
    [RelayCommand]
    private void OpenContainingFolder()
    {
        if (SelectedRow is not { } row)
        {
            return;
        }

        try
        {
            // /select, highlights the file itself rather than just opening the folder.
            ExplorerSelect.Reveal(row.ImagePath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Opening containing folder for {Path}", row.ImagePath);
            StatusText = $"Could not open the folder: {ex.Message}";
        }
    }

    /// <summary>Selects the row for a document (used by search-result navigation).</summary>
    public void SelectDocument(Guid documentId) =>
        SelectedRow = Rows.FirstOrDefault(r => r.DocumentId == documentId) ?? SelectedRow;

    /// <summary>Mean word confidence below 65 flags the page for review (PLAN §5.5).</summary>
    private static string FormatOcrStatus(Page page) => page.OcrStatus switch
    {
        _ when page.IsBlank => "Blank — excluded",
        OcrStatus.Yes when page.OcrMeanConfidence is { } c && c < OcrPipeline.LowConfidenceThreshold =>
            string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"Yes ⚠ {c:0}% — review"),
        OcrStatus.Yes when page.OcrMeanConfidence is { } c =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Yes ({c:0}%)"),
        var status => status.ToString(),
    };

    [RelayCommand]
    private async Task OcrPagesAsync()
    {
        try
        {
            var queued = await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id);
            await ReloadRowsAsync();
            StatusText = queued == 0
                ? "All pages are already OCRed or queued."
                : $"{queued} page(s) queued for OCR — text lands in .md sidecars and the index.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Queueing OCR");
            StatusText = $"OCR queueing failed: {ex.Message}";
        }
    }

    /// <summary>The AI feature stays hidden until a key is stored (PLAN §5.6).</summary>
    public bool AiAvailable => !AiOptOutPolicy.IsOptedOut && _toolset.Credentials.HasKey;

    /// <summary>Reconcile (PLAN §5.7): re-match renames by checksum, report vanished files.</summary>
    [RelayCommand]
    private async Task ReconcileAsync()
    {
        try
        {
            var report = await _toolset.Retro.ReconcileAsync(Group.Id);
            await ReloadRowsAsync();
            if (report.RematchedByChecksum.Count > 0)
            {
                StatusText = $"Re-matched {report.RematchedByChecksum.Count} renamed file(s) by checksum.";
            }

            if (report.RowsWithoutFiles.Count == 0)
            {
                StatusText = report.RematchedByChecksum.Count > 0
                    ? StatusText
                    : "Reconcile: rows and files match.";
                return;
            }

            var answer = System.Windows.MessageBox.Show(
                $"{report.RowsWithoutFiles.Count} row(s) have no file on disk:\n" +
                string.Join("\n", report.RowsWithoutFiles.Take(10)) +
                "\n\nMove these rows to the Trash (restorable)?",
                "Reconcile",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);
            if (answer == System.Windows.MessageBoxResult.Yes)
            {
                var removed = await _toolset.Retro.RemoveRowsWithoutFilesAsync(Group.Id);
                await ReloadRowsAsync();
                if (Group.State == GroupState.Committed)
                {
                    await _indexingService.ReexportAsync(Group.Id);
                }

                StatusText = $"{removed} row(s) moved to Trash.";
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Reconcile");
            StatusText = $"Reconcile failed: {ex.Message}";
        }
    }

    /// <summary>Selective re-run (PLAN §5.7): apply a better model or fixed setting to a subset.</summary>
    [RelayCommand]
    private async Task ReprocessAsync()
    {
        var dialog = new Dialogs.ReprocessDialog { Owner = System.Windows.Application.Current.MainWindow };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var ocrQueued = 0;
            var aiQueued = 0;
            switch (dialog.Scope)
            {
                case Dialogs.ReprocessScope.OcrOnly:
                    ocrQueued = await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id);
                    break;
                case Dialogs.ReprocessScope.AiOnly when AiAvailable:
                    aiQueued = await _toolset.AiQueue.EnqueueGroupAsync(Group.Id);
                    break;
                case Dialogs.ReprocessScope.RedoEverything:
                    ocrQueued = await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id, force: true);
                    if (AiAvailable)
                    {
                        aiQueued = await _toolset.AiQueue.EnqueueGroupAsync(Group.Id, force: true);
                    }

                    break;
                default:
                    ocrQueued = await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id);
                    if (AiAvailable)
                    {
                        aiQueued = await _toolset.AiQueue.EnqueueGroupAsync(Group.Id);
                    }

                    break;
            }

            await ReloadRowsAsync();
            StatusText = $"Queued: {ocrQueued} OCR, {aiQueued} AI page(s)." +
                (AiAvailable ? "" : " (AI skipped — no key stored.)");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Re-process");
            StatusText = $"Re-process failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DescribePagesAsync()
    {
        if (!AiAvailable)
        {
            StatusText = "Add your Gemini API key in Settings first.";
            return;
        }

        try
        {
            var billablePages = await _toolset.AiQueue.CountBillablePagesAsync(Group.Id);
            if (billablePages == 0)
            {
                StatusText = "All pages already have descriptions or are queued.";
                return;
            }

            var model = await _toolset.Settings.GetAsync(
                AiWorker.ModelSettingKey, Ai.GeminiDescriptionProvider.DefaultModel);
            var estimate = Ai.CostEstimator.EstimateUsd(billablePages, model);
            var estimateText = estimate.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
            var answer = System.Windows.MessageBox.Show(
                $"Describe {billablePages} page(s) with {model}?\n\n" +
                $"Estimated cost: ${estimateText} (billed to your own Google account).\n" +
                "Blank pages are skipped locally without an API call.",
                "AI descriptions — estimate",
                System.Windows.MessageBoxButton.OKCancel,
                System.Windows.MessageBoxImage.Information);
            if (answer != System.Windows.MessageBoxResult.OK)
            {
                return;
            }

            var queued = await _toolset.AiQueue.EnqueueGroupAsync(Group.Id);
            await ReloadRowsAsync();
            StatusText = $"{queued} page(s) queued for AI description.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Queueing AI descriptions");
            StatusText = $"AI queueing failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ReOcrAllAsync()
    {
        try
        {
            var queued = await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id, force: true);
            await ReloadRowsAsync();
            StatusText = $"{queued} page(s) queued for re-OCR; replaced .md files go to Trash.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Queueing re-OCR");
            StatusText = $"Re-OCR queueing failed: {ex.Message}";
        }
    }

    /// <summary>
    /// OCR — or re-OCR — just the selected page(s) (SPEC-2026-009 amendment, Franz 2026-10-05): one
    /// misread page should not need the whole group re-run. The record editor shares this command,
    /// since its page is this view model's selection.
    /// </summary>
    [RelayCommand]
    private async Task OcrSelectedAsync()
    {
        var targets = EditTargets;
        if (targets.Count == 0)
        {
            StatusText = "Select a page first.";
            return;
        }

        StatusText = await QueueOcrAsync([.. targets.Select(r => r.PageId)]);
    }

    /// <summary>View OCR's "OCR this page": the page the viewer shows, whatever the grid has selected.</summary>
    public async Task<string> OcrPageAsync(DocumentRow row)
    {
        var message = await QueueOcrAsync([row.PageId]);
        StatusText = message;
        return message;
    }

    private async Task<string> QueueOcrAsync(IReadOnlyCollection<Guid> pageIds)
    {
        try
        {
            var result = await _toolset.OcrQueue.EnqueuePagesAsync(pageIds);
            await ReloadRowsAsync();
            return OcrRequestText(result);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Queueing OCR for chosen pages");
            return $"OCR queueing failed: {ex.Message}";
        }
    }

    public static string OcrRequestText(OcrPageRequest result)
    {
        static string Pages(int n) => n == 1 ? "1 page" : $"{n} pages";
        var parts = new List<string>();
        if (result.Queued > 0)
        {
            parts.Add($"{Pages(result.Queued)} queued for OCR.");
        }

        if (result.Blank > 0)
        {
            parts.Add($"{result.Blank} blank {(result.Blank == 1 ? "page" : "pages")} skipped — blank pages are not OCRed.");
        }

        if (result.AlreadyQueued > 0)
        {
            parts.Add($"{Pages(result.AlreadyQueued)} already queued.");
        }

        return string.Join(" ", parts);
    }

    // Row writes go through one queue per group (SPEC-SCANNER-2026-012). Two writes in flight at
    // once let the older land last and put an old value back — which is how typed values went
    // missing. Each write carries only the fields edited, newest value per field (Revision C C1).
    private readonly Lock _writeLock = new();
    private readonly Dictionary<Guid, Dictionary<string, string?>> _pendingWrites = [];
    private Task<WriteDrain> _drain = Task.FromResult(new WriteDrain(0, null));

    // A flag rather than _drain.IsCompleted: between a drain deciding it is finished and its task
    // completing, an edit that saw the task still running would start no drain and be stranded.
    private bool _draining;

    /// <summary>What one pass of the write queue did: the pages it wrote, and the first failure.</summary>
    public sealed record WriteDrain(int PagesWritten, Exception? Failure);

    // Writes that failed, kept rather than dropped (Revision B B1): dropped, the next Save found
    // nothing to write, said "Saved" and reloaded the old value over the typed one. They go back
    // on the queue at the next flush or edit — never straight away, or a full disk would spin.
    private readonly Dictionary<Guid, Dictionary<string, string?>> _failedWrites = [];

    // The batch save in flight. It is started fire-and-forget from the batch editors, so without
    // this a Save could reload alongside it and list every page twice (Revision B B2).
    private Task _batchSave = Task.CompletedTask;

    // One reload at a time: each one clears Rows and refills it across two awaits, and two
    // interleaved left every page in the grid twice. Each reload runs after the one before it.
    private Task _reload = Task.CompletedTask;

    // The last row-write or re-export failure, for the status line a reload writes (Revision C C2).
    private Exception? _lastWriteFailure;

    // A committed group whose re-export failed still owes one (Revision C C4): its row writes
    // landed, so nothing else would ever export them. Retried at the next flush, like a failed write.
    private bool _reexportOwed;
    private bool _reexportRetry;

    // The batch save's failure, kept: it caught everything, so Save said "Saved" (Revision C C5).
    private Exception? _batchFailure;

    /// <summary>
    /// Completes once every row write queued so far has landed, including any queued while it
    /// waits, and the batch save in flight with them. Save and closing the record editor wait on
    /// this. Writes, re-exports and batch saves that failed before are tried again first.
    /// </summary>
    public async Task<WriteDrain> FlushPendingWritesAsync()
    {
        var rows = await FlushRowWritesAsync();
        if (_batchFailure is not null)
        {
            _batchSave = PersistBatchFieldsAfterAsync(_batchSave);
        }

        await _batchSave;
        // A batch save reloads, and a row edited during that reload queued a write of its own.
        var after = await FlushRowWritesAsync(retryFailed: false);
        return new WriteDrain(rows.PagesWritten + after.PagesWritten, rows.Failure ?? after.Failure ?? _batchFailure);
    }

    /// <summary>
    /// Row writes only. The batch save and every reload wait on this one — waiting on the batch
    /// save from inside it would wait for itself.
    /// </summary>
    private async Task<WriteDrain> FlushRowWritesAsync(bool retryFailed = true)
    {
        if (retryFailed)
        {
            RetryFailedWrites();
        }

        var written = 0;
        Exception? failure = null;
        while (true)
        {
            Task<WriteDrain> drain;
            lock (_writeLock)
            {
                if (!_draining)
                {
                    return new WriteDrain(written, failure);
                }

                drain = _drain;
            }

            var result = await drain;
            written += result.PagesWritten;
            failure ??= result.Failure;
        }
    }

    private void RetryFailedWrites()
    {
        lock (_writeLock)
        {
            RequeueFailedLocked();
            _reexportRetry |= _reexportOwed;
            StartDrainLocked();
        }
    }

    /// <summary>
    /// Failed fields go back on the queue under any newer edit of the same field — the newer
    /// value is the operator's latest, and the failed one must never land after it.
    /// </summary>
    private void RequeueFailedLocked()
    {
        foreach (var (documentId, failed) in _failedWrites)
        {
            var queued = QueuedLocked(documentId);
            foreach (var (field, value) in failed)
            {
                queued.TryAdd(field, value);
            }
        }

        _failedWrites.Clear();
    }

    private Dictionary<string, string?> QueuedLocked(Guid documentId)
    {
        if (!_pendingWrites.TryGetValue(documentId, out var queued))
        {
            _pendingWrites[documentId] = queued = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }

        return queued;
    }

    private void StartDrainLocked()
    {
        if (!_draining && (_pendingWrites.Count > 0 || _reexportRetry))
        {
            _draining = true;
            _drain = DrainAsync();
        }
    }

    private void PersistRow(DocumentRow row, string field)
    {
        // The grid renders a batch field's merged value (ReloadRowsAsync), but the row does not
        // own it — writing it into Document.CustomFieldsJson would leave a private copy that
        // could drift from the group's bag, the one place a batch value is meant to live.
        if (Fields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase))?.Scope == FieldScope.Batch)
        {
            return;
        }

        // Read here, on the thread that made the edit, so the queue never reads a row the grid is
        // still writing.
        var value = row.Values[field];
        lock (_writeLock)
        {
            RequeueFailedLocked();
            QueuedLocked(row.DocumentId)[field] = value;
            StartDrainLocked();
        }
    }

    private async Task<WriteDrain> DrainAsync()
    {
        // Yield first: PersistRow starts this inside its lock, and the edit that queued it should
        // not wait on a database write before returning to the operator's typing.
        await Task.Yield();
        var written = 0;
        var writtenSinceExport = 0;
        Exception? failure = null;
        while (true)
        {
            Guid documentId;
            Dictionary<string, string?> values;
            lock (_writeLock)
            {
                if (_pendingWrites.Count == 0 && writtenSinceExport == 0 && !_reexportRetry)
                {
                    _draining = false;
                    return new WriteDrain(written, failure);
                }

                if (_pendingWrites.Count == 0)
                {
                    documentId = Guid.Empty;
                    values = [];
                    _reexportRetry = false;
                }
                else
                {
                    (documentId, values) = _pendingWrites.First();
                    _pendingWrites.Remove(documentId);
                }
            }

            if (documentId == Guid.Empty)
            {
                // Once per drain rather than once per edit: ten quick edits on a committed group
                // used to start ten exports racing for the same files.
                writtenSinceExport = 0;
                await ReexportIfCommittedAsync(f => failure ??= f);
                continue;
            }

            try
            {
                // Merged, not replaced: the grid only ever holds this layout's fields, and anything
                // else the document stores — including per-row values stranded by a field that became
                // batch-scoped — must survive an edit to a neighbouring cell.
                if (await _indexingService.MergeFieldValuesAsync(documentId, values))
                {
                    written++;
                    writtenSinceExport++;
                }
                else
                {
                    // Sent to the Trash while its write was queued (§12): there is nothing left to save.
                    Log.Warning("Dropped a queued write for document {Doc}: it is no longer in the group", documentId);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Persisting row {Doc}", documentId);
                failure ??= ex;
                StatusText = $"Save failed: {ex.Message}";
                lock (_writeLock)
                {
                    _lastWriteFailure = ex;
                    _pendingWrites.TryGetValue(documentId, out var newer);
                    foreach (var (field, value) in values)
                    {
                        // A field edited again since is already queued with its newer value. An
                        // entry left with no fields would read as "Save failed" with nothing unsaved
                        // and send an empty write (Revision D D3), so one is only made for a field.
                        if (newer?.ContainsKey(field) != true)
                        {
                            if (!_failedWrites.TryGetValue(documentId, out var kept))
                            {
                                _failedWrites[documentId] = kept = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                            }

                            kept[field] = value;
                        }
                    }
                }
            }
        }
    }

    private async Task ReexportIfCommittedAsync(Action<Exception> failed)
    {
        if (Group.State != GroupState.Committed)
        {
            lock (_writeLock)
            {
                _reexportOwed = false;
            }

            return;
        }

        try
        {
            // The exporter reports a file it could not write rather than throwing, so a locked
            // index.json used to count as a re-export done (Revision C C4).
            ThrowIfFailed(await _indexingService.ReexportAsync(Group.Id));
            lock (_writeLock)
            {
                _reexportOwed = false;
            }

            Log.Debug("Re-exported group {Group} after row writes", Group.Id);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Re-exporting group {Group} after row writes", Group.Id);
            lock (_writeLock)
            {
                _reexportOwed = true;
                _lastWriteFailure = ex;
            }

            failed(ex);
            StatusText = $"Save failed: {ex.Message}";
        }
    }

    private static void ThrowIfFailed(ExportResult export)
    {
        if (!export.AllSucceeded)
        {
            throw new IOException(
                export.Results.FirstOrDefault(r => r.Outcome != ExportOutcome.Success)?.Message ?? "The index files could not be written.");
        }
    }

    /// <summary>
    /// Writes this group's batch-scoped values and refreshes the grid so every row reflects the
    /// new value immediately — the whole point of a batch field is that typing it once is enough.
    /// </summary>
    private async Task PersistBatchFieldsAsync()
    {
        try
        {
            var values = BatchFields
                .Where(f => !string.IsNullOrEmpty(f.Value))
                .ToDictionary(f => f.Field.Name, f => (string?)f.Value);
            await _indexingService.SetBatchFieldValuesAsync(Group.Id, values);
            _batchFailure = null; // before the reload, whose status line reads it
            Group.BatchFieldsJson = JsonSerializer.Serialize(values);
            // The reload waits for queued row writes itself (Revision B B3).
            await ReloadRowsAsync();
            if (Group.State == GroupState.Committed)
            {
                ThrowIfFailed(await _indexingService.ReexportAsync(Group.Id));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Persisting batch fields for {Group}", Group.Name);
            _batchFailure = ex;
            StatusText = $"Save failed: {ex.Message}";
        }
    }

    private async Task PersistBatchFieldsAfterAsync(Task previous)
    {
        await previous;
        await PersistBatchFieldsAsync();
    }

    private void OnBatchFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PendingFieldEditor.Value))
        {
            // Chained, so two quick batch edits save in order and a flush can wait for the last.
            _batchSave = PersistBatchFieldsAfterAsync(_batchSave);
        }
    }

    /// <summary>
    /// Republishes on every keystroke. Publishing once at load time captured nothing but nulls, so
    /// everything typed before a scan was silently dropped (BUG-2, docs/roadmap-v0.2.md).
    /// </summary>
    private void OnPendingFieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PendingFieldEditor.Value))
        {
            PushPendingValues();
        }
    }

    /// <summary>Values entered before scanning; applied to the next adopted documents.</summary>
    public void PushPendingValues() =>
        _activeGroup.PendingValues = PendingFields
            .Where(f => !string.IsNullOrEmpty(f.Value))
            .ToDictionary(f => f.Field.Name, f => (string?)f.Value);

    /// <summary>
    /// Asks whether to commit while pages are still unread. Replaceable so the question can be
    /// tested without a window.
    /// </summary>
    // No is the default: Enter pressed by habit after the commit shortcut must not commit a group
    // whose folder is about to be rewritten.
    public Func<string, bool> ConfirmCommitWhileReading { get; set; } = message =>
        System.Windows.MessageBox.Show(
            message, "Pages still being read",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;

    // OCR finishing after commit re-exports index.json into the committed folder, so a copy taken
    // to the transfer drive now would be stale and missing its .md files (SPEC-2026-009 AC-1c).
    // Every unread page counts, whatever the profile, and waiting reads them — gating on the
    // profile made the check silent on Jim's station, whose Evidence profile had reading off
    // (R-D3). A page OCR could not read never will be, so it is named and never waited on.
    private async Task<(bool Ready, int Unreadable)> ReadyToCommitAsync()
    {
        var pages = (await _groupService.GetPagesAsync(Group.Id)).Where(p => !p.IsBlank).ToList();
        var queued = pages.Count(p => p.OcrStatus == OcrStatus.Pending);
        var unread = pages.Count(p => p.OcrStatus == OcrStatus.No);
        var unreadable = pages.Count(p => p.OcrStatus == OcrStatus.Failed);
        if (queued + unread == 0)
        {
            return (true, unreadable);
        }

        if (ConfirmCommitWhileReading(
                $"{queued + unread} page(s) in this group have not been read yet ({queued} queued, {unread} not started).\n\n"
                + "Text read after commit rewrites this group's index files, so a copy of the folder made now "
                + "would be out of date and missing its .md files.\n\n"
                + "Commit anyway? Choose No to read them first: the unread pages are queued now, and you "
                + "commit again when reading finishes."
                + (unreadable > 0 ? $"\n\n{unreadable} page(s) could not be read; commit does not wait for those." : "")))
        {
            return (true, unreadable);
        }

        ValidationSummary = "";
        var started = unread > 0 ? await _toolset.OcrQueue.EnqueueGroupAsync(Group.Id) : 0;
        StatusText = $"Not committed. {started} page(s) queued for reading"
            + (queued > 0 ? $", {queued} already queued" : "")
            + ". Commit again when reading finishes.";
        return (false, unreadable);
    }

    [RelayCommand]
    private async Task ReadAllUnreadPagesAsync()
    {
        try
        {
            var queued = await _toolset.OcrQueue.EnqueueAllUnreadAsync();
            await ReloadRowsAsync();
            StatusText = queued == 0
                ? "Every page in every open group is already read or queued."
                : $"{queued} page(s) across all open groups queued for OCR.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Queueing OCR for every group");
            StatusText = $"OCR queue failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CommitAsync()
    {
        var (ready, unreadable) = await ReadyToCommitAsync();
        if (!ready)
        {
            return;
        }

        // The portal import refuses a whole group over one of these (SPEC-2026-009 AC-1g, R-D2);
        // by the time it does, the folder has been copied and the box re-shelved.
        var refusals = Core.Capture.ImportRefusals.Annotations(
            [.. Rows.Select(r =>
            {
                var values = r.Values.Snapshot();
                return new Core.Capture.AnnotationRow(
                    r.ImageName, values.GetValueOrDefault("DocNo"), values.GetValueOrDefault("NoteState"),
                    values.GetValueOrDefault("NoteAuthor"));
            })]);
        if (refusals.Count > 0)
        {
            ValidationSummary = $"The portal import would refuse this whole group ({refusals.Count} problem(s)):\n"
                + string.Join("\n", refusals.Take(12).Select(e => $"  {e}"))
                + (refusals.Count > 12 ? $"\n  … and {refusals.Count - 12} more" : "");
            StatusText = "Fix the sticky-note sheets named below, then commit again.";
            return;
        }

        var validation = await _indexingService.ValidateAsync(Group.Id);
        if (validation.HasErrors)
        {
            // Group-level (batch-field) problems have no image to name, so they lead the list
            // unprefixed; a group that refuses to commit with no stated reason is worse than the
            // per-row duplicates this split replaced.
            ValidationSummary = $"{validation.ErrorCount} problem(s) block the commit:\n" + string.Join("\n",
                validation.GroupErrors.Select(e => $"  {e}")
                    .Concat(validation.Documents.Where(d => d.Errors.Count > 0)
                        .SelectMany(d => d.Errors.Select(e => $"  {d.ImageName}: {e}")))
                    .Take(12));
            StatusText = "Fix the highlighted fields, then commit again.";
            return;
        }

        ValidationSummary = "";
        var (_, export) = await _indexingService.CommitGroupAsync(Group.Id);
        Group.State = GroupState.Committed;
        ProposeDocumentsCommand.NotifyCanExecuteChanged();
        var locked = export?.Results.Where(r => r.Outcome == ExportOutcome.Locked).ToList() ?? [];
        StatusText = (locked.Count == 0
            ? $"Committed. Index files written: {string.Join(", ", export!.Results.Select(r => Path.GetFileName(r.Path)))}."
            : $"Committed. {locked[0].Message}")
            + (unreadable > 0 ? $" {unreadable} page(s) could not be read and have no text." : "");
    }

    [RelayCommand]
    private async Task ReexportAsync()
    {
        var export = await _indexingService.ReexportAsync(Group.Id);
        StatusText = export.AllSucceeded
            ? "Index files refreshed."
            : export.Results.First(r => r.Outcome != ExportOutcome.Success).Message ?? "Export problem.";
    }

    [RelayCommand]
    private async Task AddMissedPageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the missed page image",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp",
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var position = SelectedRow is null ? 0 : SelectedRow.Sequence + 1;
        try
        {
            await _indexingService.InsertMissedPageAsync(Group.Id, dialog.FileName, position);
            await ReloadRowsAsync();
            if (Group.State == GroupState.Committed)
            {
                await _indexingService.ReexportAsync(Group.Id);
            }

            StatusText = position == 0 ? "Page added at the end." : $"Page inserted at position {position}.";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Adding missed page");
            StatusText = $"Could not add page: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedRow is null)
        {
            return;
        }

        try
        {
            await _trashService.DeleteDocumentAsync(SelectedRow.DocumentId);
            await ReloadRowsAsync();
            if (Group.State == GroupState.Committed)
            {
                await _indexingService.ReexportAsync(Group.Id);
            }

            StatusText = "Page moved to Trash (restorable for 30 days).";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Deleting page");
            StatusText = $"Delete failed: {ex.Message}";
        }
    }
}

public sealed partial class PendingFieldEditor(FieldDefinition field) : ObservableObject
{
    public FieldDefinition Field { get; } = field;

    public IReadOnlyList<string>? Choices { get; } = IndexingService.ParseChoices(field.ListChoicesJson);

    public bool IsList => Field.Type == FieldType.List;

    public bool IsDate => Field.Type == FieldType.Date;

    [ObservableProperty]
    private string? _value;

    /// <summary>
    /// What a ComboBox binds. A Selector coerces its selection to null when its items do not contain
    /// the bound value, and a two-way binding writes that null back — wiping a stored value nobody
    /// touched, and for a batch field wiping it from every row of the group at once. Only a real
    /// choice is written.
    /// </summary>
    public string? ListValue
    {
        get => Value;
        set
        {
            if (value is not null)
            {
                Value = value;
            }
        }
    }

    /// <summary>
    /// The same value as a date, for the picker. Kept as the canonical ISO-8601 string underneath
    /// (CLAUDE.md), so what the picker writes and what a user types by hand are indistinguishable
    /// downstream — and a value applied to every row in a batch cannot be a locale-shaped surprise.
    /// </summary>
    public DateTime? DateValue
    {
        get => DateTime.TryParse(
            Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
        set => Value = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    partial void OnValueChanged(string? value) => OnPropertyChanged(nameof(DateValue));
}
