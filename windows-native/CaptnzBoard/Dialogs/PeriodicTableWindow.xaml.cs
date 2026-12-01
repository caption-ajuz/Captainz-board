using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CaptnzBoard.Data;
using CaptnzBoard.Services;

namespace CaptnzBoard.Dialogs;

public partial class PeriodicTableWindow : Window
{
    private PeriodicElement _selected = PeriodicTableData.Elements[0];
    private readonly List<(PeriodicElement Element, Button Btn)> _cells = [];

    public PeriodicElement? SelectedElementToPlace { get; private set; }

    public PeriodicTableWindow()
    {
        InitializeComponent();
        TitleText.Text = LocalizationService.T("periodicTitle");
        PlaceBtn.Content = LocalizationService.T("placeOnBoard");
        BuildGrid();
        SelectElement(PeriodicTableData.Elements[0]);
    }

    private void BuildGrid()
    {
        for (int c = 0; c < 18; c++)
            PeriodicGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        for (int r = 0; r < 10; r++)
            PeriodicGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });

        foreach (var el in PeriodicTableData.Elements)
        {
            var catColor = PeriodicTableData.Categories.TryGetValue(el.Category, out var cat)
                ? cat.Color
                : Color.FromRgb(59, 130, 246);

            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = el.Number.ToString(),
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(catColor),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(3, 0, 0, 0)
            });
            stack.Children.Add(new TextBlock
            {
                Text = el.Symbol,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = el.Name,
                FontSize = 7.5,
                Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194)),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 44
            });

            var btn = new Button
            {
                Content = stack,
                Margin = new Thickness(2),
                Padding = new Thickness(2),
                Background = new SolidColorBrush(Color.FromArgb(40, catColor.R, catColor.G, catColor.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, catColor.R, catColor.G, catColor.B)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"{el.Number} • {el.Name} ({el.Mass})"
            };
            btn.Click += (_, _) => SelectElement(el);

            Grid.SetColumn(btn, el.Col - 1);
            Grid.SetRow(btn, el.Row - 1);
            PeriodicGrid.Children.Add(btn);
            _cells.Add((el, btn));
        }
    }

    private void SelectElement(PeriodicElement el)
    {
        _selected = el;
        var catInfo = PeriodicTableData.Categories.TryGetValue(el.Category, out var cat)
            ? cat
            : (Label: "Element", Color: Color.FromRgb(59, 130, 246));

        DetailSymbol.Text = el.Symbol;
        DetailBadge.BorderBrush = new SolidColorBrush(catInfo.Color);
        DetailName.Text = $"{el.Number} • {el.Name} ({catInfo.Label})";
        DetailMeta.Text = $"Mass: {el.Mass}  •  Electron Config: {el.Config}";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = (SearchBox.Text ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var (el, btn) in _cells)
        {
            if (string.IsNullOrEmpty(q))
            {
                btn.Opacity = 1.0;
                continue;
            }
            bool match = el.Symbol.Equals(q, StringComparison.OrdinalIgnoreCase)
                || el.Name.ToLowerInvariant().Contains(q)
                || el.Number.ToString() == q;
            btn.Opacity = match ? 1.0 : 0.22;
        }
    }

    private void PlaceBtn_Click(object sender, RoutedEventArgs e)
    {
        SelectedElementToPlace = _selected;
        DialogResult = true;
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
