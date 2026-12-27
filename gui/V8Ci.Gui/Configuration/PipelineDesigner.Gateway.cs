using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner
{
    private const string GatewayPort = "V8Ci.Pipeline.GatewayPort";
    private const string GatewayContinuation = "V8Ci.Pipeline.GatewayContinuation";
    private (string Id, bool Yes)? armedGateway;

    private static int StagePhase(Card card) => PipelineDraft.Phase(card.Steps[0]);

    private void NewGateway(Card[] cards)
    {
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = "Добавить шлюз", Width = 480, Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var body = new StackPanel { Margin = new Thickness(14) };
        dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(GatewayEditor(cards, null, value =>
        {
            var id = draft!.InsertGateway(value);
            dialog.DialogResult = true;
            selected = id;
        }));
        if (dialog.ShowDialog() == true) Render();
    }

    private FrameworkElement BuildGatewayProperties(string id)
    {
        var cards = draft!.Steps.GroupBy(step => step.Block ?? step.Id, StringComparer.Ordinal)
            .Select(group => new Card(group.Key, group.First().Kind, group.First().Needs, group.ToArray())).ToArray();
        var body = new StackPanel { Margin = new Thickness(12) };
        body.Children.Add(GatewayEditor(cards, id, value => { draft.SetGateway(id, value); Render(); }));
        body.Children.Add(Button("Удалить шлюз", () => Change(() => draft.Remove(id))));
        return body;
    }

    private FrameworkElement GatewayEditor(Card[] cards, string? id, Action<GatewayDraft> save)
    {
        var existing = id is null ? null : draft!.ReadGateway(id);
        var body = new StackPanel();
        var name = new TextBox { Text = existing?.Name ?? "" };
        var phase = new ComboBox { ItemsSource = PhaseNames.Take(3), SelectedIndex = existing?.Phase switch
            { "prepare" => 0, "checks" => 1, _ => 2 } };
        body.Children.Add(Field("Название", name));
        body.Children.Add(Field("Группа", phase));
        var entries = new StackPanel();
        body.Children.Add(entries);
        var message = new TextBlock { Text = existing is { Checked.Length: 0 } ? "Отметьте хотя бы один вход шлюза." : "",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed };
        var inputs = new List<(string Id, CheckBox Input, CheckBox Selected)>();
        var outputs = new List<(string Id, CheckBox Yes, CheckBox No)>();
        void Populate()
        {
            entries.Children.Clear(); inputs.Clear(); outputs.Clear();
            entries.Children.Add(new TextBlock { Text = "Входы и условие «Все отмеченные этапы успешны»", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 3) });
            foreach (var card in cards.Where(card => card.Id != id && StagePhase(card) <= phase.SelectedIndex))
            {
                var inGate = existing?.Needs.Contains(card.Id) == true;
                var input = new CheckBox { Content = StageLabel(card, cards), IsChecked = inGate, Margin = new Thickness(0, 2, 8, 2) };
                var selectedInput = new CheckBox { Content = "Учитывать", IsChecked = existing?.Checked.Contains(card.Id) == true, IsEnabled = inGate };
                input.Checked += (_, _) => { selectedInput.IsEnabled = true; if (existing is null || !existing.Needs.Contains(card.Id)) selectedInput.IsChecked = true; };
                input.Unchecked += (_, _) => { selectedInput.IsEnabled = false; selectedInput.IsChecked = false; };
                var row = new WrapPanel(); row.Children.Add(input); row.Children.Add(selectedInput);
                entries.Children.Add(row);
                inputs.Add((card.Id, input, selectedInput));
            }
            entries.Children.Add(new TextBlock { Text = "Цели выходов", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 3) });
            foreach (var card in cards.Where(card => card.Id != id && StagePhase(card) >= phase.SelectedIndex && StagePhase(card) < 3))
            {
                var yes = new CheckBox { Content = "Да", IsChecked = existing?.Yes.Contains(card.Id) == true, Margin = new Thickness(0, 2, 8, 2) };
                var no = new CheckBox { Content = "Нет", IsChecked = existing?.No.Contains(card.Id) == true };
                yes.Checked += (_, _) => no.IsChecked = false;
                no.Checked += (_, _) => yes.IsChecked = false;
                var row = new WrapPanel(); row.Children.Add(yes); row.Children.Add(no);
                row.Children.Add(new TextBlock { Text = StageLabel(card, cards), Margin = new Thickness(8, 0, 0, 0) });
                entries.Children.Add(row);
                outputs.Add((card.Id, yes, no));
            }
        }
        Populate();
        phase.SelectionChanged += (_, _) => Populate();
        body.Children.Add(Button("Применить", () =>
        {
            try
            {
                save(new(new[] { "prepare", "checks", "result" }[phase.SelectedIndex], name.Text,
                    inputs.Where(item => item.Input.IsChecked == true).Select(item => item.Id).ToArray(),
                    inputs.Where(item => item.Selected.IsChecked == true).Select(item => item.Id).ToArray(),
                    outputs.Where(item => item.Yes.IsChecked == true).Select(item => item.Id).ToArray(),
                    outputs.Where(item => item.No.IsChecked == true).Select(item => item.Id).ToArray()));
            }
            catch (InvalidOperationException failure) { message.Text = failure.Message; }
        }));
        body.Children.Add(message);
        return body;
    }

    private void ConnectGateway(string gateId, bool yes, string targetId)
    {
        var gate = draft!.ReadGateway(gateId);
        draft.SetGateway(gateId, gate with
        {
            Yes = yes ? [..gate.Yes.Append(targetId).Distinct()] : gate.Yes.Where(id => id != targetId).ToArray(),
            No = yes ? gate.No.Where(id => id != targetId).ToArray() : [..gate.No.Append(targetId).Distinct()]
        });
    }

    private void ChooseGatewayTarget(string target)
    {
        if (armedGateway is not { } port) { SelectStage(target); return; }
        armedGateway = null;
        Change(() => ConnectGateway(port.Id, port.Yes, target));
    }

    private FrameworkElement ContinuationHandle(string controller)
    {
        var handle = new Border
        {
            Width = 12, Height = 12, Background = Brushes.MediumAquamarine,
            BorderBrush = Brushes.DarkSlateGray, BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(6), Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "Перетащите конец ветки к уведомлению или очистке"
        };
        handle.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
                DragDrop.DoDragDrop(handle, new DataObject(GatewayContinuation, controller), DragDropEffects.Link);
        };
        return handle;
    }

    private FrameworkElement GatewayTile(Card card)
    {
        var gate = card.Steps[0].Gateway!;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var yes in new[] { true, false })
        {
            var label = yes ? "Да" : "Нет";
            var port = Button(label, () =>
            {
                armedGateway = (card.Id, yes);
                SelectStage(card.Id);
            });
            port.Click += (_, args) => args.Handled = true;
            port.Foreground = yes ? Brushes.MediumAquamarine : Brushes.LightCoral;
            port.ToolTip = "Выберите или перетащите на следующий этап";
            port.PreviewMouseMove += (_, args) =>
            {
                if (args.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
                var data = new DataObject(GatewayPort, (card.Id, yes));
                DragDrop.DoDragDrop(port, data, DragDropEffects.Link);
            };
            panel.Children.Add(port);
            if (!yes) continue;
            panel.Children.Add(Button(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M16,1 L31,16 16,31 1,16 Z M12,12 L20,20 M20,12 L12,20"),
                Stroke = Brushes.SandyBrown, StrokeThickness = 2, Width = 32, Height = 32
            }, () => SelectStage(card.Id)));
        }
        var content = new StackPanel();
        content.Children.Add(panel);
        content.Children.Add(new TextBlock { Text = gate.Name ?? card.Id, Foreground = Brushes.SandyBrown,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 });
        return content;
    }
}
