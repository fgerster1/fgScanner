using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using FgScanner.App.Services;

namespace FgScanner.App.Views.Dialogs;

/// <summary>
/// One page's index values as a form, beside the page itself, above the rest of the group
/// (SPEC-2026-002). The grid alone means scrolling sideways past columns to reach a field while the
/// page it belongs to is 300px wide in the corner.
///
/// Modal, like the page viewer: the editor works on the Groups grid's own rows, and two surfaces
/// editing them at once would each show the other's values stale.
/// </summary>
public partial class RecordEditorWindow : Window
{
    private readonly RecordEditorViewModel _editor;
    private readonly ZoomController _zoom = new();
    private readonly FitPolicy _fit;

    private RecordEditorLayout _layout = new(0, 0);

    /// <summary>Set once the operator has moved something, so a restore arriving late cannot undo it.</summary>
    private bool _layoutTouched;

    public RecordEditorWindow(RecordEditorViewModel editor)
    {
        InitializeComponent();
        _fit = new FitPolicy(_zoom);
        _editor = editor;
        DataContext = editor;
        editor.FieldsRebuilt += RebuildColumns;
        editor.CommitPendingEdit = CommitFocusedBox;
        Closed += (_, _) =>
        {
            editor.FieldsRebuilt -= RebuildColumns;
            editor.CommitPendingEdit = null;
        };
        AddHandler(TextLengthGuard.RefusedEvent, new EventHandler<LengthRefusedEventArgs>(OnLengthRefused));
    }

    /// <summary>Shows the editor over the main window and returns when it closes.</summary>
    public static void ShowModal(RecordEditorViewModel editor)
    {
        var window = new RecordEditorWindow(editor) { Owner = Application.Current?.MainWindow };
        window.ShowDialog();
    }

    /// <summary>A refused paste says why on the status line, which is the group's own.</summary>
    private void OnLengthRefused(object? sender, LengthRefusedEventArgs e) => _editor.StatusText = e.Message;

    /// <summary>
    /// Delete removes the page — except where the key belongs to the text being typed. A TextBox
    /// consumes it itself, but a ComboBox does not: tabbing to a list field and pressing Delete to
    /// clear the choice would otherwise send the page to the Trash with no confirmation.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Read on the way down, before any control: as a KeyBinding the page keys never arrived
        // from a form box — the form's ScrollViewer takes PageDown/PageUp for itself — so the page
        // stayed put and the next page's values were typed over this one (Revision C C9).
        // Not with a list's drop-down open (it holds the mouse capture while open): the list's
        // binding would follow the new page and its pick land there (Revision D D5).
        if (PageStep(e.Key, Keyboard.Modifiers) is var step and not 0 && Mouse.Captured is not ComboBox { IsDropDownOpen: true })
        {
            var command = step > 0 ? _editor.NextPageCommand : _editor.PreviousPageCommand;
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key != Key.Delete || EditingText() || FocusIsInTheForm())
        {
            return;
        }

        if (_editor.DeletePageCommand.CanExecute(null))
        {
            _editor.DeletePageCommand.Execute(null);
        }

        e.Handled = true;
    }

    /// <summary>+1 for Ctrl+PageDown, -1 for Ctrl+PageUp, 0 for any other key.</summary>
    public static int PageStep(Key key, ModifierKeys modifiers) =>
        modifiers != ModifierKeys.Control ? 0 : key switch
        {
            Key.PageDown => 1,
            Key.PageUp => -1,
            _ => 0,
        };

    private static bool EditingText() =>
        Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;

    private bool FocusIsInTheForm() =>
        Keyboard.FocusedElement is System.Windows.Media.Visual focused && FormScroller.IsAncestorOf(focused);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RebuildColumns();
        _ = RestoreLayoutAsync();
    }

    /// <summary>
    /// Writes the box being typed in into its field, by its binding rather than by moving focus:
    /// moving focus past the last field lands on a toolbar button, where Delete sends the page to
    /// the Trash (OnPreviewKeyDown). A grid cell mid-edit is committed the grid's own way.
    /// </summary>
    private void CommitFocusedBox()
    {
        // A reload asks too (ReloadStarting), and the focus belongs to this window's thread.
        if (!Dispatcher.CheckAccess())
        {
            return;
        }

        if (Keyboard.FocusedElement is DependencyObject focused && FindAncestor<DatePicker>(focused) is { } picker)
        {
            // A typed date sits in the picker's own box, which has no binding to update; the picker
            // only parses it when it loses focus, and Ctrl+PageDown and Esc never take it (B7).
            // Emptied, it clears the date (Revision C C8); text that is not a date is left alone.
            if (string.IsNullOrWhiteSpace(picker.Text))
            {
                picker.SelectedDate = null;
            }
            else if (DateTime.TryParse(picker.Text, CultureInfo.CurrentCulture, DateTimeStyles.None, out var typed))
            {
                picker.SelectedDate = typed;
            }
        }
        else if (Keyboard.FocusedElement is TextBox box)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }

        EntryGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
    }

    private static T? FindAncestor<T>(DependencyObject start)
        where T : DependencyObject
    {
        for (var node = start; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is T match)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>The flush before closing is running; a second Esc or × waits for it rather than starting another.</summary>
    private bool _closing;

    /// <summary>Set only on the way out, so the Close() that follows the saving goes straight through.</summary>
    private bool _mayClose;

    /// <summary>Set when a close was kept open for a slow or broken save; the next such close goes.</summary>
    private bool _toldNotSaved;

    /// <summary>
    /// Esc, Close and the window's × all come here, every time: each close commits the box and
    /// waits for the queued writes, so the Groups grid the operator returns to shows what was typed.
    /// The form is disabled meanwhile, because text typed during the wait would be lost with the
    /// window. A failed write, or one still running after 10 seconds, keeps the window open with
    /// the reason (Franz, Revision B B8); a second close that fails the same way goes.
    /// </summary>
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_mayClose)
        {
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        PaneGrid.IsEnabled = false;
        var leave = false;
        try
        {
            var prepare = _editor.PrepareToCloseAsync();
            if (await Task.WhenAny(prepare, Task.Delay(TimeSpan.FromSeconds(10))) != prepare)
            {
                leave = _toldNotSaved;
                _toldNotSaved = true;
                _editor.StatusText = "Still saving — the database is busy (a backup or OCR may be running). "
                    + "Close again to leave; the values stay queued and are written when it is free.";
            }
            else
            {
                // The editor decides a failed write: it keeps the window open once and says why.
                leave = await prepare;
            }

            if (leave)
            {
                await SaveLayoutAsync();
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Saving before the record editor closed for group {GroupId}", _editor.Group.Id);
            _editor.StatusText = $"Save failed: {ex.Message} — press Save to try again, or Close again to leave without it.";
            leave = _toldNotSaved;
            _toldNotSaved = true;
        }
        finally
        {
            PaneGrid.IsEnabled = true;
            _closing = false;
        }

        if (leave)
        {
            _mayClose = true;
            // Queued, never called here: with nothing to write every await above finishes at once,
            // so this still runs inside the Closing event, where WPF refuses Close() and the app
            // died (the AC-7 walk, 2026-12-15).
            _ = Dispatcher.BeginInvoke(Close);
        }
    }

    private void RebuildColumns() => EntryGridColumns.Build(EntryGrid, _editor.Fields);

    /// <summary>
    /// Restores the sizes this group was last left at, clamped to this window — a layout saved on the
    /// dev machine's monitor would otherwise push a pane off the station's screen.
    /// </summary>
    private async Task RestoreLayoutAsync()
    {
        try
        {
            // The panes' own room, not the window's: the window also carries the toolbar, the status
            // line and the margins, so clamping against it would restore a top pane taller than its
            // row can be and squeeze the page list below the minimum the store believes it kept.
            _layout = await _editor.Layout.LoadAsync(_editor.Group.Id, TopGrid.ActualWidth, PaneGrid.ActualHeight);

            // A pane not yet measured reports zero room, and half of nothing would open the form at
            // its minimum. A divider dragged while this read was in flight wins: restoring over it
            // would undo a drag the operator has already watched take effect.
            if (_layout.FormWidth > 0 && _layout.TopHeight > 0 && !_layoutTouched)
            {
                FormColumn.Width = new GridLength(_layout.FormWidth);
                TopRow.Height = new GridLength(_layout.TopHeight);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Restoring the record editor layout for group {GroupId}", _editor.Group.Id);
        }
    }

    /// <summary>
    /// Saved on release and on close rather than on close alone: a size that survives only if the
    /// window is closed the expected way is not remembered in any sense the user would recognise.
    /// </summary>
    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _layoutTouched = true;
        _ = SaveLayoutAsync();
    }

    private async Task SaveLayoutAsync()
    {
        try
        {
            _layout = new RecordEditorLayout(FormColumn.ActualWidth, TopRow.ActualHeight);
            await _editor.Layout.SaveAsync(_editor.Group.Id, _layout);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Saving the record editor layout for group {GroupId}", _editor.Group.Id);
        }
    }

    /// <summary>
    /// No line breaks are stored (§05 Q3), so Enter has nothing to do in any text field. It moves to the
    /// next field instead, which is what a typist pressing it expects.
    /// </summary>
    private void OnFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));

            // Enter walks the form and must not walk out of it. Past the last field the next stop
            // is a toolbar button, where Delete no longer clears a value — it sends the page to
            // the Trash (OnPreviewKeyDown), and an operator who thinks they are still typing has
            // no reason to expect that.
            if (!FocusIsInTheForm())
            {
                box.Focus();
            }

            e.Handled = true;
        }
    }

    /// <summary>Each newly selected page opens showing all of itself, as the Groups preview does.</summary>
    private void OnImageChanged(object sender, System.Windows.Data.DataTransferEventArgs e)
    {
        var path = _editor.SelectedRow?.ImagePath;
        var missing = PageImage.Source is null && path is not null;
        ImageMissingText.Text = missing ? $"Image file not found:\n{path}" : "";
        ImageMissingText.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        FitImage();
    }

    private void FitImage()
    {
        if (PageImage.Source is BitmapSource image)
        {
            var layout = ImageLayout.Of(image);
            _fit.Fit(layout.Width, layout.Height, ImageScroller.ViewportWidth, ImageScroller.ViewportHeight, layout.MaxScale);
        }

        ApplyZoom();
    }

    /// <summary>
    /// Dragging a divider resizes the image pane; the page keeps fitting until the user zooms.
    /// ScrollChanged, not SizeChanged: the ScrollViewer publishes its new viewport only afterwards,
    /// so a re-fit there would use the previous size.
    /// </summary>
    private void OnImageScrollerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if ((e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) && PageImage.Source is BitmapSource image)
        {
            var layout = ImageLayout.Of(image);
            _fit.ViewportResized(layout.Width, layout.Height, e.ViewportWidth, e.ViewportHeight, layout.MaxScale);
            ApplyZoom();
        }
    }

    private void OnImageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        if (e.Delta > 0)
        {
            _fit.In();
        }
        else
        {
            _fit.Out();
        }

        ApplyZoom();
        e.Handled = true;
    }

    private void OnZoomIn(object sender, RoutedEventArgs e)
    {
        _fit.In();
        ApplyZoom();
    }

    private void OnZoomOut(object sender, RoutedEventArgs e)
    {
        _fit.Out();
        ApplyZoom();
    }

    private void OnFit(object sender, RoutedEventArgs e) => FitImage();

    private void OnActualSize(object sender, RoutedEventArgs e)
    {
        _fit.Reset();
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        PageScale.ScaleX = _zoom.Scale;
        PageScale.ScaleY = _zoom.Scale;
        ZoomText.Text = PageImage.Source is null
            ? ""
            : (_zoom.Scale * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    }
}
