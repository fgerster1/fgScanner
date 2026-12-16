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

        /// <summary>The 1-based write number to fail, after any hold: an edit can be queued meanwhile.</summary>
        public int? FailWrite { get; set; }

        public int Count => Volatile.Read(ref _count);

        /// <summary>Fails the batch save (the group's own bag), leaving row writes alone.</summary>
        public bool FailBatch { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (FailBatch && eventData.Context is { } batchContext
                && batchContext.ChangeTracker.Entries<Group>().Any(e => e.State == EntityState.Modified))
            {
                throw new IOException("disk is full");
            }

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

                if (FailWrite == number)
                {
                    throw new IOException("disk is full");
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

    private async Task<GroupDetailViewModel> CreateGroupAsync(int pages, FieldDefinition[]? fields = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = await _profileService.CreateAsync("Save" + Guid.NewGuid().ToString("N")[..6], ct);
        await _profileService.SaveSchemaAsync(profile.Id, fields ?? Fields(), ct);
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

    /// <summary>
    /// The AC-7 walk's crash: with nothing to write, the close handler's awaits finished on the spot,
    /// so its Close() ran inside the Closing event — which WPF refuses, and the app died. Only the
    /// real window has that handler, so it is shown (off-screen) on a pumping STA thread.
    /// </summary>
    [Fact]
    public void Close_with_nothing_unsaved_closes_the_window()
    {
        Exception? unhandled = null;
        var closed = false;
        RunOnDispatcher(async dispatcher =>
        {
            dispatcher.UnhandledException += (_, e) =>
            {
                unhandled ??= e.Exception;
                e.Handled = true;
            };
            var vm = await CreateGroupAsync(2);
            vm.SelectedRow = vm.Rows[0];
            using var editor = new RecordEditorViewModel(vm);
            var window = new FgScanner.App.Views.Dialogs.RecordEditorWindow(editor)
            {
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            window.Closed += (_, _) => closed = true;
            window.Show();
            await Task.Delay(500, TestContext.Current.CancellationToken);

            window.Close();
            for (var i = 0; i < 100 && !closed && unhandled is null; i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        });

        Assert.Null(unhandled);
        Assert.True(closed);
    }

    private static void RunOnDispatcher(Func<System.Windows.Threading.Dispatcher, Task> work)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await work(dispatcher);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    dispatcher.InvokeShutdown();
                }
            });
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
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

    private async Task<string?> StoredBatchAsync(GroupDetailViewModel vm)
    {
        await using var db = new FgScannerDbContext(DbBootstrapper.BuildOptions(_dbPath));
        var group = await db.Groups.SingleAsync(g => g.Id == vm.Group.Id, TestContext.Current.CancellationToken);
        return group.BatchFieldsJson;
    }

    private async Task ExportJsonAsync(GroupDetailViewModel vm)
    {
        await using var db = new FgScannerDbContext(DbBootstrapper.BuildOptions(_dbPath));
        var profile = await db.Profiles.SingleAsync(p => p.Id == vm.Group.ProfileId, TestContext.Current.CancellationToken);
        profile.ExportJson = true;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Revision C C1 (AC-11): a failed write carried the whole row, so retried after Propose had
    /// filled the DocNo it wrote the blank back. A write carries only what was edited.
    /// </summary>
    [Fact]
    public async Task A_retried_write_never_overwrites_a_newer_value()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Fail = true;
        Field(editor, "Vendor").Value = "typed";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);

        _gate.Fail = false;
        // What Propose does while the failed write waits: a value stored by another path.
        await _indexingService.MergeFieldValuesAsync(
            vm.Rows[0].DocumentId, new Dictionary<string, string?> { ["Notes"] = "proposed" }, TestContext.Current.CancellationToken);
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("typed", await StoredAsync(vm, 0, "Vendor"));
        Assert.Equal("proposed", await StoredAsync(vm, 0, "Notes"));
    }

    /// <summary>
    /// Revision C C2: OCR finishing reloads the rows. After a failed write that showed the old
    /// value — the screen said the typed value was gone — and the status line forgot the failure.
    /// </summary>
    [Fact]
    public async Task A_reload_after_a_failure_still_shows_the_typed_value()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Fail = true;
        Field(editor, "Vendor").Value = "typed";
        await editor.SaveCommand.ExecuteAsync(null);

        await vm.ReloadRowsAsync();

        Assert.Equal("typed", vm.Rows[0].Values["Vendor"]);
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);

        _gate.Fail = false;
        Field(editor, "Notes").Value = "later";
        await vm.FlushPendingWritesAsync();
        Assert.Equal("typed", await StoredAsync(vm, 0, "Vendor"));
        Assert.Equal("later", await StoredAsync(vm, 0, "Notes"));
    }

    /// <summary>Revision C C4: a re-export that failed was never tried again, so the portal's copy stayed old.</summary>
    [Fact]
    public async Task A_failed_reexport_is_retried_by_the_next_flush()
    {
        var vm = await CreateGroupAsync(1);
        await ExportJsonAsync(vm);
        vm.Group.State = GroupState.Committed;
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        Field(editor, "Vendor").Value = "v1";
        await vm.FlushPendingWritesAsync();
        var exported = Directory.GetFiles(vm.Group.DirectoryPath, "index.json", SearchOption.AllDirectories).Single();

        using (new FileStream(exported, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Field(editor, "Vendor").Value = "v2";
            Assert.NotNull((await vm.FlushPendingWritesAsync()).Failure);
        }

        Assert.Null((await vm.FlushPendingWritesAsync()).Failure);
        var json = await File.ReadAllTextAsync(exported, TestContext.Current.CancellationToken);
        Assert.Contains("\"v2\"", json, StringComparison.Ordinal);
    }

    /// <summary>Revision C C5: a batch save that failed said nothing to Save, which then reported "Saved".</summary>
    [Fact]
    public async Task A_failed_batch_save_is_reported_and_retried()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.FailBatch = true;
        vm.BatchFields.Single(b => b.Field.Name == "Box").Value = "7";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);

        _gate.FailBatch = false;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.StartsWith("Saved ", editor.StatusText, StringComparison.Ordinal);
        Assert.Contains("\"7\"", await StoredBatchAsync(vm), StringComparison.Ordinal);
    }

    /// <summary>
    /// Revision C C7: a reload started inside another's first synchronous step (the grid's reset)
    /// chained after the wrong task, and the two filled the grid together.
    /// </summary>
    [Fact]
    public async Task A_reload_started_during_a_reload_runs_after_it()
    {
        var vm = await CreateGroupAsync(2);
        Task? nested = null;
        var resets = 0;
        vm.Rows.CollectionChanged += (_, e) =>
        {
            // Counted before the call: run inside this reset, a nested reload's own reset recursed.
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset && ++resets == 1)
            {
                nested = vm.ReloadRowsAsync();
            }
        };

        await vm.ReloadRowsAsync();
        await nested!;

        Assert.Equal(2, vm.Rows.Count);
    }

    /// <summary>
    /// Revision C C3: after one close kept the window open, every later close skipped the commit
    /// and the flush. Each close saves; only a second failure in a row leaves without it.
    /// </summary>
    [Fact]
    public async Task Closing_again_after_a_failed_close_still_saves()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Fail = true;
        Field(editor, "Vendor").Value = "typed";
        Assert.False(await editor.PrepareToCloseAsync());
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);

        _gate.Fail = false;
        editor.CommitPendingEdit = () => Field(editor, "Notes").Value = "later";

        Assert.True(await editor.PrepareToCloseAsync());
        Assert.Equal("typed", await StoredAsync(vm, 0, "Vendor"));
        Assert.Equal("later", await StoredAsync(vm, 0, "Notes"));
    }

    /// <summary>Revision B B8 kept: told once, the second failing close leaves; a good Save starts the count again.</summary>
    [Fact]
    public async Task A_second_failing_close_leaves_and_a_good_save_resets_it()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Fail = true;
        Field(editor, "Vendor").Value = "typed";
        Assert.False(await editor.PrepareToCloseAsync());

        _gate.Fail = false;
        await editor.SaveCommand.ExecuteAsync(null);
        _gate.Fail = true;
        Field(editor, "Notes").Value = "x";
        Assert.False(await editor.PrepareToCloseAsync()); // told again: this is a new failure
        Assert.True(await editor.PrepareToCloseAsync());
    }

    /// <summary>Revision C C6: OCR or AI finishing reloaded the rows and threw away text half-typed in a box.</summary>
    [Fact]
    public async Task A_reload_commits_the_box_first()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        editor.CommitPendingEdit = () => Field(editor, "Vendor").Value = "half";

        await vm.ReloadRowsAsync();

        Assert.Equal("half", vm.Rows[0].Values["Vendor"]);
        Assert.Equal("half", await StoredAsync(vm, 0, "Vendor"));
    }

    /// <summary>
    /// Revision D D2: a cleared DocNo whose write failed showed blank, Propose filled it, and the
    /// retried blank then erased the proposed number. The fill is the newer value.
    /// </summary>
    [Fact]
    public async Task A_failed_blank_does_not_erase_what_propose_filled()
    {
        var vm = await CreateGroupAsync(1,
        [
            new FieldDefinition { Name = "DocNo", Type = FieldType.Text, Order = 0 },
            new FieldDefinition { Name = "Title", Type = FieldType.Text, Order = 1 },
        ]);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        Field(editor, "Title").Value = "A";
        await vm.FlushPendingWritesAsync();

        // Write 2 is held while DocNo is typed and cleared, so write 3 carries the blank DocNo with
        // a real change (Title), and fails: the database never had a DocNo, the screen shows none.
        _gate.Hold = (2, TimeSpan.FromMilliseconds(300));
        _gate.FailWrite = 3;
        Field(editor, "Title").Value = "B";
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Field(editor, "Title").Value = "C";
        Field(editor, "DocNo").Value = "5";
        Field(editor, "DocNo").Value = null;
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Save failed", editor.StatusText, StringComparison.Ordinal);
        vm.ConfirmProposal = _ => true;
        await vm.ProposeDocumentsCommand.ExecuteAsync(null);
        var proposed = await StoredAsync(vm, 0, "DocNo");
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrEmpty(proposed));
        Assert.Equal(proposed, await StoredAsync(vm, 0, "DocNo"));
        Assert.Equal(proposed, vm.Rows[0].Values["DocNo"]);
    }

    /// <summary>Revision D D3: a failed write whose every field was edited again left an empty entry: a false "Save failed".</summary>
    [Fact]
    public async Task A_failure_overtaken_by_a_newer_edit_leaves_nothing_unsaved()
    {
        var vm = await CreateGroupAsync(1);
        vm.SelectedRow = vm.Rows[0];
        using var editor = new RecordEditorViewModel(vm);
        _gate.Hold = (1, TimeSpan.FromMilliseconds(300));
        _gate.FailWrite = 1;
        Field(editor, "Vendor").Value = "a1";
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Field(editor, "Vendor").Value = "a2"; // queued while a1 is held, then fails
        await vm.FlushPendingWritesAsync();
        Assert.Equal("a2", await StoredAsync(vm, 0, "Vendor"));

        await vm.ReloadRowsAsync();
        Assert.DoesNotContain("Save failed", editor.StatusText, StringComparison.Ordinal);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Contains("0 pages written", editor.StatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// Revision C C9 (AC-12): the form's ScrollViewer took Ctrl+PageDown before the window's
    /// KeyBinding saw it, so from a box the page never changed and the next page's values were typed
    /// over this one. The window now reads the key on the way down, before any control.
    /// </summary>
    [Theory]
    [InlineData(System.Windows.Input.Key.PageDown, System.Windows.Input.ModifierKeys.Control, 1)]
    [InlineData(System.Windows.Input.Key.PageUp, System.Windows.Input.ModifierKeys.Control, -1)]
    [InlineData(System.Windows.Input.Key.PageDown, System.Windows.Input.ModifierKeys.None, 0)]
    [InlineData(System.Windows.Input.Key.PageDown, System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift, 0)]
    public void Page_keys_reach_the_window_from_a_form_box(
        System.Windows.Input.Key key, System.Windows.Input.ModifierKeys modifiers, int step) =>
        Assert.Equal(step, FgScanner.App.Views.Dialogs.RecordEditorWindow.PageStep(key, modifiers));
}
