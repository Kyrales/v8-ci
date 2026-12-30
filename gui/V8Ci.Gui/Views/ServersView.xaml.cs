using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Win32;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Views;

public partial class ServersView : UserControl
{
    private readonly ServerProfileStore store = new();
    private readonly List<ServerProfile> profiles = [];
    private ServerProfile? selected;
    private ServerSsh? ssh;
    private ServerInspection? inspection;
    private CancellationTokenSource connection = new();
    private string? sessionCredential;
    private (string Text, bool Succeeded)? autoCleanFeedback;
    private bool busy;
    private ShellViewModel? subscribedShell;
    private bool refreshingList;
    internal Task LocalCardObservation { get; private set; } = Task.CompletedTask;
    private ShellViewModel Shell => (ShellViewModel)DataContext;
    private CancellationToken ConnectionToken => connection.Token;

    public ServersView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (subscribedShell is not null)
            {
                subscribedShell.ServerDisconnectRequested -= DisconnectRequested;
                subscribedShell.PropertyChanged -= ShellChanged;
            }
            subscribedShell = DataContext as ShellViewModel;
            if (subscribedShell is not null)
            {
                subscribedShell.ServerDisconnectRequested += DisconnectRequested;
                subscribedShell.PropertyChanged += ShellChanged;
            }
        };
        Loaded += (_, _) =>
        {
            if (ServerList.ItemsSource is not null) return;
            try { profiles.AddRange(LoadProfiles()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { StatusText.Text = "Не удалось прочитать профили серверов."; }
            selected = null;
            RefreshServerList(selected);
            ShowCard();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && selected is null && ContentPanel.Children.Count == 0 && DataContext is ShellViewModel { HasProject: true })
                ShowCard();
        };
    }

    private void RefreshServerList(ServerProfile? item)
    {
        refreshingList = true;
        var choices = new[] { new ServerTargetChoice("Текущий ПК", null) }.Concat(profiles.Select(profile => new ServerTargetChoice(profile.Name, profile))).ToArray();
        ServerList.ItemsSource = choices;
        ServerList.SelectedItem = choices.FirstOrDefault(choice => choice.Profile?.Id == item?.Id) ?? choices[0];
        refreshingList = false;
    }

    private void DisconnectRequested(object? sender, EventArgs e) { DisconnectCore(); selected = null; }
    private async void ShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(ShellViewModel.ConnectedServer) && Shell.ConnectedServer is {} updated)
        {
            var index=profiles.FindIndex(value=>value.Id==updated.Id);
            if(index>=0)profiles[index]=updated;
            if(selected?.Id==updated.Id){selected=updated;RefreshServerList(updated);}
            return;
        }
        if(e.PropertyName==nameof(ShellViewModel.RemoteImagesRequest))
        {
            if(selected is not null && ssh is not null)await ExecuteAsync(()=>ShowImagesAsync(selected,ssh,ConnectionToken));
            return;
        }
        if(e.PropertyName==nameof(ShellViewModel.CurrentPcImagesRequest))
        {
            // First load already selects Current PC; otherwise reset the previously viewed SSH target.
            if(ServerList.ItemsSource is null)return;
            DisconnectCore();selected=null;RefreshServerList(null);
            if(Shell.Documents is { } documents && Shell.RequestedCurrentPcBuild is { } id &&
                Shell.Operations.Records.Any(record=>record.Id==id && record.ComponentBuild?.CandidateReference.StartsWith("v8-ci-current-pc:",StringComparison.Ordinal)==true) &&
                Shell.LocalImageBuilds.TryGetValue(LocalProjectKey.From(documents),out var session))
                ShowLocalBuildStatus(LocalProjectKey.From(documents),session);
            else ShowCard();
            return;
        }
        if(e.PropertyName==nameof(ShellViewModel.Documents))
        {
            var scope=Shell.Documents is {} current?ServerProjectProfiles.Key(LocalProjectKey.From(current)):null;
            if(profiles.Any(profile=>profile.ProjectScope!=scope))
            {
                var id=selected?.Id; DisconnectCore(); imageDrafts.Clear(); profiles.Clear();profiles.AddRange(LoadProfiles());
                selected=profiles.FirstOrDefault(profile=>profile.Id==id);RefreshServerList(selected);ShowCard();
            }
            return;
        }
        if (e.PropertyName != nameof(ShellViewModel.HasProject)) return;
        RefreshServerList(selected);
        ShowCard();
    }

    private void SelectServer(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingList || DataContext is not ShellViewModel { HasProject: true }) return;
        var profile = (ServerList.SelectedItem as ServerTargetChoice)?.Profile ?? ServerList.SelectedItem as ServerProfile;
        if (profile is null)
        {
            DisconnectCore(); selected = null; Shell.ReturnToLocal(); ShowCard(); return;
        }
        if (selected?.Id != profile.Id) DisconnectCore();
        selected = profile;
        ShowCard();
    }

    private void DisconnectCore()
    {
        ResetFeedback();
        imagePoll.Stop();
        connection.Cancel();
        connection.Dispose();
        connection = new();
        ssh = null;
        inspection = null;
        imageCount = null;
        observedImages = null;
        sessionCredential = null;
        autoCleanFeedback = null;
        StatusText.Text = "";
        if (DataContext is ShellViewModel shell)
        {
            shell.SetConnectedServer(null);
            shell.NotifyServerDisconnected(selected?.Id);
        }
    }

    private IReadOnlyList<ServerProfile> LoadProfiles()=>DataContext is ShellViewModel {Documents:{} documents}?store.Load(LocalProjectKey.From(documents)):store.Load();
    private void SaveProfile(ServerProfile profile)
    {
        var scope=Shell.Documents is {} documents?ServerProjectProfiles.Key(LocalProjectKey.From(documents)):null;
        if(profile.ProjectScope!=scope)throw new IOException("Проект изменился. Откройте настройки сервера заново.");
        store.SaveOne(profile);
        var next = LoadProfiles();
        profile = next.First(item => item.Id == profile.Id);
        profiles.Clear();
        profiles.AddRange(next);
        if(DataContext is ShellViewModel model)model.RefreshConnectedProfile(profile);
        if (selected is null || selected.Id == profile.Id)
        {
            selected = profile;
            RefreshServerList(profile);
        }
    }
    private ServerProfile CurrentProfile(ServerProfile profile)
    {
        var current=LoadProfiles().FirstOrDefault(item=>item.Id==profile.Id);
        if (current is null && DataContext is ShellViewModel { Documents: not null })
            throw new IOException("Профиль сервера удалён. Обновите список серверов.");
        current ??= profiles.FirstOrDefault(item=>item.Id==profile.Id) ?? profile;
        if(current.ProjectScope!=profile.ProjectScope||!current.Host.Equals(profile.Host,StringComparison.OrdinalIgnoreCase)||current.Port!=profile.Port||current.HostKeyFingerprint!=profile.HostKeyFingerprint||current.Username!=profile.Username||current.DockerConfigPath!=profile.DockerConfigPath)
            throw new IOException("Проект или подключение изменились. Откройте настройки сервера заново.");
        return current;
    }

    private async void AddServer(object sender, RoutedEventArgs e) =>
        await ExecuteAsync(() => EditConnection(ServerProjectProfiles.ForProject(new ServerProfile { Name = "Новый сервер" },LocalProjectKey.From(Shell.Documents!)), true));

    private void ShowCard()
    {
        ServerToolbar.Visibility = Visibility.Visible;
        if (DataContext is ShellViewModel model) model.ServersPageTitle = "Серверы";
        imagePoll.Stop();
        ContentPanel.Children.Clear();
        if (DataContext is not ShellViewModel { HasProject: true }) return;
        if(selected is {} stale && Shell.Documents is {} currentDocuments)
            selected=store.Load(LocalProjectKey.From(currentDocuments)).FirstOrDefault(value=>value.Id==stale.Id)??stale;
        if (selected is not { } profile)
        {
            if (IsVisible) LocalCardObservation = ShowLocalCardAsync(ConnectionToken);
            return;
        }
        ContentPanel.Children.Add(Row(profile.Name, $"{profile.Host}:{profile.Port} · {profile.Username}",
            Button(ssh is null ? "Подключиться" : "Отключиться", async () =>
            {
                if (ssh is null) await ConnectAsync(profile, sessionCredential, false, cleanStoredDistributions:true);
                else { DisconnectCore(); StatusText.Text = "Сервер отключён."; ShowCard(); }
            }),
            Button("Настроить SSH", () => EditConnection(profile, false), CanRebind(profile))));
        if (ssh is null || inspection is not { } info) return;
        var transport = ssh;
        var token = ConnectionToken;
        AppendIntegration(profile);
        var image = Button(profile.ImageOperationId is null && profile.LocalImageDelivery is null ? "Обновить CI-образ" : "Открыть сборку",
            () => ShowImageBuild(profile, transport, token), info.DockerStatus == ServerDockerStatus.Running);
        image.SetResourceReference(StyleProperty, "PrimaryButton");
        var imageActions = profile.RollbackImage is not null && profile.CiProvider == "GitLab"
            ? new[] { image,Button("Откатить образ",() => RollBackImageAsync(profile,transport,token)) } : [image];
        if(profile.ImageOperationId is not null)
            imageActions=[..imageActions,Button("Обновить CI-образ",()=>StartNewServerBuildAsync(profile,transport,token),
                info.DockerStatus==ServerDockerStatus.Running&&profile.LocalImageDelivery is null&&profile.PendingMaintenance is null&&profile.PendingImageChange is null)];
        ContentPanel.Children.Add(Row("v8-ci", detail =>
        {
            var versionRun = new Run(info.V8CiVersion is { Length: > 0 } version ? version : "Можно установить из релиза");
            versionRun.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
            detail.Inlines.Add(versionRun);
            if (autoCleanFeedback is { } feedback)
            {
                var separator = new Run(" · ");
                separator.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
                detail.Inlines.Add(separator);
                var feedbackRun = new Run(feedback.Text);
                feedbackRun.SetResourceReference(TextElement.ForegroundProperty, feedback.Succeeded ? "MutedBrush" : "ErrorBrush");
                detail.Inlines.Add(feedbackRun);
            }
        }, Button(info.V8CiVersion is null ? "Установить" : "Обновить", () => ShowBinaryUpdate(profile, transport, token))));
        AppendDocker(profile, transport, info, token);
        if (profile.PendingImageChange is not null || profile.PendingMaintenance is not null)
            ContentPanel.Children.Add(Row("Переключение CI-образа","Проверьте фактическое состояние GitLab и Runner.",
                Button("Проверить результат",() => ReviewMaintenanceAsync(profile,transport,token))));
        ContentPanel.Children.Add(Row("Рабочий CI-образ", WorkingImageDescription(profile),imageActions));
        var paths = new StackPanel();
        var stateRoot = Input(paths,"Путь к состоянию",profile.StateRoot,true);
        var binary = Input(paths,"Путь к v8-ci",profile.BinaryPath,true);
        var policy = Input(paths,"Путь к политике",profile.PolicyPath,true);
        var filesButton = ProjectFilesButton(false, () => OpenServerProjectFiles(profile, transport, token,
            stateRoot.Text != profile.StateRoot || binary.Text != profile.BinaryPath || policy.Text != profile.PolicyPath));
        paths.Children.Insert(0, filesButton);
        paths.Children.Add(Button("Сохранить пути", async () =>
        {
            var updated = profile with
            {
                StateRoot = ServerSsh.ValidateAbsolutePath(stateRoot.Text.Trim()),
                BinaryPath = ServerSsh.ValidateAbsolutePath(binary.Text.Trim()),
                PolicyPath = ServerSsh.ValidateAbsolutePath(policy.Text.Trim())
            };
            var quotedBinary = ServerSsh.Quote(updated.BinaryPath);
            var quotedState = ServerSsh.Quote(updated.StateRoot);
            var quotedPolicy = ServerSsh.Quote(updated.PolicyPath);
            var validation = await transport.RunAsync($"for path in {quotedBinary} {quotedState} {quotedPolicy}; do [ ! -e \"$path\" ] || [ \"$(realpath -e -- \"$path\")\" = \"$path\" ] || exit 1; done; [ ! -e {quotedState} ] || [ -d {quotedState} ]",token);
            if (validation.ExitCode != 0) throw new IOException("Проверьте пути. Каталог состояния и файлы не должны быть ссылками.");
            await ConnectAsync(updated, sessionCredential, false);
        },CanRebind(profile)));
        ContentPanel.Children.Add(new Expander { Header = "Пути на сервере", Content = paths, Margin = new Thickness(0,10,0,8) });
        AppendServerManagement(profile, transport, token, () =>
            stateRoot.Text != profile.StateRoot || binary.Text != profile.BinaryPath || policy.Text != profile.PolicyPath);
        ContentPanel.Children.Add(Buttons(
            Button("История", () => Shell.OpenRemoteSection(new RemoteWorkspace(CurrentProfile(profile),transport,token), 7)),
            Button("Запуск", () => Shell.OpenRemoteSection(new RemoteWorkspace(CurrentProfile(profile),transport,token), 0))));
    }

    private static bool CanRebind(ServerProfile profile) => !ServerProjectProfiles.HasOperations(profile);

    private async Task EditConnection(ServerProfile profile, bool isNew)
    {
        var ct = ConnectionToken;
        var savedCredential = await store.ReadCredential(profile);
        ct.ThrowIfCancellationRequested();
        ContentPanel.Children.Clear();
        var name = Input(ContentPanel,"Название",profile.Name);
        var host = Input(ContentPanel,"Адрес",profile.Host);
        var username = Input(ContentPanel,"Пользователь",profile.Username);
        var port = Input(ContentPanel,"Порт",profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var auth = Options(ContentPanel, "Способ входа", ["Пароль", "Приватный ключ OpenSSH"], profile.Authentication == ServerAuthentication.PrivateKey ? 1 : 0);
        var keyPanel = new StackPanel();
        var key = FileInput(keyPanel, "Путь к приватному ключу", profile.PrivateKeyPath, "Все файлы|*");
        ContentPanel.Children.Add(keyPanel);
        var credentialLabel = Text("Пароль SSH");
        ContentPanel.Children.Add(credentialLabel);
        var password = new PasswordBox { Margin = new Thickness(0,2,0,8) };
        ContentPanel.Children.Add(password);
        var hasStoredCredential = !string.IsNullOrEmpty(savedCredential);
        var remember = new CheckBox { Margin = new Thickness(0,4,0,8), IsChecked = hasStoredCredential };
        ContentPanel.Children.Add(remember);
        var credentialState = Text(hasStoredCredential ? "Секрет сохранён в Windows" : "Секрет не сохранён");
        credentialState.SetResourceReference(ForegroundProperty,"MutedBrush");
        ContentPanel.Children.Add(credentialState);
        var offline=new OfflineServerSettings(profile);
        ContentPanel.Children.Add(offline);
        void UpdateAuthentication()
        {
            keyPanel.Visibility = auth.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            credentialLabel.Text = auth.SelectedIndex == 1 ? "Парольная фраза ключа, если задана" : "Пароль SSH";
            remember.Content = auth.SelectedIndex == 1 ? "Запомнить парольную фразу в Windows" : "Запомнить пароль SSH в Windows";
            remember.IsEnabled = password.Password.Length > 0 || hasStoredCredential;
            remember.ToolTip = auth.SelectedIndex == 1 ? "Путь к ключу сохраняется автоматически. Для ключа без парольной фразы эта настройка не нужна." : "Пароль хранится в защищённом хранилище текущего пользователя Windows.";
            AutomationProperties.SetName(password, credentialLabel.Text);
        }
        auth.SelectionChanged += (_, _) =>
        {
            hasStoredCredential = auth.SelectedIndex == (profile.Authentication == ServerAuthentication.PrivateKey ? 1 : 0) &&
                !string.IsNullOrEmpty(savedCredential);
            remember.IsChecked = hasStoredCredential;
            credentialState.Text = hasStoredCredential ? "Секрет сохранён в Windows" : "Секрет не сохранён";
            password.Clear();
            UpdateAuthentication();
        };
        password.PasswordChanged += (_, _) => { remember.IsEnabled = password.Password.Length > 0 || hasStoredCredential; };
        UpdateAuthentication();
        ServerProfile? verifiedProfile=null;
        async Task Submit(bool checkOnly)
        {
          try
          {
            if (!int.TryParse(port.Text, out var selectedPort)) throw new ArgumentException("Укажите порт SSH.");
            var method = auth.SelectedIndex == 1 ? ServerAuthentication.PrivateKey : ServerAuthentication.Password;
            var address = host.Text.Trim();
            var user = username.Text.Trim();
            var keyPath = method == ServerAuthentication.PrivateKey ? key.Text.Trim() : "";
            var sameHost = address.Equals(profile.Host,StringComparison.OrdinalIgnoreCase) && selectedPort == profile.Port;
            var sameCredential = sameHost && user == profile.Username && method == profile.Authentication && keyPath == profile.PrivateKeyPath;
            var defaults = sameHost ? profile : new ServerProfile { Id = profile.Id,ProjectScope=profile.ProjectScope };
            var draft = offline.Apply(defaults with { Name = name.Text.Trim(), Host = address, Username = user, Port = selectedPort,
                Authentication = method, PrivateKeyPath = keyPath, HostKeyFingerprint = verifiedProfile is not null && address.Equals(verifiedProfile.Host,StringComparison.OrdinalIgnoreCase) && selectedPort==verifiedProfile.Port ? verifiedProfile.HostKeyFingerprint : sameHost ? profile.HostKeyFingerprint : "" });
            var entered = password.Password;
            var checkedProfile=await ConnectAsync(draft, entered.Length > 0 ? entered : sameCredential ? sessionCredential ?? savedCredential : "", remember.IsChecked == true,
                preserveStoredCredential: sameCredential && entered.Length == 0 && remember.IsChecked == true, checkOnly:checkOnly);
            if(checkOnly && checkedProfile is not null)
            {
                verifiedProfile=checkedProfile;
                ShowResult("Проверка SSH выполнена успешно. Настройки ещё не сохранены.");
            }
          }
          catch(Exception error) when(error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or TimeoutException or Renci.SshNet.Common.SshException)
          { ShowResult(error.Message,false); }
        }
        ContentPanel.Children.Add(Buttons(Button("Проверить",()=>Submit(true)),Button("Сохранить",()=>Submit(false)),Button("Отменить",ShowCard)));
    }

    private async Task<ServerProfile?> ConnectAsync(ServerProfile profile, string? credential, bool remember, bool preserveStoredCredential = true,
        bool checkOnly = false, bool cleanStoredDistributions = false)
    {
        if (DataContext is not ShellViewModel { HasProject: true }) throw new InvalidOperationException("Выберите проект вверху.");
        var token = ConnectionToken;
        await using var inputLease=cleanStoredDistributions?await AcquireServerInputLeaseAsync(profile,token):null;
        if(cleanStoredDistributions)profile=CurrentProfile(profile);
        StatusText.Text=$"Подключение к {profile.Host}:{profile.Port} по SSH… Ожидание ответа до 5 секунд.";
        var saved = profiles.FirstOrDefault(item => item.Id == profile.Id);
        var candidate = new ServerSsh(profile, store, credential);
        ServerInspection result;
        try { result = await new ServerMaintenance(candidate, profile.BinaryPath).InspectAsync(token); }
        catch (ServerHostKeyException error)
        {
            if (credential is null && profile.Authentication == ServerAuthentication.Password)
                throw new InvalidOperationException("После смены ключа введите пароль заново через «Настроить SSH».");
            profile = profile with { HostKeyFingerprint = error.Fingerprint };
            candidate = new ServerSsh(profile, store, credential);
            result = await new ServerMaintenance(candidate,profile.BinaryPath).InspectAsync(token);
        }
        token.ThrowIfCancellationRequested();
        if(checkOnly) return profile;
        if (remember) await store.SaveCredential(profile, credential);
        else if (!preserveStoredCredential && saved is not null) await store.SaveCredential(saved, null);
        if (profile.DockerConfigPath is null && result.DockerStatus == ServerDockerStatus.Running)
        {
            var registryConfig=ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/')+"/registry-client";
            var config = await candidate.RunAsync("test -r "+ServerSsh.Quote(registryConfig+"/config.json"),token);
            if (config.ExitCode == 0) profile = profile with { DockerConfigPath = registryConfig };
        }
        var connectedImages = result.DockerStatus == ServerDockerStatus.Running
            ? await Registry(profile,candidate).ListImagesAsync(token) : null;
        var cleanupSource=cleanStoredDistributions
            ?ServerProjectProfiles.Configurations(store.Load().Single(item=>item.Id==profile.Id))
                .FirstOrDefault(item=>item.LastBuiltImage is {} reference&&item.LastBuiltImageId is {} id&&
                    connectedImages?.Any(image=>SameImageTag(image.Reference,reference)&&image.Id==id)==true)
            :null;
        var cleanupTag=cleanupSource?.LastBuiltImage;
        await using var cleanupTagLease=cleanupTag is null?null:await AcquireServerTagLeaseAsync(profile,cleanupTag,token);
        string? cleanupError=null;
        if(cleanStoredDistributions)
        {
            try
            {
                var service=new ServerImageBuild(candidate,profile);
                string? confirmedReference=null;
                string? confirmedId=null;
                if((profile.DoNotStoreDistributions||profile.ServerWithoutInternet&&profile.DoNotStoreSystemDistributions)
                    &&profile.PendingImageChange is null&&profile.PendingMaintenance is null
                    &&cleanupTag is {} reference&&cleanupSource?.LastBuiltImageId is {} expectedId&&connectedImages is not null)
                {
                    confirmedReference=reference;
                    confirmedId=expectedId;
                }
                if(confirmedReference is not null&&confirmedId is not null)
                {
                    // Persist edited endpoint settings before the sweep re-reads all server bindings.
                    SaveProfile(profile);
                    try { await ServerDistributionCleanup.RunAsync(candidate,store,profile,confirmedReference,confirmedId,token); }
                    finally { profile=CurrentProfile(profile); }
                }
                else await service.CleanUnusedUploadsAsync(token);
            }
            catch(Exception error)when(error is IOException or TimeoutException or ArgumentException or Renci.SshNet.Common.SshException)
            { cleanupError=error.Message; }
        }
        token.ThrowIfCancellationRequested();
        DisconnectCore();
        imageCount = connectedImages?.Where(item => IsProjectCiImage(profile, item)).Select(item => item.Id).Distinct().Count();
        observedImages = connectedImages;
        selected = profile;
        ssh = candidate;
        sessionCredential = credential;
        inspection = result;
        SaveProfile(profile);
        Shell.SetConnectedWorkspace(new RemoteWorkspace(profile,candidate,ConnectionToken));
        ResetFeedback();
        StatusText.Text="";
        ShowCard();
        if(cleanupError is not null)ShowResult(cleanupError,false);
        return profile;
    }

    private bool Confirm(string message, string caption) => MessageBox.Show(Window.GetWindow(this),message,caption,MessageBoxButton.OKCancel,
        MessageBoxImage.Question,MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private async Task ExecuteAsync(Func<Task> action,bool background=false)
    {
        if (busy) return;
        busy = true;
        if(!background)IsEnabled = false;
        try { await action(); }
        catch(ServerConnectionException error) { DisconnectCore(); ShowCard(); ShowResult(error.Message,false); }
        catch (OperationCanceledException) { ShowResult("Операция прервана. При повторном подключении проверьте состояние сервера.",false); }
        catch (Renci.SshNet.Common.SshException error) { DisconnectCore(); ShowCard(); ShowResult(error.Message,false); }
        catch (TimeoutException error) { DisconnectCore(); ShowCard(); ShowResult(error.Message,false); }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or
            ArgumentException or UnauthorizedAccessException or HttpRequestException or TimeoutException or Renci.SshNet.Common.SshException)
        { ShowResult(error.Message,false); }
        finally { busy = false; if(!background)IsEnabled = true; }
    }

    internal Button Button(string title, Func<Task> action, bool enabled = true)
    {
        var button = new Button { Content = title, IsEnabled = enabled, Margin = new Thickness(0,0,8,4) };
        button.Click += async (_, _) => { ResetFeedback();await ExecuteAsync(action); };
        return button;
    }
    internal Button Button(string title, Action action, bool enabled = true) => Button(title, () => { action(); return Task.CompletedTask; }, enabled);
    internal static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static Panel Buttons(params Button[] buttons)
    {
        var panel = new WrapPanel();
        foreach (var button in buttons) panel.Children.Add(button);
        return panel;
    }
    private static FrameworkElement Row(string title, string description, params Button[] buttons) =>
        Row(title, detail => detail.Text = description, buttons);

    private static FrameworkElement Row(string title, Action<TextBlock> describe, params Button[] buttons)
    {
        var panel = new DockPanel { Margin = new Thickness(0,6,0,6) };
        var actions = Buttons(buttons);
        DockPanel.SetDock(actions,Dock.Right);
        panel.Children.Add(actions);
        var content = new StackPanel();
        var heading = Text(title);
        heading.FontWeight = FontWeights.SemiBold;
        content.Children.Add(heading);
        var detail = Text("");
        detail.Margin = new Thickness(0,5,0,0);
        detail.SetResourceReference(ForegroundProperty,"MutedBrush");
        describe(detail);
        content.Children.Add(detail);
        panel.Children.Add(content);
        var border = new Border { Child = panel, BorderThickness = new Thickness(0,0,0,1), Padding = new Thickness(0,5,0,9) };
        border.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
        return border;
    }
    internal TextBox Input(Panel panel, string label, string value, bool copyPath = false)
    {
        panel.Children.Add(Text(label));
        var box = new TextBox { Text = value, Margin = new Thickness(0,2,0,8) };
        AutomationProperties.SetName(box,label);
        if (copyPath)
        {
            var row = new DockPanel();
            var copy = CopyPathButton(() => box.Text,label);
            DockPanel.SetDock(copy,Dock.Right);
            row.Children.Add(copy);
            row.Children.Add(box);
            panel.Children.Add(row);
        }
        else panel.Children.Add(box);
        return box;
    }
    private static ComboBox Options(Panel panel, string label, IReadOnlyList<string> values, int selection)
    {
        panel.Children.Add(Text(label));
        var box = new ComboBox { ItemsSource = values, SelectedIndex = selection, Margin = new Thickness(0,2,0,8) };
        AutomationProperties.SetName(box,label);
        panel.Children.Add(box);
        return box;
    }
    internal IReadOnlyList<RemoteImageInputs> ReadSavedImageInputs()
    {
        return SavedImagePaths.Read(DataContext is ShellViewModel model ? model.LocalImages : new LocalImageSettingsStore(), store);
    }

    internal TextBox FileInput(Panel panel, string label, string value, string filter)
    {
        var row = new DockPanel();
        panel.Children.Add(Text(label));
        panel.Children.Add(row);
        var box = new TextBox { Text = value, Margin = new Thickness(0,2,0,8), Tag = filter };
        AutomationProperties.SetName(box,label);
        var browse = Button("Обзор…", () =>
        {
            var dialog = new OpenFileDialog { Filter = (string)box.Tag, CheckFileExists = true };
            if (Path.IsPathFullyQualified(box.Text)) { dialog.InitialDirectory = Path.GetDirectoryName(box.Text) ?? ""; dialog.FileName = Path.GetFileName(box.Text); }
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) box.Text = dialog.FileName;
        });
        AutomationProperties.SetName(browse,"Обзор… " + label);
        DockPanel.SetDock(browse,Dock.Right);
        row.Children.Add(browse);
        var copy = CopyPathButton(() => box.Text,label);
        DockPanel.SetDock(copy,Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(box);
        return box;
    }

    private Button CopyPathButton(Func<string> readPath, string label)
    {
        var copy = Button("⧉", () =>
        {
            var path = readPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            try { Clipboard.SetText(path); }
            catch (System.Runtime.InteropServices.ExternalException)
            { StatusText.Text = "Буфер обмена занят. Повторите копирование."; }
        });
        copy.ToolTip = "Копировать путь: " + label;
        AutomationProperties.SetName(copy,"Копировать путь: " + label);
        return copy;
    }

    private void AddSavedFilePaths(TextBox field, string label, Func<IEnumerable<string>> paths)
    {
        var button = Button("▼", () => { });
        button.Width = 34;
        button.Padding = new Thickness(0);
        button.ToolTip = "Выбрать сохранённый путь";
        AutomationProperties.SetName(button, "Сохранённые пути: " + label);
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu
            {
                MaxHeight = 360, MaxWidth = 900, PlacementTarget = field,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
            };
            foreach (var path in paths())
            {
                var item = new MenuItem { Header = new TextBlock { Text = path, TextTrimming = TextTrimming.CharacterEllipsis }, ToolTip = path };
                item.Click += (_, _) => field.Text = path;
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = "Нет сохранённых путей", IsEnabled = false });
            button.ContextMenu = menu;
            menu.IsOpen = true;
        };
        var row = (DockPanel)field.Parent;
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Insert(row.Children.IndexOf(field), button);
    }
}
