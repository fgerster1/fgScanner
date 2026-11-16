using System.Collections;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FgScanner.Core.Index;
using FgScanner.Data;

namespace FgScanner.App.Views;

/// <summary>
/// One entry-grid row (= one document). Cell values bind via the indexer ("Values[Vendor]");
/// per-cell validation surfaces through INotifyDataErrorInfo so the DataGrid highlights
/// invalid cells with the reason (PLAN §5.4).
/// </summary>
public sealed class DocumentRow : ObservableObject
{
    public required Guid DocumentId { get; init; }

    public required Guid PageId { get; init; }

    public required int Sequence { get; init; }

    public required string ImageName { get; init; }

    public required string ImagePath { get; init; }

    /// <summary>The folder the image lives in; shown so a group's location is visible in the grid.</summary>
    public required string Folder { get; init; }

    public required string OcrStatus { get; init; }

    public required string AiStatus { get; init; }

    /// <summary>The stored OCR state, for View OCR's "why is there no text" sentence.</summary>
    public FgScanner.Data.OcrStatus OcrState { get; init; }

    public bool IsBlank { get; init; }

    /// <summary>Recognised text, surfaced read-only in the detail pane.</summary>
    public string? OcrText { get; init; }

    /// <summary>AI-generated description, surfaced read-only in the detail pane.</summary>
    public string? AiDescription { get; init; }

    public required RowValues Values { get; init; }
}

public sealed class RowValues(IReadOnlyList<FieldDefinition> fields) : INotifyPropertyChanged, INotifyDataErrorInfo
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    /// <summary>
    /// Raised after a cell value changes, with the field's name, so the VM writes that field. A
    /// write of the whole row put back, on a retry, values stored since by another path (Revision C C1).
    /// </summary>
    public event Action<string>? ValueChanged;

    public bool HasErrors => _errors.Count > 0;

    public IReadOnlyList<FieldDefinition> Fields { get; } = fields;

    public string? this[string fieldName]
    {
        get => _values.GetValueOrDefault(fieldName);
        set
        {
            _values[fieldName] = value;
            Revalidate(fieldName);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs($"Item[{fieldName}]"));
            ValueChanged?.Invoke(fieldName);
        }
    }

    public IReadOnlyDictionary<string, string?> Snapshot() => new Dictionary<string, string?>(_values);

    public void Load(IReadOnlyDictionary<string, string?> values)
    {
        _values.Clear();
        foreach (var (key, value) in values)
        {
            _values[key] = value;
        }

        foreach (var field in Fields)
        {
            Revalidate(field.Name);
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    public IEnumerable GetErrors(string? propertyName)
    {
        if (propertyName is null)
        {
            return _errors.Values;
        }

        var field = ExtractField(propertyName);
        return field is not null && _errors.TryGetValue(field, out var error) ? new[] { error } : Array.Empty<string>();
    }

    private static string? ExtractField(string propertyName) =>
        propertyName.StartsWith("Item[", StringComparison.Ordinal) && propertyName.EndsWith(']')
            ? propertyName[5..^1]
            : null;

    private void Revalidate(string fieldName)
    {
        var field = Fields.FirstOrDefault(f => string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase));

        // A batch field is answered once per group and its cells are read-only here, so a missing
        // required value is one complaint on the group (IndexingService.ValidateAsync), not the same
        // complaint on every page in a cell the operator cannot type into.
        if (field is null || field.Scope == FieldScope.Batch)
        {
            return;
        }

        var error = FieldValidator.Validate(
            field.ToIndexFieldDef(),
            _values.GetValueOrDefault(fieldName),
            IndexingService.ParseChoices(field.ListChoicesJson));
        if (error is null)
        {
            _errors.Remove(fieldName);
        }
        else
        {
            _errors[fieldName] = error;
        }

        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs($"Item[{fieldName}]"));
    }
}
