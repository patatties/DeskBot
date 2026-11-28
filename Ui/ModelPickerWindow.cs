using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DeskBot.Agent;

namespace DeskBot.Ui;

/// <summary>One model in the picker. Public so WPF can bind to it.</summary>
public sealed class ModelRow
{
    public required string Id { get; init; }
    public required string Details { get; init; }
    public bool Recommended { get; init; }
    public bool Free { get; init; }
    public int ComputerUse { get; init; }
    public int Smart { get; init; }
    public int Fast { get; init; }
    public int Price { get; init; }
    public string RecommendedMark => Recommended ? "★" : "";
    public string ComputerUseStars => ModelRating.Stars(ComputerUse);
    public string SmartStars => ModelRating.Stars(Smart);
    public string FastStars => ModelRating.Stars(Fast);
    public string PriceStars => ModelRating.Stars(Price);
    /// <summary>All stars together, to sort on an overall score.</summary>
    public int Total => ComputerUse + Smart + Fast + Price;
}

/// <summary>
/// Choose a model from a table you can sort (click a column) and filter: search text, minimum stars for Computer use / Smart / Fast /
/// Price, recommended only and free only. More stars is always better (Price ★★★ = cheapest).
/// </summary>
internal sealed class ModelPickerWindow : Window
{
    private readonly ListCollectionView _view;
    private readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, SelectionMode = DataGridSelectionMode.Single, CanUserAddRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)), RowHeight = 24,
        CanUserResizeRows = false, CanUserReorderColumns = false,
    };
    private readonly TextBox _search = new() { Width = 220, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _minUse = MinBox(), _minSmart = MinBox(), _minFast = MinBox(), _minPrice = MinBox();
    private readonly CheckBox _recommendedOnly = new() { Content = "Recommended only", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly CheckBox _freeOnly = new() { Content = "Free only", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.DimGray };
    private readonly Button _use = new() { Content = "Use this model", IsDefault = true, FontWeight = FontWeights.SemiBold, IsEnabled = false };

    /// <summary>The chosen model id, or null when cancelled.</summary>
    public string? ChosenId { get; private set; }

    /// <summary>The chosen model's details line (price, capabilities…).</summary>
    public string? ChosenDetails { get; private set; }

    public ModelPickerWindow(string title, IEnumerable<ModelChoice> models, Func<string, bool> isRecommended, string? current)
    {
        Title = $"Choose a model — {title}";
        Width = 1060;
        Height = 640;
        MinWidth = 700;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontSize = 13;
        Icon = AppIcon.Image;

        var rows = models.Select(m => new ModelRow
        {
            Id = m.Id,
            Details = DetailsOf(m),
            Recommended = isRecommended(m.Id),
            Free = m.Free,
            ComputerUse = m.Rating?.ComputerUse ?? 2,
            Smart = m.Rating?.Smart ?? 2,
            Fast = m.Rating?.Fast ?? 2,
            Price = m.Rating?.Price ?? 2,
        }).ToList();

        _view = new ListCollectionView(rows) { Filter = o => Matches((ModelRow)o) };
        // Default order: recommended first, then best at computer use, then the smartest, then the fastest.
        _view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.Recommended), ListSortDirection.Descending));
        _view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.ComputerUse), ListSortDirection.Descending));
        _view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.Smart), ListSortDirection.Descending));
        _view.SortDescriptions.Add(new SortDescription(nameof(ModelRow.Fast), ListSortDirection.Descending));
        _grid.ItemsSource = _view;

        AddColumn("★", nameof(ModelRow.RecommendedMark), nameof(ModelRow.Recommended), 34, "Recommended for DeskBot", Brushes.DarkGoldenrod);
        AddColumn("Model", nameof(ModelRow.Id), nameof(ModelRow.Id), 320, null, null);
        AddColumn("Computer use", nameof(ModelRow.ComputerUseStars), nameof(ModelRow.ComputerUse), 96, "Made for operating a computer: reading screenshots and clicking precisely", Brushes.SeaGreen);
        AddColumn("Smart", nameof(ModelRow.SmartStars), nameof(ModelRow.Smart), 70, "More capable", Brushes.DarkOrange);
        AddColumn("Fast", nameof(ModelRow.FastStars), nameof(ModelRow.Fast), 70, "Quicker answers", Brushes.DarkOrange);
        AddColumn("Price", nameof(ModelRow.PriceStars), nameof(ModelRow.Price), 70, "Cheaper (★★★ = cheapest or free)", Brushes.DarkOrange);
        AddColumn("Total", nameof(ModelRow.Total), nameof(ModelRow.Total), 50, "All stars together", null);
        AddColumn("Details", nameof(ModelRow.Details), nameof(ModelRow.Details), 200, null, Brushes.DimGray, star: true);

        // Filters.
        var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        filters.Children.Add(new TextBlock { Text = "Search", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        filters.Children.Add(_search);
        foreach (var (label, box) in new[] { ("Computer use", _minUse), ("Smart", _minSmart), ("Fast", _minFast), ("Price", _minPrice) })
        {
            filters.Children.Add(new TextBlock { Text = $"{label} at least", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 6, 0) });
            filters.Children.Add(box);
            box.SelectionChanged += (_, _) => Refresh();
        }
        filters.Children.Add(_recommendedOnly);
        if (rows.Any(r => r.Free) && rows.Any(r => !r.Free)) filters.Children.Add(_freeOnly);
        _search.TextChanged += (_, _) => Refresh();
        _recommendedOnly.Click += (_, _) => Refresh();
        _freeOnly.Click += (_, _) => Refresh();

        var legend = new TextBlock
        {
            Text = "More stars is better. Computer use = made for reading screenshots and clicking (★★★ = trained for it), Smart = more capable, Fast = quicker, Price = cheaper (★★★ = cheapest or free). " +
                   "Click a column header to sort. Stars are rough estimates from the model family, size and list price.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 8),
        };

        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        _use.Click += (_, _) => Accept();
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_use);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_count);

        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(filters, Dock.Top);
        DockPanel.SetDock(legend, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(filters);
        root.Children.Add(legend);
        root.Children.Add(bottom);
        root.Children.Add(_grid);
        Content = root;

        _grid.SelectionChanged += (_, _) => _use.IsEnabled = _grid.SelectedItem is ModelRow;
        _grid.MouseDoubleClick += (_, e) => { if (_grid.SelectedItem is ModelRow) Accept(); };
        _grid.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && _grid.SelectedItem is ModelRow) { e.Handled = true; Accept(); } };

        Loaded += (_, _) =>
        {
            if (current is not null && rows.FirstOrDefault(r => r.Id.Equals(current, StringComparison.OrdinalIgnoreCase)) is { } row)
            {
                _grid.SelectedItem = row;
                _grid.ScrollIntoView(row);
                _use.IsEnabled = true;
            }
            _search.Focus();
            Refresh();
        };
    }

    private void AddColumn(string header, string binding, string sortPath, double width, string? tip, Brush? color, bool star = false)
    {
        var style = new Style(typeof(TextBlock));
        if (color is not null) style.Setters.Add(new Setter(TextBlock.ForegroundProperty, color));
        style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        var column = new DataGridTextColumn
        {
            Header = tip is null ? header : new TextBlock { Text = header, ToolTip = tip },
            Binding = new Binding(binding),
            SortMemberPath = sortPath,
            ElementStyle = style,
            Width = star ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
            MinWidth = Math.Min(width, 120),
        };
        _grid.Columns.Add(column);
    }

    private static ComboBox MinBox()
    {
        var box = new ComboBox { Width = 92 };
        foreach (var label in new[] { "any", "★", "★★", "★★★" }) box.Items.Add(label);
        box.SelectedIndex = 0;
        return box;
    }

    private bool Matches(ModelRow r)
    {
        var text = _search.Text.Trim();
        if (text.Length > 0 && !r.Id.Contains(text, StringComparison.OrdinalIgnoreCase) &&
            !r.Details.Contains(text, StringComparison.OrdinalIgnoreCase)) return false;
        if (r.ComputerUse < _minUse.SelectedIndex || r.Smart < _minSmart.SelectedIndex || r.Fast < _minFast.SelectedIndex || r.Price < _minPrice.SelectedIndex) return false;
        if (_recommendedOnly.IsChecked == true && !r.Recommended) return false;
        if (_freeOnly.IsChecked == true && !r.Free) return false;
        return true;
    }

    private void Refresh()
    {
        _view.Refresh();
        _count.Text = $"{_view.Count} of {_view.SourceCollection.Cast<object>().Count()} models";
    }

    private void Accept()
    {
        if (_grid.SelectedItem is not ModelRow row) return;
        ChosenId = row.Id;
        ChosenDetails = row.Details;
        DialogResult = true;
    }

    /// <summary>The details part of a model's label (without its id and the old "★ Recommended" prefix).</summary>
    private static string DetailsOf(ModelChoice m)
    {
        var label = m.Label;
        var dash = label.IndexOf("  —  ", StringComparison.Ordinal);
        if (label.StartsWith(m.Id, StringComparison.Ordinal))
            return dash >= 0 ? label[(dash + 5)..] : label[m.Id.Length..].Trim();
        return label == m.Id ? "" : label;
    }
}
