using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace DackelFxp.App.ViewModels;

/// <summary>
/// Replaces all items with a single notification. Assigning a new collection instead would make
/// the DataGrid forget the sort order chosen by the user.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
