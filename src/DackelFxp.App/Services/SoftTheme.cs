using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace DackelFxp.App.Services;

/// <summary>
/// The default dark and light themes with the colors of the Rust version (egui's default dark and light palettes).
/// They inherit from the Fluent dark/light themes and replace their brushes. The Fluent brushes are resolved inside
/// the base theme, so overriding the Fluent system colors alone has no effect on the controls.
/// </summary>
public static class SoftTheme
{
    public static readonly ThemeVariant Dark = new("SoftDark", ThemeVariant.Dark);
    public static readonly ThemeVariant Light = new("SoftLight", ThemeVariant.Light);

    private sealed record Palette
    {
        /// <summary>Window and list background.</summary>
        public required Color Panel { get; init; }
        /// <summary>Every second list row and the header of the inactive pane.</summary>
        public required Color Faint { get; init; }
        public required Color Field { get; init; }
        public required Color FieldBorder { get; init; }
        public required Color Line { get; init; }
        public required Color Text { get; init; }
        /// <summary>Text on buttons, menus and in input fields.</summary>
        public required Color ControlText { get; init; }
        public required Color StrongText { get; init; }
        public required Color Control { get; init; }
        public required Color ControlHover { get; init; }
        public required Color ControlPressed { get; init; }
        public required Color HoverBorder { get; init; }
        public required Color Selection { get; init; }
        public required Color SelectionText { get; init; }
        /// <summary>Header of the active pane: a quarter of the selection color over the panel.</summary>
        public required Color ActivePane { get; init; }
    }

    private static Color Gray(byte value) => Color.FromRgb(value, value, value);

    private static readonly Palette DarkPalette = new()
    {
        Panel = Gray(27), Faint = Gray(32), Field = Gray(10), FieldBorder = Gray(10), Line = Gray(60),
        Text = Gray(140), ControlText = Gray(215), StrongText = Gray(255),
        Control = Gray(50), ControlHover = Gray(64), ControlPressed = Gray(40), HoverBorder = Gray(150),
        Selection = Color.FromRgb(0, 92, 128), SelectionText = Color.FromRgb(192, 222, 255), ActivePane = Color.FromRgb(20, 43, 52),
    };

    private static readonly Palette LightPalette = new()
    {
        // White fields would be invisible on the light panel, so they get a thin border.
        Panel = Gray(248), Faint = Gray(253), Field = Gray(255), FieldBorder = Gray(215), Line = Gray(190),
        Text = Gray(80), ControlText = Gray(60), StrongText = Gray(0),
        Control = Gray(230), ControlHover = Gray(220), ControlPressed = Gray(165), HoverBorder = Gray(105),
        Selection = Color.FromRgb(144, 209, 255), SelectionText = Color.FromRgb(0, 83, 125), ActivePane = Color.FromRgb(222, 238, 250),
    };

    /// <summary>Makes both themes available; which one is used is decided by the theme variant.</summary>
    public static void Register(Application app)
    {
        var resources = new ResourceDictionary();
        resources.ThemeDictionaries[Dark] = Create(DarkPalette);
        resources.ThemeDictionaries[Light] = Create(LightPalette);
        app.Resources.MergedDictionaries.Add(resources);
    }

    private static ResourceDictionary Create(Palette p)
    {
        var result = new ResourceDictionary();

        void Set(Color color, params string[] keys)
        {
            var brush = new SolidColorBrush(color);
            foreach (var key in keys) result[key] = brush;
        }

        // One color for all states of a control part, e.g. "ButtonForeground" + "", "PointerOver", "Pressed".
        void SetStates(Color color, string key, params string[] states) => Set(color, [.. states.Select(state => key + state)]);

        // Own areas of the program (see Styles.axaml).
        Set(p.Line, "AreaLineBrush");
        Set(p.Panel, "AreaHeaderBrush");
        Set(p.Faint, "PaneHeaderBrush", "AlternateRowBrush");
        Set(p.ActivePane, "ActivePaneHeaderBrush");
        Set(p.SelectionText, "SelectedRowTextBrush");
        Set(p.Text, "LogTextBrush");

        // General Fluent brushes.
        result["SystemAccentColor"] = p.Selection;
        result["ControlCornerRadius"] = new CornerRadius(6);
        result["OverlayCornerRadius"] = new CornerRadius(6);
        Set(p.Panel, "SystemRegionBrush", "SystemControlBackgroundAltHighBrush", "SystemControlPageBackgroundAltHighBrush",
            "SystemControlBackgroundChromeMediumBrush", "SystemControlBackgroundChromeMediumLowBrush", "SystemControlTransientBackgroundBrush");
        Set(p.Text, "SystemControlForegroundBaseHighBrush", "SystemControlPageTextBaseHighBrush",
            "SystemControlForegroundBaseMediumHighBrush", "SystemControlForegroundBaseMediumBrush", "SystemControlPageTextBaseMediumBrush");
        Set(p.Line, "SystemControlForegroundBaseLowBrush", "SystemControlForegroundBaseMediumLowBrush",
            "SystemControlBackgroundBaseLowBrush", "SystemControlTransientBorderBrush");
        Set(p.StrongText, "SystemControlHighlightAltBaseHighBrush", "SystemControlHighlightBaseHighBrush", "SystemControlFocusVisualPrimaryBrush");
        Set(p.Selection, "SystemControlHighlightAccentBrush", "SystemControlForegroundAccentBrush", "SystemControlBackgroundAccentBrush",
            "SystemControlHighlightAltAccentBrush", "SystemControlHighlightListAccentLowBrush",
            "SystemControlHighlightListAccentMediumBrush", "SystemControlHighlightListAccentHighBrush");
        Set(p.ControlHover, "SystemControlHighlightListLowBrush");
        Set(p.ControlPressed, "SystemControlHighlightListMediumBrush");

        // Buttons (also the spinner buttons of number fields).
        foreach (var button in new[] { "Button", "RepeatButton", "ToggleButton" })
        {
            Set(p.Control, button + "Background", button + "BackgroundDisabled");
            Set(p.ControlHover, button + "BackgroundPointerOver");
            Set(p.ControlPressed, button + "BackgroundPressed");
            Set(p.HoverBorder, button + "BorderBrushPointerOver");
            Set(p.ControlText, button + "Foreground");
            SetStates(p.StrongText, button + "Foreground", "PointerOver", "Pressed");
        }

        Set(Colors.Transparent, "RepeatButtonBackgroundDisabled");

        // Text and number fields.
        SetStates(p.Field, "TextControlBackground", "", "PointerOver", "Focused");
        Set(p.Panel, "TextControlBackgroundDisabled");
        SetStates(p.FieldBorder, "TextControlBorderBrush", "", "Disabled");
        Set(p.HoverBorder, "TextControlBorderBrushPointerOver");
        Set(p.SelectionText, "TextControlBorderBrushFocused");
        SetStates(p.ControlText, "TextControlForeground", "", "PointerOver", "Focused");
        Set(p.Selection, "TextControlSelectionHighlightColor");
        Set(p.ControlText, "TextControlButtonForeground");
        Set(p.StrongText, "TextControlButtonForegroundPointerOver");

        // Combo boxes look like buttons.
        Set(p.Control, "ComboBoxBackground", "ComboBoxBackgroundUnfocused", "ComboBoxBackgroundDisabled");
        Set(p.ControlHover, "ComboBoxBackgroundPointerOver");
        Set(p.ControlPressed, "ComboBoxBackgroundPressed");
        SetStates(p.Control, "ComboBoxBorderBrush", "", "Disabled");
        SetStates(p.HoverBorder, "ComboBoxBorderBrush", "PointerOver", "Pressed");
        SetStates(p.ControlText, "ComboBoxForeground", "", "Focused", "FocusedPressed");
        SetStates(p.ControlText, "ComboBoxDropDownGlyphForeground", "", "Focused", "FocusedPressed");
        Set(p.Text, "ComboBoxPlaceHolderForeground", "ComboBoxPlaceHolderForegroundFocusedPressed");
        Set(p.Panel, "ComboBoxDropDownBackground");
        Set(p.Line, "ComboBoxDropDownBorderBrush");
        Set(p.ControlHover, "ComboBoxItemBackgroundPointerOver");
        Set(p.ControlPressed, "ComboBoxItemBackgroundPressed");
        SetStates(p.Selection, "ComboBoxItemBackgroundSelected", "", "PointerOver", "Pressed");
        Set(p.ControlText, "ComboBoxItemForeground");
        SetStates(p.StrongText, "ComboBoxItemForeground", "PointerOver", "Pressed");
        SetStates(p.SelectionText, "ComboBoxItemForegroundSelected", "", "PointerOver", "Pressed");

        // Check boxes: the box keeps its gray, only the check mark appears.
        foreach (var state in new[] { "Checked", "Unchecked", "Indeterminate" })
        {
            Set(p.ControlText, "CheckBoxForeground" + state);
            SetStates(p.StrongText, "CheckBoxForeground" + state, "PointerOver", "Pressed");
            Set(p.Control, "CheckBoxCheckBackgroundFill" + state, "CheckBoxCheckBackgroundFill" + state + "Disabled");
            Set(p.ControlHover, "CheckBoxCheckBackgroundFill" + state + "PointerOver");
            Set(p.ControlPressed, "CheckBoxCheckBackgroundFill" + state + "Pressed");
            SetStates(p.Line, "CheckBoxCheckBackgroundStroke" + state, "", "Disabled");
            SetStates(p.HoverBorder, "CheckBoxCheckBackgroundStroke" + state, "PointerOver", "Pressed");
            SetStates(p.StrongText, "CheckBoxCheckGlyphForeground" + state, "", "PointerOver", "Pressed");
            Set(p.Text, "CheckBoxCheckGlyphForeground" + state + "Disabled");
        }

        // Menus and tool tips.
        Set(p.Panel, "MenuFlyoutPresenterBackground", "FlyoutPresenterBackground", "ToolTipBackground");
        Set(p.Line, "MenuFlyoutPresenterBorderBrush", "FlyoutBorderThemeBrush", "ToolTipBorderBrush");
        Set(p.ControlText, "MenuFlyoutItemForeground", "MenuFlyoutSubItemChevron", "ToolTipForeground");
        SetStates(p.StrongText, "MenuFlyoutItemForeground", "PointerOver", "Pressed");
        SetStates(p.StrongText, "MenuFlyoutSubItemChevron", "PointerOver", "Pressed", "SubMenuOpened");
        SetStates(p.Text, "MenuFlyoutItemKeyboardAcceleratorTextForeground", "", "PointerOver", "Pressed");
        Set(p.ControlHover, "MenuFlyoutItemBackgroundPointerOver");
        Set(p.ControlPressed, "MenuFlyoutItemBackgroundPressed");

        // Tabs: the selected one is filled instead of underlined.
        SetStates(p.Selection, "TabItemHeaderBackgroundSelected", "", "PointerOver", "Pressed");
        SetStates(p.SelectionText, "TabItemHeaderForegroundSelected", "", "PointerOver", "Pressed");
        Set(p.ControlText, "TabItemHeaderForegroundUnselected");
        SetStates(p.StrongText, "TabItemHeaderForegroundUnselected", "PointerOver", "Pressed");
        Set(p.ControlHover, "TabItemHeaderBackgroundUnselectedPointerOver");
        Set(Colors.Transparent, "TabItemHeaderSelectedPipeFill");

        // Trees (site manager, import).
        Set(p.ControlText, "TreeViewItemForeground");
        SetStates(p.StrongText, "TreeViewItemForeground", "PointerOver", "Pressed");
        SetStates(p.SelectionText, "TreeViewItemForegroundSelected", "", "PointerOver", "Pressed");
        Set(p.ControlHover, "TreeViewItemBackgroundPointerOver");
        Set(p.ControlPressed, "TreeViewItemBackgroundPressed");
        SetStates(p.Selection, "TreeViewItemBackgroundSelected", "", "PointerOver", "Pressed");

        // File lists and queue.
        Set(p.StrongText, "DataGridColumnHeaderForegroundBrush");
        Set(p.Panel, "DataGridColumnHeaderBackgroundBrush");
        Set(p.ControlHover, "DataGridColumnHeaderHoveredBackgroundBrush");
        Set(p.ControlPressed, "DataGridColumnHeaderPressedBackgroundBrush", "DataGridColumnHeaderDraggedBackgroundBrush");
        Set(p.Selection, "DataGridRowSelectedBackgroundBrush", "DataGridRowSelectedHoveredBackgroundBrush",
            "DataGridRowSelectedUnfocusedBackgroundBrush", "DataGridRowSelectedHoveredUnfocusedBackgroundBrush");
        result["DataGridRowHoveredBackgroundColor"] = p.Control;

        return result;
    }
}
