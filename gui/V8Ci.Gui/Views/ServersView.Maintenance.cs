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
            description += $" · Версия {info.DockerVersion}" + (imageCount is { } number ? $" · Подготовлено образов для v8-ci: {number}" : " · Число образов не определено");
        var actions = new List<Button>();
        if (info.DockerStatus == ServerDockerStatus.Missing && info.CanInstallDocker)
            actions.Add(Button("Установить Docker", async () =>
            {
                if (!Confirm($"Установить Docker на {profile.Host} из официального репозитория для {info.OperatingSystem}?", "Установить Docker")) return;
                inspection = await new ServerMaintenance(transport,profile.BinaryPath).InstallDockerAsync(true,ct);
                StatusText.Text = inspection.DockerStatus == ServerDockerStatus.Running ? "Docker установлен и работает." : inspection.Message??"Не удалось установить Docker.";
                ShowResult(StatusText.Text,inspection.DockerStatus==ServerDockerStatus.Running);
                await RefreshImageCount(profile,transport,ct);
                ShowCard();
            }));
        else
        {
            actions.Add(Button("Образы", () => ShowImagesAsync(profile,transport,ct), info.DockerStatus == ServerDockerStatus.Running));
            actions.Add(DockerUpdateButton(profile,transport,ct,info.DockerStatus == ServerDockerStatus.Running));
        }
        ContentPanel.Children.Add(Row("Docker", description, actions.ToArray()));
    }

    private int? imageCount;
    private IReadOnlyList<ServerImage>? observedImages;
    private async Task RefreshImageCount(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        imageCount = null;
        if (inspection?.DockerStatus != ServerDockerStatus.Running) return;
        try
        {
            var images = await Registry(profile,transport).ListImagesAsync(ct);
            ct.ThrowIfCancellationRequested();
            observedImages = images;
            imageCount = images.Where(item => IsProjectCiImage(profile, item)).Select(item => item.Id).Distinct().Count();
        }
        catch (IOException) { }
    }

    private ServerRegistry Registry(ServerProfile profile, IServerSsh transport) =>
        new(transport,ServerImageTarget.Registry(profile),profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage,ServerProjectProfiles.ProtectedImages(profile));

    private static void RequireRegistryEditable(ServerProfile profile)
    {
        if(profile.ImageOperationId is not null && (profile.PendingImageInputs??profile.ImageInputs)?.TargetRepository is null)
            throw new InvalidOperationException("Сначала завершите текущую сборку и закройте её результат, затем измените registry.");
    }

    private async Task ShowBinaryUpdate(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        var cleaner = new ServerAutoClean(transport,profile);
        ServerAutoCleanStatus? existingClean = null;
        string? cleanInspectionError = null;
        try { existingClean = await cleaner.InspectAsync(ct); }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Text.Json.JsonException or
            TimeoutException or Renci.SshNet.Common.SshException)
        { cleanInspectionError = error.Message; }
        ct.ThrowIfCancellationRequested();
        ContentPanel.Children.Clear();
        ContentPanel.Children.Add(Row(inspection?.V8CiVersion is null ? "Установить v8-ci" : "Обновить v8-ci", profile.Name));
        var local = FileInput(ContentPanel,"Файл v8-ci на ПК",profile.LocalBinaryPath,"Linux v8-ci|v8-ci|Все файлы|*");
        AddSavedFilePaths(local, "Файл v8-ci на ПК", () => store.Load()
            .Select(item => item.LocalBinaryPath.Trim()).Where(path => path.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        ServerPath(ContentPanel).Text = profile.BinaryPath;
        var autoClean = new CheckBox { Content = "Автоматически очищать старые данные v8-ci", IsChecked = true, Margin = new Thickness(0,8,0,8) };
        AutomationProperties.SetName(autoClean,"Автоматическая очистка v8-ci");
        ContentPanel.Children.Add(autoClean);
        var retention = Input(ContentPanel,"Хранить данные, дней",existingClean?.RetentionDaysDisplay ?? "3");
        AutomationProperties.SetName(retention,"Срок хранения данных v8-ci, дней");
        if (existingClean is not null)
        {
            autoClean.IsChecked = existingClean.Enabled && existingClean.Active;
            autoClean.IsEnabled = false;
            retention.Text = existingClean.RetentionDaysDisplay;
            retention.IsEnabled = false;
            ContentPanel.Children.Add(Text("Существующее расписание сохранится. " + existingClean.Description));
        }
        else
        {
            autoClean.Checked += (_,_) => retention.IsEnabled = true;
            autoClean.Unchecked += (_,_) => retention.IsEnabled = false;
            ContentPanel.Children.Add(Text("Очистка управляемых данных в 06:00 и 18:00 по Москве. Образы и кеш Docker не удаляются."));
            if (cleanInspectionError is not null)
                ContentPanel.Children.Add(Text("Расписание пока не удалось проверить: " + cleanInspectionError + ". Перед настройкой оно будет проверено повторно."));
        }
        ContentPanel.Children.Add(Buttons(Button("Установить и проверить", async () =>
        {
            var retentionDays = 3;
            if (autoClean.IsChecked == true && existingClean is null &&
                (!int.TryParse(retention.Text.Trim(),out retentionDays) || retentionDays is < 1 or > 3650))
            {
                ShowResult("Укажите срок хранения от 1 до 3650 дней.",false);
                retention.Focus();
                return;
            }
            var file = local.Text.Trim();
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
                var succeeded=result.Succeeded;
                StatusText.Text = result.Succeeded ? $"v8-ci установлен. На сервере {result.Inspection.V8CiVersion}." : result.Error ?? "Не удалось обновить v8-ci.";
                if (result.Succeeded)
                {
                    try
                    {
                        if (Shell.Documents is not { } documents)
                            throw new IOException("Проект закрыт.");
                        var saved = store.UpdateConnected(profile, LocalProjectKey.From(documents),
                            current => current with { LocalBinaryPath = file });
                        if (selected?.Id == saved.Id) selected = saved;
                        Shell.RefreshConnectedProfile(saved);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
                    {
                        StatusText.Text += " Не удалось сохранить путь на ПК. " + error.Message;
                        succeeded = false;
                    }
                }
                if (result.Succeeded && (autoClean.IsChecked == true || existingClean is not null || cleanInspectionError is not null))
                {
                    try
                    {
                        var cleanStatus = autoClean.IsChecked == true
                            ? await cleaner.EnsureAsync(retentionDays,ct)
                            : await cleaner.InspectAsync(ct);
                        if (cleanStatus is null || !cleanStatus.Enabled || !cleanStatus.Active)
                            throw new InvalidOperationException(cleanStatus?.Description ?? cleanInspectionError ?? "Расписание не найдено.");
                        StatusText.Text += " Автоматическая очистка: " + cleanStatus.Description;
                    }
                    catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or
                        System.Text.Json.JsonException or TimeoutException or Renci.SshNet.Common.SshException)
                    {
                        StatusText.Text += " Автоматическую очистку настроить не удалось: " + error.Message;
                        succeeded=false;
                    }
                }
                if (!result.Succeeded && result.Inspection.DockerStatus == ServerDockerStatus.Unknown)
                {
                    DisconnectCore();
                    StatusText.Text = "Не удалось подтвердить состояние сервера. Подключитесь повторно. " + result.Error;
                }
                ShowResult(StatusText.Text,succeeded);
            }
            catch (Exception error) when (error is TimeoutException or Renci.SshNet.Common.SshException)
            {
                DisconnectCore();
                ShowResult("Связь с сервером прервана. Подключитесь снова и проверьте результат обновления. " + error.Message,false);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or
                HttpRequestException or TimeoutException or Renci.SshNet.Common.SshException)
            { ShowResult("Не удалось обновить v8-ci. " + error.Message,false); }
            ShowCard();
        }), Button("Отмена",ShowCard)));
    }

    private string? EffectiveServerImage(ServerProfile profile)=>Shell.Documents is {} documents
        ?ServerRunImages.Get(profile,LocalProjectKey.From(documents)):profile.WorkingImage;

    private string WorkingImageDescription(ServerProfile profile)
    {
        var reference = EffectiveServerImage(profile);
        if (reference is null) return "Рабочий образ не определён";
        if (observedImages is null || !string.IsNullOrWhiteSpace(profile.CiProvider) || Shell.Documents is not { } documents)
            return reference;
        var binding = ServerRunImages.Direct(profile, LocalProjectKey.From(documents));
        var image = observedImages.FirstOrDefault(item => item.Reference == reference);
        if (image is null) return reference + " · Образ недоступен";
        return image.Id != binding?.Id || !IsProjectCiImage(profile, image)
            ? reference + " · Требуется повторная проверка" : reference;
    }

    private async Task ShowImagesAsync(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        Shell.ServersPageTitle="Образы на сервере";
        if(profile.CiProvider=="GitLab")
        {
            var (project,token)=await OpenProviderAsync(provider,profile,ct);
            try
            {
                var actual=await provider.ReadImageVariableAsync(project,token,"*",ct);
                SaveProfile(profile=CurrentProfile(profile) with{WorkingImage=actual.Value});
            }
            catch(HttpRequestException error) when(error.StatusCode==System.Net.HttpStatusCode.NotFound)
            {
                SaveProfile(profile=CurrentProfile(profile) with{WorkingImage=null});
                StatusText.Text="В проекте не настроена общая переменная CI-образа.";
            }
        }
        var registry = Registry(profile,transport);
        var images = await registry.ListImagesAsync(ct);
        ct.ThrowIfCancellationRequested();
        observedImages = images;
        ContentPanel.Children.Clear();
        RenderImageNavigation(()=>{ShowCard();return Task.CompletedTask;},
            Button("Обновить список",()=>ShowImagesAsync(profile,transport,ct)),
            DockerUpdateButton(profile,transport,ct),
            Button("Получить из registry", () => ShowPullAsync(profile,transport,ct)));
        if (images.Count == 0) ContentPanel.Children.Add(Text("На сервере нет образов."));
        bool Approved(ServerImage image) => !image.IsCiImage && IsProjectCiImage(profile, image);
        var activeReference=EffectiveServerImage(profile);
        RenderImageSearch(profile.Id+":"+Shell.Documents?.Project.Id,
            images.OrderByDescending(image=>image.Reference==activeReference||image.Digests.Contains(activeReference??"",StringComparer.Ordinal)).ToArray(),image=>ImageRow(profile,image,
                async () =>
                {
                    if(string.IsNullOrWhiteSpace(profile.CiProvider))
                    {
                        await CheckImageCompatibilityAsync(()=>Shell.SelectRemoteImageAsync(image,ct,store));
                        await ShowImagesAsync(CurrentProfile(profile),transport,ct);
                        ShowResult("Образ проверен и выбран для CI.");
                    }
                    else await ActivateImageAsync(profile,transport,image.Reference,image.Id,PublishedDigest(image),ct);
                },async () =>
            {
                var projectKey=LocalProjectKey.From(Shell.Documents!);
                await using var inputLease=await AcquireServerInputLeaseAsync(profile,ct);
                await using var tagLease=await AcquireServerTagLeaseAsync(profile,image.Reference,ct);
                profile=CurrentProfile(profile);
                var affected=ServerRunImages.RemovalProjects(profile,image);
                var warning=affected.Count==0?"":"\nБудет снят выбор этого образа для проектов:\n"+string.Join("\n",affected);
                if (!Confirm($"Удалить образ {image.Reference} с {profile.Name}?\n{image.Id}{warning}", "Удалить образ")) return;
                await WithCurrentImages(profile,transport,async verified =>
                {
                    var providerWorkingImage=verified.WorkingImage;
                    var removable=ServerRunImages.WithoutDirectSelectionProtection(verified);
                    if(ServerRunImages.IsProtected(removable,image))throw new IOException("Образ используется в CI, для отката или незавершённой операции.");
                    var guarded = Registry(removable,transport);
                    var refreshed = await guarded.ListImagesAsync(ct);
                    if (!refreshed.Any(item => item.Reference == image.Reference && item.Id == image.Id))
                        throw new InvalidOperationException("Образ изменился. Обновите список перед удалением.");
                    verified = CurrentProfile(verified);
                    var currentSelection=ServerRunImages.Direct(verified,projectKey)?.Reference;
                    if(currentSelection is not null&&(SameImageTag(currentSelection,image.Reference)||currentSelection==image.Id||image.Digests.Contains(currentSelection,StringComparer.Ordinal)))
                        throw new IOException("Этот образ уже выбран для текущего проекта. Сначала выберите другой образ.");
                    removable=ServerRunImages.WithoutDirectSelectionProtection(verified);
                    if (ServerRunImages.IsProtected(removable,image)) throw new IOException("Образ используется в CI, для отката или незавершённой операции.");
                    guarded = new ServerRegistry(transport,ServerImageTarget.Registry(removable),removable.WorkingImage,
                        removable.DockerConfigPath,removable.RollbackImage,
                        ServerProjectProfiles.ProtectedImages(removable).Concat(new[]{currentSelection}.OfType<string>()).ToArray());
                    await guarded.RemoveAsync(image.Reference,providerWorkingImage,verified.RollbackImage,ct,image.Id);
                    profile=store.UpdateConnected(verified,projectKey,
                        current=>ServerRunImages.WithoutDeletedImage(current,image));
                    selected=profile;
                    Shell.RefreshConnectedProfile(profile);
                },ct);
                await RefreshImageCount(profile,transport,ct);
                await ShowImagesAsync(profile,transport,ct);
                ShowResult($"Образ {image.Reference} удалён с сервера.");
            }, Approved(image), async () =>
            {
                await CheckImageCompatibilityAsync(() => Shell.ApproveRemoteImageAsync(image, ct, store));
                var updated = CurrentProfile(profile);
                selected = updated;
                await RefreshImageCount(updated, transport, ct);
                await ShowImagesAsync(updated, transport, ct);
                ShowResult("Образ проверен для текущего проекта.");
            }),image=>image.IsCiImage||Approved(image),
            image=>Approved(image)||ProjectImages.Matches(image,Shell.Documents?.Project.Name??"",new[]{EffectiveServerImage(profile)}));
    }

    private bool IsProjectCiImage(ServerProfile profile, ServerImage image)
    {
        if (image.IsCiImage) return true;
        if (Shell.Documents is not { } documents) return false;
        if (!ServerRunImages.IsApproved(profile, LocalProjectKey.From(documents), image, false)) return false;
        try
        {
            var executionProfile = documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
            return ServerRunImages.IsApproved(profile, LocalProjectKey.From(documents), image,
                ServerDirectRun.RequiresEdt(documents.ConfigurationPath, executionProfile) == true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException) { return false; }
    }

    private static string? PublishedDigest(ServerImage image)
    {
        try {return DigestFor(image);}
        catch(IOException){return null;}
    }

    internal Border ImageRow(ServerProfile profile,ServerImage image,Func<Task> use,Func<Task> remove,
        bool approved = false, Func<Task>? approve = null)
    {
        var reference=DataContext is V8Ci.Gui.Shell.ShellViewModel ? EffectiveServerImage(profile):profile.WorkingImage;
        var current=image.Reference==reference || image.Digests.Contains(reference??"",StringComparer.Ordinal);
        if(current && string.IsNullOrWhiteSpace(profile.CiProvider) && DataContext is V8Ci.Gui.Shell.ShellViewModel && Shell.Documents is {} document)
            current=(image.IsCiImage || approved) && ServerRunImages.Direct(profile,LocalProjectKey.From(document))?.Id==image.Id;
        var actions=new List<Button>();
        var pendingCandidate=profile.LocalImageDelivery?.Artifact?.Image.Id==image.Id;
        if(!current && (image.IsCiImage || approved) && string.IsNullOrWhiteSpace(profile.CiProvider))
            actions.Add(Button("Использовать для CI",use,!pendingCandidate));
        if (!image.IsCiImage && !approved && approve is not null && string.IsNullOrWhiteSpace(profile.CiProvider))
            actions.Add(Button("Проверить для CI", approve));
        if(!current && image.IsCiImage && profile.CiProvider=="GitLab")
        {
            var action=Button("Использовать в "+profile.CiProvider,use,!pendingCandidate&&PublishedDigest(image) is not null && profile.WorkingImage is not null);
            if(!action.IsEnabled)action.ToolTip="Для переключения подтвердите рабочий образ и публикацию выбранного образа в registry.";
            actions.Add(action);
        }
        actions.Add(Button("Удалить",remove,!current&&!ServerRunImages.IsProtected(ServerRunImages.WithoutDirectSelectionProtection(profile),image)));
        return RenderImageRow(image,current,profile.CiProvider is "GitLab" or "GitFlic"?"Используется в "+profile.CiProvider:"Используется для CI",actions.ToArray());
    }

    private async Task ShowPullAsync(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        Shell.ServersPageTitle="Получить из registry";
        ContentPanel.Children.Clear();
        var config=await RegistryDockerConfig.ForServerAsync(transport,profile,ct);
        var registryProfile=profile with {DockerConfigPath=config};
        var form=new RegistryPullView(transport,registryProfile,ct,async reference=>
        {
            await WithCurrentImages(profile,transport,async verified=>
            {
                var host=reference[..reference.IndexOf('/')];
                await Registry(verified with {Registry=host},transport).PullAsync(reference,ct);
                SaveProfile(profile=verified with {Registry=host});
            },ct);
            ShowResult($"Образ {reference} получен на сервере.");
            await RefreshImageCount(profile,transport,ct);
            await ShowImagesAsync(profile,transport,ct);
        },()=>ShowImagesAsync(profile,transport,ct),new RegistryLoginHistory(),RegistryDockerConfig.ServerKey(profile,config));
        ContentPanel.Children.Add(form);
        await form.InitializeAsync();
    }
}
