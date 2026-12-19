using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using DackelFxp.Core.Sites;
using DackelFxp.Ftp;

namespace DackelFxp.App.Views.Dialogs;

public sealed record FlashFxpSelection(IReadOnlyList<Site> Sites, bool IncludeLoginCommands);

public partial class FlashFxpImportWindow : Window
{
    public FlashFxpImportWindow() => InitializeComponent();

    public FlashFxpImportWindow(FlashFxpPreview preview) : this()
    {
        Title = Lang.T("Aus FlashFXP importieren", "Import from FlashFXP");
        DataContext = new FlashFxpPreviewModel(preview);
    }

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FlashFxpPreviewModel model) return;
        Close(new FlashFxpSelection(model.SelectedSites(), LoginCommands.IsChecked == true));
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}

public sealed class FlashFxpPreviewModel
{
    private readonly FlashFxpPreviewNode _root = new(Lang.T("Alle Sites", "All sites"));
    private readonly List<FlashFxpPreviewNode> _leaves = [];

    public FlashFxpPreviewModel(FlashFxpPreview preview)
    {
        IsSiteFile = preview.IsSiteFile;
        HasLoginCommands = preview.Sites.Any(site => site.LoginCommands.Length > 0);
        var groups = new Dictionary<(FlashFxpPreviewNode, string), FlashFxpPreviewNode>();
        foreach (var site in preview.Sites.OrderBy(site => site.Group).ThenBy(site => site.Name))
        {
            var parent = _root;
            foreach (var name in site.Group.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!groups.TryGetValue((parent, name), out var node))
                {
                    node = new(name, parent);
                    groups.Add((parent, name), node);
                    parent.Children.Add(node);
                }
                parent = node;
            }
            var leaf = new FlashFxpPreviewNode(site.Name, parent, site);
            parent.Children.Add(leaf);
            _leaves.Add(leaf);
        }
    }

    public FlashFxpPreviewNode[] Roots => [_root];
    public bool IsSiteFile { get; }
    public bool HasLoginCommands { get; }
    public string Instructions => IsSiteFile
        ? Lang.T("Wähle Sites oder Ordner aus. Passwörter aus Sites.dat werden beim Verbinden abgefragt.",
            "Select sites or folders. Sites.dat passwords are requested when you connect.")
        : Lang.T("Wähle Sites oder Ordner aus. Bestehende Sites werden übersprungen.",
            "Select sites or folders. Existing sites are skipped.");
    public string LoginCommandsLabel => Lang.T("FTP-Befehle übernehmen, die bei jeder Anmeldung ausgeführt werden",
        "Import FTP commands that run on every login");
    public string ImportLabel => Lang.T("Importieren", "Import");
    public IReadOnlyList<Site> SelectedSites() => _leaves.Where(node => node.IsChecked == true).Select(node => node.Site!).ToList();
}

public sealed class FlashFxpPreviewNode(string label, FlashFxpPreviewNode? parent = null, Site? site = null) : ObservableObject
{
    private bool? _isChecked = true;
    public string Label { get; } = label;
    public Site? Site { get; } = site;
    public List<FlashFxpPreviewNode> Children { get; } = [];

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (value is not bool selected) return;
            SetAll(selected);
            parent?.UpdateFromChildren();
        }
    }

    private void SetAll(bool selected)
    {
        SetProperty(ref _isChecked, (bool?)selected, nameof(IsChecked));
        foreach (var child in Children) child.SetAll(selected);
    }

    private void UpdateFromChildren()
    {
        bool? value = Children.All(child => child.IsChecked == true) ? true
            : Children.All(child => child.IsChecked == false) ? false : null;
        SetProperty(ref _isChecked, value, nameof(IsChecked));
        parent?.UpdateFromChildren();
    }
}
