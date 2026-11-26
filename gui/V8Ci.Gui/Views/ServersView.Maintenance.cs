using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private void AppendDocker(ServerProfile profile, IServerSsh transport, ServerInspection info, CancellationToken ct)
    {
        var description = info.DockerStatus switch
        {
            ServerDockerStatus.Running => "Docker работает",
            ServerDockerStatus.Missing => "Docker не установлен",
            ServerDockerStatus.PermissionDenied => "Нет доступа к Docker",
            ServerDockerStatus.DaemonUnavailable => "Служба Docker недоступна",
            _ => "Состояние Docker неизвестно"
        };
        if (info.DockerStatus == ServerDockerStatus.Running)
            description += imageCount is { } number ? $" · Подготовлено образов для v8-ci: {number}" : " · Число образов не определено";
        ContentPanel.Children.Add(Row("Docker", description, info.DockerStatus == ServerDockerStatus.Missing && info.CanInstallDocker
            ? Button("Установить Docker", async () =>
            {
                if (!Confirm($"Установить Docker на {profile.Host} из официального репозитория для {info.OperatingSystem}?", "Установить Docker")) return;
                inspection = await new ServerMaintenance(transport,profile.BinaryPath).InstallDockerAsync(true,ct);
                StatusText.Text = inspection.DockerStatus == ServerDockerStatus.Running ? "Docker установлен и работает." : inspection.Message;
                await RefreshImageCount(profile,transport,ct);
                ShowCard();
            })
            : Button("Образы", () => ShowImagesAsync(profile,transport,ct), info.DockerStatus == ServerDockerStatus.Running)));
    }

    private int? imageCount;
    private async Task RefreshImageCount(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        imageCount = null;
        if (inspection?.DockerStatus != ServerDockerStatus.Running) return;
        try
        {
            var images = await Registry(profile,transport).ListImagesAsync(ct);
            ct.ThrowIfCancellationRequested();
            imageCount = images.Where(item => item.IsCiImage || item.Reference == profile.WorkingImage).Select(item => item.Id).Distinct().Count();
        }
        catch (IOException) { }
    }

    private ServerRegistry Registry(ServerProfile profile, IServerSsh transport) =>
        new(transport,profile.Registry,profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage);

    private void ShowBinaryUpdate(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        ContentPanel.Children.Clear();
        ContentPanel.Children.Add(Row(inspection?.V8CiVersion is null ? "Установить v8-ci" : "Обновить v8-ci", profile.Name));
        var local = FileInput(ContentPanel,"Файл v8-ci на ПК",profile.LocalBinaryPath,"Linux v8-ci|v8-ci|Все файлы|*");
        ServerPath(ContentPanel).Text = profile.BinaryPath;
        ContentPanel.Children.Add(Buttons(Button("Установить и проверить", async () =>
        {
            var file = local.Text.Trim();
            if (Path.IsPathFullyQualified(file) && Path.GetFileName(file) == "v8-ci")
                SaveProfile(profile = profile with { LocalBinaryPath = file });
            try
            {
                var manifest = profile.BinaryPath.EndsWith("/tools/v8-ci",StringComparison.Ordinal) && profile.CiProvider == "GitLab"
                    ? profile.BinaryPath + "-release.properties" : null;
                var installation = new ServerMaintenance(transport,profile.BinaryPath,manifest);
                Func<Func<CancellationToken,Task>,CancellationToken,Task>? coordinate = null;
                if (profile.CiProvider == "GitLab" && !string.IsNullOrEmpty(profile.ProjectUrl))
                    coordinate = (apply, token) => CoordinateGitLab(profile,transport,apply,token);
                if (coordinate is null && manifest is null && profile.BinaryPath.EndsWith("/tools/v8-ci",StringComparison.Ordinal))
                    throw new InvalidOperationException("Подключите рабочий проект CI перед обновлением этого бинарника.");
                if (profile.CiProvider == "GitFlic" && !string.IsNullOrEmpty(profile.ProjectUrl))
                    throw new InvalidOperationException("Для рабочего GitFlic-сервера требуется подтверждённый порядок обновления v8-ci.");
                var result = await installation.InstallV8CiAsync(file,ct,coordinate,coordinate is null ? null : (expected,previous) =>
                {
                    var live = CurrentProfile(profile);
                    if (live.PendingMaintenance is not { } journal) throw new IOException("Журнал обслуживания не создан.");
                    SaveProfile(live with { PendingMaintenance = journal with { ExpectedBinaryHash = expected,PreviousBinaryHash = previous } });
                });
                if (result.Succeeded || result.Inspection.DockerStatus != ServerDockerStatus.Unknown) inspection = result.Inspection;
                StatusText.Text = result.Succeeded ? $"v8-ci установлен. На сервере {result.Inspection.V8CiVersion}." : result.Error ?? "Не удалось обновить v8-ci.";
                if (!result.Succeeded && result.Inspection.DockerStatus == ServerDockerStatus.Unknown)
                {
                    DisconnectCore();
                    StatusText.Text = "Не удалось подтвердить состояние сервера. Подключитесь повторно. " + result.Error;
                }
            }
            catch (Exception error) when (error is TimeoutException or Renci.SshNet.Common.SshException)
            {
                DisconnectCore();
                StatusText.Text = "Связь с сервером прервана. Подключитесь снова и проверьте результат обновления. " + error.Message;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or
                HttpRequestException or TimeoutException or Renci.SshNet.Common.SshException)
            { StatusText.Text = "Не удалось обновить v8-ci. " + error.Message; }
            ShowCard();
        }), Button("Отмена",ShowCard)));
    }

    private async Task ShowImagesAsync(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        var registry = Registry(profile,transport);
        var images = await registry.ListImagesAsync(ct);
        ct.ThrowIfCancellationRequested();
        ContentPanel.Children.Clear();
        ContentPanel.Children.Add(Row("Образы на сервере", "Registry: " + (registry.RegistryHost ?? "не указан"),
            Button(registry.RegistryHost is null ? "Указать registry" : "Получить из registry", () => ShowPullAsync(profile,transport,ct))));
        if (images.Count == 0) ContentPanel.Children.Add(Text("На сервере нет образов."));
        foreach (var image in images)
        {
            var current = image.Reference == profile.WorkingImage;
            ContentPanel.Children.Add(Row(image.Reference,image.MetadataLabel+"\n"+image.Id, Button("Удалить",async () =>
            {
                if (!Confirm($"Удалить образ {image.Reference} с {profile.Name}?\n{image.Id}", "Удалить образ")) return;
                await WithCurrentImages(profile,transport,async verified =>
                {
                    var guarded = Registry(verified,transport);
                    var refreshed = await guarded.ListImagesAsync(ct);
                    if (!refreshed.Any(item => item.Reference == image.Reference && item.Id == image.Id))
                        throw new InvalidOperationException("Образ изменился. Обновите список перед удалением.");
                    await guarded.RemoveAsync(image.Reference,verified.WorkingImage,verified.RollbackImage,ct,image.Id);
                },ct);
                await RefreshImageCount(profile,transport,ct);
                await ShowImagesAsync(profile,transport,ct);
            }, !current)));
        }
        ContentPanel.Children.Add(Button("Назад",ShowCard));
    }

    private async Task ShowPullAsync(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        ContentPanel.Children.Clear();
        var initial = Registry(profile,transport);
        var address = Input(ContentPanel,"Адрес registry",initial.RegistryHost ?? "");
        var repository = Options(ContentPanel,"Образ",[], -1);
        repository.IsEditable = true;
        if (!string.IsNullOrWhiteSpace(profile.WorkingImage) && initial.RegistryHost is { } host &&
            profile.WorkingImage.StartsWith(host + "/",StringComparison.OrdinalIgnoreCase))
            repository.Text = profile.WorkingImage[(host.Length + 1)..].Split(new[] { ':', '@' }, 2)[0];
        var tag = Options(ContentPanel,"Тег",[], -1);
        tag.IsEditable = true;
        var login = new StackPanel { Visibility = Visibility.Collapsed };
        var user = Input(login,"Логин registry","");
        var secret = new PasswordBox { Margin = new Thickness(0,2,0,8) };
        AutomationProperties.SetName(secret,"Пароль или токен registry");
        login.Children.Add(Text("Пароль или токен registry"));
        login.Children.Add(secret);
        ContentPanel.Children.Add(login);
        ServerRegistry Current() => new(transport,address.Text.Trim(),profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage);
        string? deniedHost = null;
        async Task LoadRepositories()
        {
            if (string.IsNullOrWhiteSpace(address.Text)) return;
            try
            {
                var name = repository.Text;
                repository.ItemsSource = await Current().ListRepositoriesAsync(ct);
                repository.Text = name;
            }
            catch (ServerRegistryException error) when (error.HttpStatus is 401 or 403 or 404)
            {
                StatusText.Text = "Каталог недоступен. Можно указать имя образа вручную.";
                if (error.HttpStatus == 401) { deniedHost = address.Text.Trim(); login.Visibility = Visibility.Visible; }
            }
        }
        async Task LoadTags()
        {
            if (string.IsNullOrWhiteSpace(repository.Text)) return;
            try { tag.ItemsSource = await Current().ListTagsAsync(repository.Text.Trim(),ct); }
            catch (ServerRegistryException error) when (error.HttpStatus is 401 or 403 or 404)
            {
                StatusText.Text = "Список тегов недоступен. Можно указать тег вручную.";
                if (error.HttpStatus == 401) { deniedHost = address.Text.Trim(); login.Visibility = Visibility.Visible; }
            }
        }
        ContentPanel.Children.Add(Buttons(Button("Обновить каталог",LoadRepositories),Button("Получить теги",LoadTags),
            Button("Получить образ",async () =>
            {
                var current = Current();
                var reference = $"{current.RegistryHost}/{repository.Text.Trim()}{(tag.Text.StartsWith("sha256:",StringComparison.Ordinal) ? '@' : ':')}{tag.Text.Trim()}";
                try
                {
                    if (login.Visibility == Visibility.Visible && address.Text.Trim() == deniedHost && secret.Password.Length > 0)
                    {
                        await current.LoginAsync(user.Text.Trim(),secret.Password,ct);
                        secret.Clear();
                    }
                    await WithCurrentImages(profile,transport,async verified =>
                    {
                        var guarded = new ServerRegistry(transport,current.RegistryHost,verified.WorkingImage,verified.DockerConfigPath,verified.RollbackImage);
                        await guarded.PullAsync(reference,ct);
                    },ct);
                }
                catch (ServerRegistryException error) when (error.HttpStatus is 401 or 403)
                {
                    deniedHost = address.Text.Trim();
                    login.Visibility = Visibility.Visible;
                    StatusText.Text = "Приватный registry запросил вход.";
                    return;
                }
                SaveProfile(profile = profile with { Registry = current.RegistryHost });
                StatusText.Text = $"Образ {reference} получен на сервере.";
                await RefreshImageCount(profile,transport,ct);
                await ShowImagesAsync(profile,transport,ct);
            }),Button("Отмена",() => ShowImagesAsync(profile,transport,ct))));
        await LoadRepositories();
        if (repository.Text.Length > 0) await LoadTags();
    }
}
