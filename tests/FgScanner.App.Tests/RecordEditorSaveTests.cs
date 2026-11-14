using System.IO;
using System.Text.Json;
using FgScanner.App.Services;
using FgScanner.App.Views;
using FgScanner.Core.Index;
using FgScanner.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace FgScanner.App.Tests;

/// <summary>
/// SPEC-SCANNER-2026-012: a value typed into the record editor is in the database however the
/// operator leaves it, and Save proves it. Franz lost edits moving between pages; these pin each
/// way that could happen.
/// </summary>
public sealed class RecordEditorSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fgscanner-tests", Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly DocumentWriteGate _gate = new();
    private readonly GroupService _groupService;
    private readonly ProfileService _profileService;
    private readonly IndexingService _indexingService;
    private readonly TrashService _trashService;

    public RecordEditorSaveTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "test.db");
        using (var db = new FgScannerDbContext(DbBootstrapper.BuildOptions(_dbPath)))
        {
            db.Database.Migrate();
        }

        var factory = new TestFactory(_dbPath, _gate);
        _groupService = new GroupService(factory);
        _profileService = new ProfileService(factory);
        _indexingService = new IndexingService(factory, _profileService, new IndexExporter());
        _trashService = new TrashService(factory, Path.Combine(_root, "trash"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestFactory(string dbPath, IInterceptor gate) : IDbContextFactory<FgScannerDbContext>
    {
        public FgScannerDbContext CreateDbContext() => new(
            new DbContextOptionsBuilder<FgScannerDbContext>(DbBootstrapper.BuildOptions(dbPath))
                .AddInterceptors(gate)
                .Options);
    }

    /// <summary>
    /// Holds or fails the saves that change a document's field values, so a test can make an
    /// older write finish after a newer one — the order a slow disk produces on the station.
    /// </summary>
    private sealed class DocumentWriteGate : SaveChangesInterceptor
    {
        private int _count;

        /// <summary>The 1-based write number to hold, and for how long.</summary>
        public (int Write, TimeSpan For)? Hold { get; set; }

        public bool Fail { get; set; }

        public int Count => Volatile.Read(ref _count);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } context && WritesDocumentFields(context))
            {
                var number = Interlocked.Increment(ref _count);
                if (Fail)
                {
                    throw new IOException("disk is full");
                }

                if (Hold is { } hold && hold.Write == number)
                {
                    await Task.Delay(hold.For, cancellationToken);
                }
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private static bool WritesDocumentFields(DbContext context)
        {
            context.ChangeTracker.DetectChanges();
            return context.ChangeTracker.Entries<Document>()
                .Any(e => e.State == EntityState.Modified && e.Property(d => d.CustomFieldsJson).IsModified);
        }
    }

    private PageEditingToolset CreateToolset() => new(
        new FgScanner.Scanning.Editing.ImageEditor(),
        new FgScanner.Scanning.Export.PdfExportService(),
        new FgScanner.Scanning.Export.ImageExportService(),
        new FgScanner.Scanning.Import.FileImportService(),
        new ReorderService(new TestFactory(_dbPath, _gate)),
        new OcrQueueService(new TestFactory(_dbPath, _gate)),
        new AiQueueService(new TestFactory(_dbPath, _gate)),
        new RetroProcessService(new TestFactory(_dbPath, _gate), _groupService, _trashService),
        new FgScanner.Ai.CredentialStore(Path.Combine(_root, "cred"), useCredentialManager: false),
        new AppSettingsService(new TestFactory(_dbPath, _gate)),
        new CaptureTriageService(new TestFactory(_dbPath, _gate), new AppSettingsService(new TestFactory(_dbPath, _gate))),
        new DuplicateFinder(new TestFactory(_dbPath, _gate)));

    private static FieldDefinition[] Fields() =>
    [
        new FieldDefinition { Name = "Vendor", Type = FieldType.Text, Order = 0 },
        new FieldDefinition { Name = "Notes", Type = FieldType.Text, Order = 1 },
        new FieldDefinition { Name = "Box", Type = FieldType.Text, Order = 2, Scope = FieldScope.Batch },
    ];

    private async Task<GroupDetailViewModel> CreateGroupAsync(int pages)
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = await _profileService.CreateAsync("Save" + Guid.NewGuid().ToString("N")[..6], ct);
        await _profileService.SaveSchemaAsync(profile.Id, Fields(), ct);
        var schema = await _profileService.GetLatestSchemaAsync(profile.Id, ct);
        var group = await _groupService.CreateGroupAsync(_root, profile.Name, (profile.Id, schema.Version), ct);
        for (var i = 1; i <= pages; i++)
        {
            var file = Path.Combine(group.DirectoryPath, $"scan_{i:00000}.png");
            await File.WriteAllBytesAsync(file, System.Text.Encoding.UTF8.GetBytes(file), ct);
            await _groupService.AdoptPagesAsync(group.Id, [file], _ => true, ct);
        }

        var vm = new GroupDetailViewModel(
            group, _groupService, _profileService, _indexingService, _trashService, new ActiveGroupStore(), CreateToolset());
        await vm.LoadAsync();
        return vm;
    }

    private async Task<string?> StoredAsync(GroupDetailViewModel vm, int row, string field)
    {
        var stored = await _indexingService.GetStoredFieldValuesAsync(vm.Group.Id, TestContext.Current.CancellationToken);
        return stored[vm.Rows[row].DocumentId].GetValueOrDefault(field);
    }

    private static FormField Field(RecordEditorViewModel editor, string name) =>
        editor.RowFormFields.Single(f => f.Name == name);

    /// <summary>
    /// H2: each edit wrote the whole row without waiting for the one before. Held, the first write
    /// finished last and put the old value back over the new one.
    /// </summary>
    [Fact]
    public async Task Later_edit_always_wins()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(400));

        Field(editor, "Vendor").Value = "first";
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Field(editor, "Vendor").Value = "second";
        await vm.FlushPendingWritesAsync();

        Assert.Equal("second", await StoredAsync(vm, 0, "Vendor"));
    }

    /// <summary>Ten quick edits are coalesced: the newest value of each row is what is written, once the one in flight lands.</summary>
    [Fact]
    public async Task Quick_edits_collapse_into_the_newest_value()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));

        for (var i = 1; i <= 10; i++)
        {
            Field(editor, "Vendor").Value = $"v{i}";
        }

        await vm.FlushPendingWritesAsync();

        Assert.Equal("v10", await StoredAsync(vm, 0, "Vendor"));
        Assert.True(_gate.Count <= 2, $"expected the edits to collapse, saw {_gate.Count} writes");
    }

    /// <summary>
    /// H1: Ctrl+PageDown and Esc never move focus, so the box's text never reached the row. The
    /// window commits it through CommitPendingEdit; the editor must ask before it moves.
    /// </summary>
    [Theory]
    [InlineData("next")]
    [InlineData("previous")]
    [InlineData("grid")]
    public async Task Moving_commits_the_box_before_the_page_changes(string route)
    {
        var vm = await CreateGroupAsync(3);
        vm.SelectedRow = vm.Rows[1];
        using var editor = new RecordEditorViewModel(vm);
        var typedOn = vm.Rows[1];
        // What the window does: write the focused box's text into the field it is bound to.
        editor.CommitPendingEdit = () => Field(editor, "Vendor").Value = "typed";

        switch (route)
        {
            case "next":
                editor.NextPageCommand.Execute(null);
                break;
            case "previous":
                editor.PreviousPageCommand.Execute(null);
                break;
            default:
                editor.SelectedRow = vm.Rows[0];
                break;
        }

        await vm.FlushPendingWritesAsync();
        Assert.Equal("typed", typedOn.Values["Vendor"]);
        Assert.Equal("typed", await StoredAsync(vm, 1, "Vendor"));
        Assert.NotSame(typedOn, vm.SelectedRow);
        Assert.Null(vm.SelectedRow!.Values["Vendor"]);
    }

    /// <summary>Esc, Close and the window's × all close through here.</summary>
    [Fact]
    public async Task Closing_commits_the_box_and_waits_for_the_write()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        editor.CommitPendingEdit = () => Field(editor, "Vendor").Value = "typed";
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));

        await editor.PrepareToCloseAsync();

        Assert.Equal("typed", await StoredAsync(vm, 0, "Vendor"));
    }

    [Fact]
    public async Task Save_commits_reloads_and_reports()
    {
        var vm = await CreateGroupAsync(3);
        vm.SelectedRow = vm.Rows[1];
        using var editor = new RecordEditorViewModel(vm);
        var page = vm.Rows[1].PageId;
        editor.CommitPendingEdit = () => Field(editor, "Vendor").Value = "saved";
        var before = vm.Rows[1];

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("saved", await StoredAsync(vm, 1, "Vendor"));
        Assert.NotSame(before, vm.Rows[1]); // reloaded from the database, not the same objects
        Assert.Equal(page, vm.SelectedRow!.PageId);
        Assert.Equal("saved", vm.SelectedRow.Values["Vendor"]);
        Assert.StartsWith("Saved ", editor.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_failure_is_said_and_the_typed_value_kept()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        editor.CommitPendingEdit = () => Field(editor, "Vendor").Value = "typed";
        _gate.Fail = true;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);
        Assert.Equal("typed", vm.SelectedRow!.Values["Vendor"]);
    }

    /// <summary>
    /// H3: a batch value reloads every row. Read before a row write had landed, the reload showed the
    /// old value, and the next edit on that row wrote the old value back with it (Revision B T1:
    /// this now waits for the batch save's own reload and edits the row it produced).
    /// </summary>
    [Fact]
    public async Task A_batch_change_waits_for_row_writes_before_reloading()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(400));
        var before = vm.Rows[0];

        Field(editor, "Vendor").Value = "kept";
        vm.BatchFields.Single(b => b.Field.Name == "Box").Value = "7";
        await vm.FlushPendingWritesAsync();

        Assert.NotSame(before, vm.Rows[0]); // the batch save reloaded, and the flush waited for it
        Assert.Equal("kept", vm.Rows[0].Values["Vendor"]);
        Assert.Equal("7", vm.Rows[0].Values["Box"]);
        Field(editor, "Notes").Value = "later";
        await vm.FlushPendingWritesAsync();

        Assert.Equal("kept", await StoredAsync(vm, 0, "Vendor"));
        Assert.Equal("later", await StoredAsync(vm, 0, "Notes"));
    }

    /// <summary>Revision B B3: OCR, apply-to-all, Propose and delete all reload, and none of them waited.</summary>
    [Fact]
    public async Task Any_reload_waits_for_queued_row_writes()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(400));

        Field(editor, "Vendor").Value = "typed";
        await vm.ReloadRowsAsync();

        Assert.Equal("typed", vm.Rows[0].Values["Vendor"]);
    }

    /// <summary>
    /// Revision B B1: the failed write left the queue, so a second Save found nothing to write,
    /// said "Saved" and reloaded the old value over the typed one.
    /// </summary>
    [Fact]
    public async Task A_second_save_after_a_failure_retries_and_keeps_the_value()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        Field(editor, "Vendor").Value = "typed";
        _gate.Fail = true;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);

        _gate.Fail = false;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Saved ", editor.StatusText, StringComparison.Ordinal);
        Assert.Equal("typed", await StoredAsync(vm, 0, "Vendor"));
        Assert.Equal("typed", vm.SelectedRow!.Values["Vendor"]);
    }

    /// <summary>Revision B B4 (§12): a page sent to the Trash with a write still queued is not a failed save.</summary>
    [Fact]
    public async Task A_trashed_pages_queued_write_is_dropped_quietly()
    {
        var vm = await CreateGroupAsync(2);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));
        var doomed = vm.Rows[1];

        Field(editor, "Vendor").Value = "first";
        doomed.Values["Vendor"] = "doomed";
        await _trashService.DeleteDocumentAsync(doomed.DocumentId, TestContext.Current.CancellationToken);
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Saved ", editor.StatusText, StringComparison.Ordinal);
        Assert.Equal("first", await StoredAsync(vm, 0, "Vendor"));
    }

    private sealed class CapturingSink(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent)
        {
            using var writer = new StringWriter();
            logEvent.RenderMessage(writer, System.Globalization.CultureInfo.InvariantCulture);
            lock (lines)
            {
                lines.Add($"[{logEvent.Level}] {writer}");
            }
        }
    }

    private static async Task<List<string>> CaptureLogAsync(Func<Task> work)
    {
        var written = new List<string>();
        var previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(new CapturingSink(written))
            .CreateLogger();
        try
        {
            await work();
        }
        finally
        {
            (Serilog.Log.Logger as IDisposable)?.Dispose();
            Serilog.Log.Logger = previous;
        }

        lock (written)
        {
            return [.. written];
        }
    }

    /// <summary>Revision B T3 (AC-5): a failed write is logged with the page it was for.</summary>
    [Fact]
    public async Task A_failed_write_logs_its_document()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        var id = vm.Rows[0].DocumentId.ToString();
        _gate.Fail = true;

        var log = await CaptureLogAsync(async () =>
        {
            Field(editor, "Vendor").Value = "typed";
            await editor.SaveCommand.ExecuteAsync(null);
        });

        Assert.Contains(log, l => l.StartsWith("[Error]", StringComparison.Ordinal) && l.Contains(id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Revision B T2 (AC-6): quick edits on a committed group re-export once, not once per edit.</summary>
    [Fact]
    public async Task Committed_reexport_runs_once_per_drain()
    {
        var vm = await CreateGroupAsync(1);
        vm.Group.State = GroupState.Committed;
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));
        var group = vm.Group.Id.ToString();

        var log = await CaptureLogAsync(async () =>
        {
            for (var i = 1; i <= 10; i++)
            {
                Field(editor, "Vendor").Value = $"v{i}";
            }

            await vm.FlushPendingWritesAsync();
        });

        Assert.Single(log, l => l.Contains("Re-exported", StringComparison.Ordinal) && l.Contains(group, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>On a committed group the export the portal reads must end up holding the newest value.</summary>
    [Fact]
    public async Task A_committed_group_is_reexported_with_the_newest_value()
    {
        var vm = await CreateGroupAsync(1);
        // index.json is the file the portal reads, and the one that carries every sheet: the test
        // pages are not real images, so they are flagged blank and the CSV leaves them out.
        await using (var db = new FgScannerDbContext(DbBootstrapper.BuildOptions(_dbPath)))
        {
            var profile = await db.Profiles.SingleAsync(p => p.Id == vm.Group.ProfileId, TestContext.Current.CancellationToken);
            profile.ExportJson = true;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        vm.Group.State = GroupState.Committed;
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));

        for (var i = 1; i <= 5; i++)
        {
            Field(editor, "Vendor").Value = $"v{i}";
        }

        await vm.FlushPendingWritesAsync();

        var exported = Directory.GetFiles(vm.Group.DirectoryPath, "index.json", SearchOption.AllDirectories).Single();
        var json = await File.ReadAllTextAsync(exported, TestContext.Current.CancellationToken);
        Assert.Contains("\"v5\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"v1\"", json, StringComparison.Ordinal);
    }
}
