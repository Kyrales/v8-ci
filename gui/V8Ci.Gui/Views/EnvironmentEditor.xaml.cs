using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public partial class EnvironmentEditor : Window
{
    public EnvironmentEditorViewModel Model { get; }
    private readonly Func<Task<bool>> save;
    private bool rebuilding;
    private string? revealed;
    private bool busy;
    public EnvironmentEditor(EnvironmentEditorViewModel model, Func<Task<bool>> save)
    {
        Model = model; this.save = save; rebuilding = true; InitializeComponent();
        if(!model.IncludeProjectBindings)
        {
            Title=EditorTitle.Text="Параметры сборки";
            ProfileChoice.Visibility=Visibility.Collapsed;SourceChoice.Visibility=Visibility.Collapsed;
            ((FrameworkElement)CredentialsPanel.Parent).Visibility=Visibility.Collapsed;
        }
        RepositoryLabel.Text = model.Documents.Project.RepositoryPath; RepositoryLabel.ToolTip = RepositoryLabel.Text;
        Closed += (_, _) => { revealed = null; RowsPanel.Children.Clear(); };
        Closing += (_, args) => { if (busy) args.Cancel = true; };
        Rebuild();
    }
    private void Rebuild()
    {
        rebuilding = true;
        try
        {
            ProfileChoice.Items.Clear();
            ProfileChoice.Items.Add(new ComboBoxItem { Tag = "", Content = "Общие настройки" });
            foreach (var profile in Model.Profiles) ProfileChoice.Items.Add(new ComboBoxItem { Tag = profile, Content = "Профиль: " + profile });
            ProfileChoice.SelectedValue = Model.SelectedProfile;
            SourceChoice.SelectedValue = Model.Workspace.Source.ToString();
            FilePanel.Visibility = Model.Workspace.Source == EnvironmentSource.PlainFile ? Visibility.Visible : Visibility.Collapsed;
            ValuesScroller.Visibility = Visibility.Visible; SaveEnvironmentButton.IsEnabled = true;
            FilePath.Text = Model.Workspace.Source == EnvironmentSource.PlainFile ? Model.Workspace.PlainPath : Model.Workspace.ProtectedPath;
            RowsPanel.Children.Clear();
            CredentialsPanel.Children.Clear();
            foreach (var credential in Model.Credentials) BuildCredential(credential);
            foreach (var row in Model.Rows) BuildRow(row);
            foreach (var diagnostic in Model.Workspace.Current.Diagnostics)
            {
                var line = diagnostic.Line;
                var hash = Model.Documents.Get(Model.Workspace.PlainPath!).DraftHash;
                var removeLine = new Button { Content = "Удалить ошибочную строку " + line, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
                removeLine.Click += (_, _) =>
                {
                    if (MessageBox.Show(this, "Удалить строку " + line + " из черновика env-файла?", "Исправление env-файла", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
                        Apply(() => Model.Workspace.RemoveInvalidLine(line, hash), true);
                };
                RowsPanel.Children.Add(removeLine);
            }
            ErrorLabel.Text = string.Join("\n", Model.Workspace.Current.Diagnostics);
        }
        finally { rebuilding = false; }
    }
    private void BuildRow(EnvironmentRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var width in new[] { new GridLength(160), new GridLength(145), new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), ToolTip = row.Name };
        if (row.Purpose != "Переменная окружения")
            label.Children.Add(new TextBlock { Text = row.Purpose, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        var variableName = new TextBlock { Text = row.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, FontFamily = new FontFamily("Consolas") };
        variableName.SetResourceReference(ForegroundProperty, "MutedBrush");
        label.Children.Add(variableName); grid.Children.Add(label);
        var kind = new ComboBox { SelectedValuePath = "Tag", Margin = new Thickness(0, 0, 12, 0), Tag = "kind:" + row.Name };
        foreach (var (state, text) in new[] { (EnvValueKind.Unset, "Не задано"), (EnvValueKind.Empty, "Пустое"), (EnvValueKind.Value, "Значение"), (EnvValueKind.SecretReference, "Защищённое") })
            if (state != EnvValueKind.SecretReference || Model.Workspace.Source == EnvironmentSource.Protected) kind.Items.Add(new ComboBoxItem { Tag = state, Content = text });
        kind.SelectedValue = row.Kind;
        System.Windows.Automation.AutomationProperties.SetName(kind, "Состояние " + row.Name);
        Grid.SetColumn(kind, 1); grid.Children.Add(kind);
        var original = Model.ReadValue(row.Name) ?? "";
        TextBlock? revealedLabel = null;
        var plainBuildValue=!Model.IncludeProjectBindings && row.Kind!=EnvValueKind.SecretReference &&
            !DockerViewModel.IsBuildCredential(row.Name) && Docker.ScriptAdapter.IsKnownLegacyParameter(row.Name);
        var passwordValue = new PasswordBox { Password = original, Tag = "value:" + row.Name, Padding = new Thickness(10, 8, 10, 8) };
        var textValue = new TextBox { Text = original, Tag = "value:" + row.Name, Padding = new Thickness(10, 8, 10, 8) };
        FrameworkElement value = plainBuildValue ? textValue : passwordValue;
        string InputValue()=>plainBuildValue ? textValue.Text : passwordValue.Password;
        value.SetResourceReference(ForegroundProperty, "TextBrush"); value.SetResourceReference(BackgroundProperty, "RaisedBrush"); value.SetResourceReference(BorderBrushProperty, "BorderBrush");
        System.Windows.Automation.AutomationProperties.SetName(value, "Значение " + row.Name);
        Grid.SetColumn(value, 2); grid.Children.Add(value);
        void ValueChanged()=>Apply(() =>
        {
            var state = kind.SelectedValue is EnvValueKind selected && selected is EnvValueKind.Value or EnvValueKind.SecretReference ? selected :
                Model.Workspace.Source == EnvironmentSource.Protected && !plainBuildValue ? EnvValueKind.SecretReference : EnvValueKind.Value;
            Model.Set(row.Name, state, InputValue());
            if (revealedLabel is not null) revealedLabel.Text = InputValue();
            rebuilding = true; kind.SelectedValue = state; rebuilding = false;
        }, false);
        if(plainBuildValue)textValue.TextChanged+=(_,_)=>ValueChanged();else passwordValue.PasswordChanged+=(_,_)=>ValueChanged();
        kind.SelectionChanged += (_, _) =>
        {
            if (rebuilding || kind.SelectedValue is not EnvValueKind selected) return;
            Apply(() => Model.Set(row.Name, selected, selected is EnvValueKind.Unset ? null : selected == EnvValueKind.Empty ? "" : InputValue()), true);
        };
        var reveal = new Button { Content = revealed == row.Name ? "Скрыть" : "Показать", Margin = new Thickness(8, 0, 0, 0), Tag = "reveal:" + row.Name };
        if(plainBuildValue)reveal.Visibility=Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(reveal, "Показать или скрыть " + row.Name);
        reveal.Click += (_, _) => { revealed = revealed == row.Name ? null : row.Name; Rebuild(); };
        Grid.SetColumn(reveal, 3); grid.Children.Add(reveal);
        var panel = new StackPanel(); panel.Children.Add(grid);
        if (row.OverridesInherited) panel.Children.Add(new TextBlock { Text = "Приоритет: выбранный источник", FontSize = 12, Margin = new Thickness(305, 0, 0, 6), Foreground = (Brush)FindResource("MutedBrush") });
        var remove = new Button { Content = "×", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3), Tag = "remove:" + row.Name, ToolTip = "Удалить переменную из выбранного источника. Ссылки YAML сохранятся." };
        System.Windows.Automation.AutomationProperties.SetName(remove, "Удалить переменную " + row.Name);
        remove.Click += (_, _) => Apply(() => { revealed = null; Model.Workspace.Remove(row.Name); }, true);
        Grid.SetColumn(remove, 4); grid.Children.Add(remove);
        if (revealed == row.Name)
        {
            revealedLabel = new TextBlock { Text = original, Tag = "revealed:" + row.Name, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(305, 0, 0, 12) };
            panel.Children.Add(revealedLabel);
        }
        RowsPanel.Children.Add(panel);
    }
    private void BuildCredential(CredentialBinding credential)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var label = new TextBlock { Text = credential.Purpose, Width = 160, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Left); panel.Children.Add(label);
        var link = new Button { Content = "Связать", Margin = new Thickness(8, 0, 0, 0), Tag = "link:" + string.Join("/", credential.Keys) };
        DockPanel.SetDock(link, Dock.Right); panel.Children.Add(link);
        var name = new TextBox { Text = credential.Variable, ToolTip = credential.HasLiteral ? "В YAML задано значение. Связывание заменит его ссылкой на переменную без переноса значения." : "Имя переменной, на которую будет ссылаться поле YAML." };
        System.Windows.Automation.AutomationProperties.SetName(name, "Переменная: " + credential.Purpose);
        panel.Children.Add(name);
        link.Click += (_, _) =>
        {
            if (credential.HasLiteral && MessageBox.Show(this, "Заменить значение поля «" + credential.Purpose + "» в YAML ссылкой на переменную? Значение нужно будет заполнить в выбранном источнике.",
                "Связь с переменной", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            Apply(() => Model.LinkCredential(credential, name.Text), true);
        };
        CredentialsPanel.Children.Add(panel);
    }
    private void ProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rebuilding || ProfileChoice.SelectedValue is not string selected) return;
        Model.SelectedProfile = selected; revealed = null; Rebuild();
    }
    private void Apply(Action action, bool rebuild)
    {
        try { action(); ErrorLabel.Text = ""; if (rebuild) Rebuild(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { ErrorLabel.Text = "Изменение не применено. Проверьте имя, значение и env-файл."; }
    }
    private async void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (rebuilding || Model is null) return;
        revealed = null;
        if (Equals(SourceChoice.SelectedValue, "Protected")) { Apply(Model.Workspace.UseProtected, true); return; }
        if (Model.Workspace.PlainPath is { } path) await SelectFileAsync(path);
        else
        {
            FilePanel.Visibility = Visibility.Visible; FilePath.Text = ""; ValuesScroller.Visibility = Visibility.Collapsed;
            SaveEnvironmentButton.IsEnabled = false; ErrorLabel.Text = "Выберите или создайте env-файл.";
        }
    }
    private async Task SelectFileAsync(string path)
    {
        if (busy) return;
        busy = true; EditorBody.IsEnabled = false;
        try { await Model.Workspace.UsePlainFileAsync(path, CancellationToken.None); revealed = null; Rebuild(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { Rebuild(); ErrorLabel.Text = "Не удалось подключить env-файл."; }
        finally { busy = false; EditorBody.IsEnabled = true; }
    }
    private async void ChooseFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Файл окружения", Filter = "Env-файлы|*.env;.env|Все файлы|*.*", CheckFileExists = true };
        if (picker.ShowDialog(this) == true) await SelectFileAsync(picker.FileName); else Rebuild();
    }
    private async void CreateFile(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { Title = "Новый env-файл", FileName = ".env", AddExtension = false };
        if (picker.ShowDialog(this) != true) return;
        await SelectFileAsync(picker.FileName);
        if (Model.Workspace.Source == EnvironmentSource.PlainFile && Model.Workspace.PlainPath == picker.FileName && !File.Exists(picker.FileName))
            Apply(() => Model.Documents.SetDraft(picker.FileName, Environment.NewLine), true);
    }
    private void Add(object sender, RoutedEventArgs e) => Apply(() => { Model.Set(NewName.Text, EnvValueKind.Unset, null); NewName.Clear(); }, true);
    private void Finish(object sender, RoutedEventArgs e) => Close();
    private async void Save(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        busy = true; EditorBody.IsEnabled = false;
        try { if (!await save()) ErrorLabel.Text = "Настройки не сохранены. Проверьте сообщение в основном окне."; }
        finally { busy = false; EditorBody.IsEnabled = true; }
    }
}
