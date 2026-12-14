using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public sealed class RunTestDetailEventArgs(string id, string category) : EventArgs
{
    public string Id { get; } = id;
    public string Category { get; } = category;
}

public sealed class RunSummaryTable : UserControl
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows),
        typeof(IReadOnlyList<RunTestRow>), typeof(RunSummaryTable), new PropertyMetadata(null, RowsChanged));

    public IReadOnlyList<RunTestRow>? Rows
    {
        get => (IReadOnlyList<RunTestRow>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public event EventHandler<RunTestDetailEventArgs>? DetailRequested;

    private static void RowsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((RunSummaryTable)source).Render();

    private void Render()
    {
        var focused = IsKeyboardFocusWithin ? (KeyboardFocus() as FrameworkElement)?.Tag : null;
        var list = new StackPanel();
        Content = list;
        var rows = Rows ?? [];
        foreach (var syntax in rows.Where(row => row.IsSyntax))
        {
            var line = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            line.Children.Add(Text(syntax.Name, true));
            if (syntax.State == "infra-failed")
                line.Children.Add(Link(syntax, syntax.Status, "infrastructure", focused));
            line.Children.Add(Text("Ошибок"));
            line.Children.Add(Count(syntax, syntax.Errors, "errors", focused));
            line.Children.Add(Text("Пропущено " + Label(syntax.Skipped)));
            list.Children.Add(line);
        }
        var tests = rows.Where(row => !row.IsSyntax).ToArray();
        if (tests.Length == 0) return;
        var grid = new Grid();
        foreach (var width in new[] { new GridLength(3, GridUnitType.Star), new GridLength(1.7, GridUnitType.Star), new(50), new(58), new(52), new(85), new(62) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        AddRow(grid, ["Тесты", "Статус", "Всего", "Прошли", "Упали", "Пропущены", "Ошибки"], 0);
        for (var index = 0; index < tests.Length; index++)
        {
            var row = tests[index];
            var name = new StackPanel();
            name.Children.Add(Text(row.Name, true));
            if (row.Details.Length > 0) name.Children.Add(Text(row.Details));
            FrameworkElement status = row.State == "infra-failed" ? Link(row, row.Status, "infrastructure", focused) : Text(row.Status);
            AddRow(grid, [name, status, Text(Label(row.Total)), Text(Label(row.Passed)), Count(row, row.Failed, "failed", focused),
                Text(Label(row.Skipped)), Count(row, row.Errors, "errors", focused)], index + 1);
        }
        list.Children.Add(grid);
    }

    private static IInputElement? KeyboardFocus() => System.Windows.Input.Keyboard.FocusedElement;

    private static void AddRow(Grid grid, IEnumerable<object> cells, int index)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var column = 0;
        foreach (var cell in cells)
        {
            var element = cell as FrameworkElement ?? Text(cell.ToString() ?? "", true);
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(element, index);
            Grid.SetColumn(element, column++);
            grid.Children.Add(element);
        }
    }

    private FrameworkElement Count(RunTestRow row, long? count, string category, object? focused) =>
        count > 0 ? Link(row, Label(count), category, focused) : Text(Label(count));

    private Button Link(RunTestRow row, string label, string category, object? focused)
    {
        var tag = row.Id + "/" + category;
        var caption = Text(label);
        caption.TextDecorations = TextDecorations.Underline;
        var button = new Button { Content = caption, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Left, Tag = tag };
        button.SetResourceReference(ForegroundProperty, "ErrorBrush");
        System.Windows.Automation.AutomationProperties.SetName(button, row.Name + " · " + label);
        button.Click += (_, _) => DetailRequested?.Invoke(this, new(row.Id, category));
        if (Equals(focused, tag)) button.Loaded += (_, _) => button.Focus();
        return button;
    }

    private static string Label(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
    private static TextBlock Text(string text, bool strong = false) => new()
    {
        Text = text, FontSize = 12, Margin = new Thickness(4, 3, 5, 3), TextWrapping = TextWrapping.Wrap,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
    };
}
