using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner
{
    private const string GatewayPort = "V8Ci.Pipeline.GatewayPort";
    private const string GatewayContinuation = "V8Ci.Pipeline.GatewayContinuation";
    private const double GatewayPortOffset = 54;

    private static int StagePhase(Card card) => PipelineDraft.Phase(card.Steps[0]);

    private static bool GatewayCanMoveTo(Card gateway, int phase, Card[] cards)
    {
        var gate = gateway.Steps[0].Gateway!;
        return phase is >= 0 and <= 2 &&
            cards.Where(card => gate.Needs.Contains(card.Id)).All(card => StagePhase(card) <= phase) &&
            cards.Where(card => gate.Yes.Contains(card.Id) || gate.No.Contains(card.Id))
                .All(card => StagePhase(card) >= phase) &&
            cards.Where(card => card.Steps[0].Gateway is { } parent &&
                (parent.Yes.Contains(gateway.Id) || parent.No.Contains(gateway.Id))).All(card => StagePhase(card) <= phase) &&
            cards.Where(card => card.Steps[0].Gateway?.Needs.Contains(gateway.Id) == true)
                .All(card => StagePhase(card) >= phase);
    }

    private static bool GatewayCanMoveAfter(Card gateway, string? anchor, int phase, Card[] cards)
    {
        if (!GatewayCanMoveTo(gateway, phase, cards)) return false;
        if (anchor is null)
            return phase != 0 && !cards.Any(card => StagePhase(card) == phase &&
                card.Steps[0].Gateway is { } controller &&
                (controller.Yes.Contains(gateway.Id) || controller.No.Contains(gateway.Id)));
        if (anchor == gateway.Id || !cards.Any(card => card.Id == anchor && StagePhase(card) == phase)) return false;
        var index = Array.FindIndex(cards, card => card.Id == anchor);
        if (cards.Skip(index + 1).Any(card => StagePhase(card) == phase && gateway.Parents.Contains(card.Id))) return false;
        return !HasAncestor(anchor, gateway.Id, cards);
    }

    private static bool HasAncestor(string from, string ancestor, Card[] cards)
    {
        var pending = new Stack<string>();
        pending.Push(from);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var id))
        {
            if (id == ancestor) return true;
            if (!visited.Add(id)) continue;
            foreach (var card in cards)
            {
                if (card.Id == id)
                    foreach (var parent in card.Parents) pending.Push(parent);
                if (card.Steps[0].Gateway is { } gate && (gate.Yes.Contains(id) || gate.No.Contains(id)))
                    pending.Push(card.Id);
            }
        }
        return false;
    }

    private static bool CanConnectGateway(string gateId, Card target, Card[] cards)
    {
        var gate = cards.FirstOrDefault(card => card.Id == gateId && card.Steps[0].Gateway is not null);
        return gate is not null && StagePhase(target) < 3 && StagePhase(target) >= StagePhase(gate) &&
            !HasAncestor(gateId, target.Id, cards);
    }

    private FrameworkElement GatewayEditor(Card[] cards, string id, Action<GatewayDraft> save, out DockPanel actions)
    {
        var existing = draft!.ReadGateway(id);
        var body = new StackPanel();
        var name = new TextBox { Text = existing.Name ?? "" };
        System.Windows.Automation.AutomationProperties.SetName(name, "Название шлюза");
        var phase = new ComboBox { ItemsSource = PhaseNames.Take(3), SelectedIndex = existing.Phase switch
            { "prepare" => 0, "checks" => 1, _ => 2 } };
        body.Children.Add(GatewayEditorRow(Field("Название", name), Field("Группа", phase)));
        var inputEntries = new StackPanel();
        Grid.SetIsSharedSizeScope(inputEntries, true);
        var outputEntries = new StackPanel();
        body.Children.Add(GatewayEditorRow(inputEntries, outputEntries));
        var invalidField = cards.First(card => card.Id == id).Steps[0].InvalidReferenceLists.FirstOrDefault();
        var message = new TextBlock { Text = invalidField is not null ? PipelineDraft.InvalidReferenceListMessage(invalidField) :
            existing.Checked.Length == 0 ? "Отметьте хотя бы один вход шлюза." :
            existing.Yes.Length == 0 && existing.No.Length == 0 ? "Выберите цель хотя бы для одного выхода." : "",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed };
        var inputs = new List<(string Id, CheckBox Input, CheckBox Selected)>();
        var outputs = new List<(string Id, CheckBox Yes, CheckBox No)>();
        var inputState = new Dictionary<string, (bool?, bool?)>(StringComparer.Ordinal);
        var outputState = new Dictionary<string, (bool?, bool?)>(StringComparer.Ordinal);
        void Populate()
        {
            foreach (var item in inputs) inputState[item.Id] = (item.Input.IsChecked, item.Selected.IsChecked);
            foreach (var item in outputs) outputState[item.Id] = (item.Yes.IsChecked, item.No.IsChecked);
            inputEntries.Children.Clear(); outputEntries.Children.Clear(); inputs.Clear(); outputs.Clear();
            inputEntries.Children.Add(new TextBlock { Text = "Входы шлюза",
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 8, 3) });
            inputEntries.Children.Add(InputRow(new TextBlock { Text = "Этап" },
                new TextBlock { Text = "Дождаться" }, new TextBlock { Text = "Требовать успеха" }));
            foreach (var card in cards.Where(card => card.Id != id && StagePhase(card) <= phase.SelectedIndex))
            {
                var (inGate, isChecked) = inputState.TryGetValue(card.Id, out var inputValue) ? inputValue :
                    (existing.Needs.Contains(card.Id), existing.Checked.Contains(card.Id));
                var label = StageLabel(card, cards);
                var input = new CheckBox { IsChecked = inGate, HorizontalAlignment = HorizontalAlignment.Center };
                var selectedInput = new CheckBox { IsChecked = isChecked, IsEnabled = inGate == true, HorizontalAlignment = HorizontalAlignment.Center };
                System.Windows.Automation.AutomationProperties.SetName(input, "Дождаться — " + label);
                System.Windows.Automation.AutomationProperties.SetName(selectedInput, "Требовать успеха — " + label);
                input.Checked += (_, _) => { selectedInput.IsEnabled = true; selectedInput.IsChecked = true; };
                input.Unchecked += (_, _) => { selectedInput.IsEnabled = false; selectedInput.IsChecked = false; };
                inputEntries.Children.Add(InputRow(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, input, selectedInput));
                inputs.Add((card.Id, input, selectedInput));
            }
            inputEntries.Children.Add(new TextBlock
            {
                Text = "Шлюз ждёт все отмеченные входы. Ошибка или пропуск ведут к ветке «Нет» только у этапов с галочкой «Требовать успеха».",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 8, 6)
            });
            outputEntries.Children.Add(new TextBlock { Text = "Цели выходов", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 3) });
            foreach (var card in cards.Where(card => card.Id != id && StagePhase(card) >= phase.SelectedIndex && StagePhase(card) < 3))
            {
                var (onYes, onNo) = outputState.TryGetValue(card.Id, out var outputValue) ? outputValue :
                    (existing.Yes.Contains(card.Id), existing.No.Contains(card.Id));
                var yes = new CheckBox { Content = "Да", IsChecked = onYes, Foreground = Brushes.MediumAquamarine, Margin = new Thickness(0, 2, 8, 2) };
                var no = new CheckBox { Content = "Нет", IsChecked = onNo, Foreground = Brushes.LightCoral };
                var input = inputs.FirstOrDefault(item => item.Id == card.Id).Input;
                if (input is not null)
                {
                    UpdateAvailability();
                    input.Checked += (_, _) => UpdateAvailability();
                    input.Unchecked += (_, _) => UpdateAvailability();
                }
                System.Windows.Automation.AutomationProperties.SetName(yes, "Да → " + StageLabel(card, cards));
                System.Windows.Automation.AutomationProperties.SetName(no, "Нет → " + StageLabel(card, cards));
                yes.Checked += (_, _) => no.IsChecked = false;
                no.Checked += (_, _) => yes.IsChecked = false;
                var row = new WrapPanel(); row.Children.Add(yes); row.Children.Add(no);
                row.Children.Add(new TextBlock { Text = StageLabel(card, cards), Margin = new Thickness(8, 0, 0, 0) });
                outputEntries.Children.Add(row);
                outputs.Add((card.Id, yes, no));

                void UpdateAvailability()
                {
                    yes.IsEnabled = no.IsEnabled = input!.IsChecked != true;
                    if (input.IsChecked == true) yes.IsChecked = no.IsChecked = false;
                }
            }
            outputEntries.Children.Add(new TextBlock
            {
                Text = "Пустая ветка пропускает условные этапы. Общая очистка выполняется по связям конвейера.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6)
            });
        }
        Populate();
        phase.SelectionChanged += (_, _) => Populate();
        actions = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        var apply = Button("Применить", () =>
        {
            try
            {
                save(new(PipelineDraft.GatewayPhase(phase.SelectedIndex), name.Text,
                    inputs.Where(item => item.Input.IsChecked == true).Select(item => item.Id).ToArray(),
                    inputs.Where(item => item.Selected.IsChecked == true).Select(item => item.Id).ToArray(),
                    outputs.Where(item => item.Yes.IsChecked == true).Select(item => item.Id).ToArray(),
                    outputs.Where(item => item.No.IsChecked == true).Select(item => item.Id).ToArray()));
            }
            catch (InvalidOperationException failure) { message.Text = failure.Message; }
        });
        DockPanel.SetDock(apply, Dock.Right);
        actions.Children.Add(apply);
        actions.Children.Add(message);
        return body;

        static Grid InputRow(FrameworkElement label, FrameworkElement wait, FrameworkElement success)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 8, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "GateStage" });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "GateWait" });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "GateSuccess" });
            wait.Margin = new Thickness(8, 0, 8, 0);
            success.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(wait, 1);
            Grid.SetColumn(success, 2);
            row.Children.Add(label);
            row.Children.Add(wait);
            row.Children.Add(success);
            return row;
        }
    }

    private static Grid GatewayEditorRow(FrameworkElement left, FrameworkElement right)
    {
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.Children.Add(left);
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        return columns;
    }

    private void ConnectGateway(string gateId, bool yes, string targetId)
    {
        draft!.SetGatewayTarget(gateId, yes, targetId);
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
        var label = gate.Name ?? card.Id;
        var content = new StackPanel { Width = 156 };
        var title = new DockPanel { ToolTip = label, Height = 22 };
        var icon = GatewayVisual.Icon(20);
        icon.Margin = new Thickness(0, 0, 5, 0);
        DockPanel.SetDock(icon, Dock.Left);
        title.Children.Add(icon);
        title.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(title);
        var ports = new Grid { Height = 20 };
        content.Children.Add(ports);
        foreach (var yes in new[] { true, false })
        {
            var port = new Button { Content = yes ? "Да" : "Нет", Focusable = false };
            port.Click += (_, args) => args.Handled = true;
            port.Tag = GatewayPort;
            port.Width = 44;
            port.Padding = new Thickness(0);
            port.Cursor = Cursors.Hand;
            port.HorizontalAlignment = HorizontalAlignment.Center;
            port.RenderTransform = new TranslateTransform(yes ? -GatewayPortOffset : GatewayPortOffset, 0);
            port.Foreground = yes ? Brushes.MediumAquamarine : Brushes.LightCoral;
            port.ToolTip = "Перетащите на следующий этап";
            Point? start = null;
            port.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(port);
            port.PreviewMouseLeftButtonUp += (_, _) => start = null;
            port.PreviewMouseMove += (_, args) =>
            {
                if (args.LeftButton != MouseButtonState.Pressed || start is not { } origin) return;
                var delta = args.GetPosition(port) - origin;
                if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                args.Handled = true;
                start = null;
                var data = new DataObject(GatewayPort, (card.Id, yes));
                DragDrop.DoDragDrop(port, data, DragDropEffects.Link);
            };
            ports.Children.Add(port);
        }
        return content;
    }
}
