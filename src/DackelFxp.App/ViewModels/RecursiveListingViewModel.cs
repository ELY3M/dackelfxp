using CommunityToolkit.Mvvm.ComponentModel;
using DackelFxp.Core.Browsing;
using DackelFxp.Ftp;

namespace DackelFxp.App.ViewModels;

public sealed partial class RecursiveListingViewModel : ObservableObject
{
    private readonly IReadOnlyList<RecursiveListingEntry> _entries;
    private readonly bool _isPartial;

    public RecursiveListingViewModel(RecursiveListingResult output)
    {
        _entries = output.Entries.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToList();
        _isPartial = output.IsPartial;
        ApplySearch();
    }

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<RecursiveListingEntry> Results { get; private set; } = [];
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    partial void OnSearchChanged(string value) => ApplySearch();

    private void ApplySearch()
    {
        var query = Search.Trim();
        Results = query.Length == 0 ? _entries : _entries
            .Where(entry => entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        Summary = Lang.T($"{Results.Count} von {_entries.Count} Pfaden", $"{Results.Count} of {_entries.Count} paths");
        if (_isPartial) Summary += Lang.T(" · Liste unvollständig", " · Listing incomplete");
    }
}
