using DackelFxp.App.Views.Dialogs;
using DackelFxp.Core.Sites;

namespace DackelFxp.App.Tests;

public sealed class FlashFxpPreviewTests
{
    [Fact]
    public void Selection_Can_Include_A_Site_A_Folder_Or_Everything()
    {
        var first = new Site { Name = "First", Group = "Folder" };
        var second = new Site { Name = "Second", Group = "Folder/Nested" };
        var third = new Site { Name = "Third" };
        var preview = new FlashFxpPreviewModel(new([first, second, third], 0, false));
        var all = Assert.Single(preview.Roots);
        var folder = Assert.Single(all.Children, node => node.Label == "Folder");
        var leaf = Assert.Single(folder.Children, node => node.Site == first);

        all.IsChecked = false;
        Assert.Empty(preview.SelectedSites());
        leaf.IsChecked = true;
        Assert.Null(folder.IsChecked);
        Assert.Null(all.IsChecked);
        Assert.Same(first, Assert.Single(preview.SelectedSites()));
        folder.IsChecked = true;
        Assert.Equal(new[] { first, second }, preview.SelectedSites());
        all.IsChecked = true;
        Assert.Equal(3, preview.SelectedSites().Count);
    }
}
