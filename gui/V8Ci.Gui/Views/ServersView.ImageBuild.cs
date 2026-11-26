using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly DispatcherTimer imagePoll = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<Guid,RemoteImageInputs> imageDrafts = [];
    private bool imageTimerRegistered;

    private async Task ShowImageBuild(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        if (profile.ImageOperationId is { } active)
        {
            await ShowBuildStatusAsync(profile,transport,active,ct);
            return;
        }
        ContentPanel.Children.Clear();
        ContentPanel.Children.Add(Row("Обновить CI-образ","Сборка выполняется на сервере."));
        var current = imageDrafts.GetValueOrDefault(profile.Id) ?? profile.ImageInputs;
        var baseFormat = Options(ContentPanel,"Исходная база",["Выгрузка .dt","Файловая база 1Cv8.1CD"],current?.BaseFormat == RemoteBaseFormat.File ? 1 : 0);
        var baseFile = FileInput(ContentPanel,"Путь к базе на ПК",current?.Base.LocalPath ?? "","Исходная база|*.dt;*.1cd|Все файлы|*");
        var baseLocation = Text("");
        ContentPanel.Children.Add(baseLocation);
        var fileCredentials = new StackPanel();
        var baseLogin = Input(fileCredentials,"Логин базы",current?.BaseLogin ?? "");
        fileCredentials.Children.Add(Text("Пароль базы"));
        var basePassword = new PasswordBox { Margin = new Thickness(0,2,0,8) };
        AutomationProperties.SetName(basePassword,"Пароль базы");
        fileCredentials.Children.Add(basePassword);
        ContentPanel.Children.Add(fileCredentials);
        var platform = FileInput(ContentPanel,"Дистрибутив платформы на ПК",current?.Platform.LocalPath ?? "","Linux установщик|*.run;*.zip|Все файлы|*");
        var platformLocation = Text("");
        ContentPanel.Children.Add(platformLocation);
        var platformVersion = Input(ContentPanel,"Версия платформы 1С",current?.PlatformVersion ?? "8.5.1.1522");
        var edtMode = Options(ContentPanel,"EDT",["Дистрибутив EDT","Без EDT"],current is { Edt: null } ? 1 : 0);
        var edtPanel = new StackPanel();
        var edtFile = FileInput(edtPanel,"Дистрибутив EDT на ПК",current?.Edt?.LocalPath ?? "","Архив EDT|*.tar.gz|Все файлы|*");
        var edtLocation = Text("");
        edtPanel.Children.Add(edtLocation);
        var edtVersion = Input(edtPanel,"Версия EDT",current?.EdtVersion ?? "2026.1.2");
        ContentPanel.Children.Add(edtPanel);
        var runner = Input(ContentPanel,"Репозиторий v8-runner",current?.RunnerRepository ?? "https://github.com/Kyrales/v8-runner-rust.git");
        var revision = Input(ContentPanel,"Версия или ветка v8-runner",current?.RunnerRevision ?? "develop");
        var keepBase = KeepCurrent(ContentPanel,"Оставить текущую базу на сервере",current?.Base);
        var keepPlatform = KeepCurrent(ContentPanel,"Оставить текущую платформу на сервере",current?.Platform);
        var keepEdt = KeepCurrent(edtPanel,"Оставить текущий EDT на сервере",current?.Edt);
        var id = Guid.NewGuid();
        var service = new ServerImageBuild(transport,profile);

        RemoteImageInputs ReadInputs()
        {
            var format = baseFormat.SelectedIndex == 1 ? RemoteBaseFormat.File : RemoteBaseFormat.Dump;
            return new RemoteImageInputs
            {
                BaseFormat = format, Base = new(baseFile.Text.Trim(),keepBase.IsChecked == true && format == current?.BaseFormat ? current.Base.ExistingServerPath : null),
                Platform = new(platform.Text.Trim(),keepPlatform.IsChecked == true ? current?.Platform.ExistingServerPath : null),
                Edt = edtMode.SelectedIndex == 0 ? new RemoteImageInput(edtFile.Text.Trim(),keepEdt.IsChecked == true ? current?.Edt?.ExistingServerPath : null) : null,
                PlatformVersion = platformVersion.Text.Trim(), EdtVersion = edtVersion.Text.Trim(), RunnerRepository = runner.Text.Trim(),
                RunnerRevision = revision.Text.Trim(), BaseLogin = format == RemoteBaseFormat.File ? baseLogin.Text : ""
            };
        }
        void RefreshPaths()
        {
            var isFile = baseFormat.SelectedIndex == 1;
            fileCredentials.Visibility = isFile ? Visibility.Visible : Visibility.Collapsed;
            if (!isFile) basePassword.Clear();
            edtPanel.Visibility = edtMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                var layout = service.Describe(id,ReadInputs());
                baseLocation.Text = "На сервере: " + layout.BasePath;
                platformLocation.Text = "На сервере: " + layout.PlatformPath;
                edtLocation.Text = "На сервере: " + layout.EdtPath;
            }
            catch (ArgumentException)
            {
                baseLocation.Text = "Сохранённый путь требует повторного выбора файла.";
                platformLocation.Text = edtLocation.Text = "";
            }
        }
        baseFormat.SelectionChanged += (_,_) => { keepBase.IsChecked = false; RefreshPaths(); };
        edtMode.SelectionChanged += (_,_) => RefreshPaths();
        baseFile.TextChanged += (_,_) => { keepBase.IsChecked = false; RefreshPaths(); };
        platform.TextChanged += (_,_) => { keepPlatform.IsChecked = false; RefreshPaths(); };
        edtFile.TextChanged += (_,_) => { keepEdt.IsChecked = false; RefreshPaths(); };
        foreach (var keep in new[] { keepBase,keepPlatform,keepEdt }) keep.Click += (_,_) => RefreshPaths();
        RefreshPaths();
        ContentPanel.Children.Add(Buttons(Button("Проверить состав",() =>
        {
            var inputs = ReadInputs();
            var preview = service.Preview(id,inputs);
            imageDrafts[profile.Id] = inputs;
            var form = ContentPanel.Children.Cast<UIElement>().ToArray();
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(Row("Проверка состава",profile.Name));
            ContentPanel.Children.Add(Row("Исходная база",inputs.Base.LocalPath + "\n" + preview.BasePath));
            ContentPanel.Children.Add(Row("Платформа 1С",inputs.Platform.LocalPath + "\n" + preview.PlatformPath));
            ContentPanel.Children.Add(Row("EDT",inputs.Edt is null ? "Без EDT" : inputs.Edt.LocalPath + "\n" + preview.EdtPath));
            ContentPanel.Children.Add(Row("v8-runner",inputs.RunnerRepository + " · " + inputs.RunnerRevision));
            ContentPanel.Children.Add(Row("Новый образ",preview.Reference));
            var transferred = new[] { inputs.Base,inputs.Platform,inputs.Edt }.OfType<RemoteImageInput>()
                .Where(file => file.ExistingServerPath is null && File.Exists(file.LocalPath)).Sum(file => new FileInfo(file.LocalPath).Length);
            ContentPanel.Children.Add(Text($"Файлы для передачи: {transferred:N0} байт."));
            if (preview.ActivationUnavailableReason is { } reason) ContentPanel.Children.Add(Text(reason));
            ContentPanel.Children.Add(Buttons(Button("Собрать на сервере",async () =>
            {
                if (!Confirm($"Скопировать выбранные файлы и собрать {preview.Reference} на {profile.Name}?", "Собрать CI-образ")) return;
                var missing = await service.VerifyInputsAsync(inputs,ct);
                if (missing.Length > 0)
                    throw new IOException("На сервере отсутствуют файлы. Вернитесь к составу и выберите повторную передачу с ПК: " + string.Join(", ",missing));
                SaveProfile(profile = profile with { ImageOperationId = id, PendingImageInputs = inputs });
                var password = basePassword.Password;
                basePassword.Clear();
                StatusText.Text = "Подготовка файлов на сервере.";
                try
                {
                    await service.BuildAsync(id,inputs,password,ct,new Progress<string>(value => StatusText.Text = value));
                }
                catch (Exception)
                {
                    // Keep the operation ID to distinguish a rejected operation from a lost reply.
                    await ShowBuildStatusAsync(profile,transport,id,ct);
                    throw;
                }
                await ShowBuildStatusAsync(profile,transport,id,ct);
            }),Button("Назад",() =>
            {
                ContentPanel.Children.Clear();
                foreach (var item in form) ContentPanel.Children.Add(item);
            })));
        }),Button("Отмена",() => { basePassword.Clear(); ShowCard(); })));
    }

    private static CheckBox KeepCurrent(Panel panel,string title,RemoteImageInput? source)
    {
        var box = new CheckBox { Content = title, IsChecked = source?.ExistingServerPath is not null,
            Visibility = source?.ExistingServerPath is not null ? Visibility.Visible : Visibility.Collapsed };
        panel.Children.Add(box);
        return box;
    }

    private async Task ShowBuildStatusAsync(ServerProfile profile,IServerSsh transport,Guid operation,CancellationToken ct)
    {
        imagePoll.Stop();
        var result = await new ServerImageBuild(transport,profile).GetStatusAsync(operation,ct);
        ct.ThrowIfCancellationRequested();
        ContentPanel.Children.Clear();
        if (result is null)
        {
            ContentPanel.Children.Add(Row("Состояние сборки","Запись операции не найдена. Проверьте соединение перед повтором."));
            ContentPanel.Children.Add(Buttons(Button("Обновить",() => ShowBuildStatusAsync(profile,transport,operation,ct)),
                Button("Вернуться к составу",() => { SaveProfile(profile with { ImageOperationId = null }); ShowCard(); })));
            return;
        }
        ContentPanel.Children.Add(Row(result.Verified ? "CI-образ готов" : "Сборка на сервере",$"{result.Reference}\n{result.Stage} · {result.Status}"));
        if (!string.IsNullOrWhiteSpace(result.Log))
            ContentPanel.Children.Add(new TextBox { Text = result.Log,IsReadOnly = true,Height = 230,TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
        if (result.Verified)
        {
            if (profile.PendingImageInputs is { } pending)
            {
                var previous = new ServerImageBuild(transport,profile).Preview(operation,pending);
                SaveProfile(profile = profile with { ImageInputs = previous.Promote(pending), PendingImageInputs = null });
                imageDrafts.Remove(profile.Id);
            }
            await RefreshImageCount(profile,transport,ct);
            if (profile.CiProvider == "GitLab" && profile.WorkingImage is not null && result.IsActivationEligible && profile.PendingImageChange is null)
            {
                ContentPanel.Children.Add(Row("Сейчас в GitLab",profile.WorkingImage));
                ContentPanel.Children.Add(Row("Новый образ",result.Reference,Button("Использовать в GitLab",
                    () => ActivateImageAsync(profile,transport,result.Reference,result.ImageId,result.Digest,ct))));
            }
        }
        var finished = result.Verified || result.Status is "failed" or "succeeded" or "ready";
        var actions = Buttons(Button("Обновить состояние",() => ShowBuildStatusAsync(profile,transport,operation,ct)),Button("В карточку сервера",ShowCard));
        if (finished)
        {
            actions.Children.Add(Button("Новая сборка",async () => { SaveProfile(profile = profile with { ImageOperationId = null,PendingImageInputs = null }); await ShowImageBuild(profile,transport,ct); }));
            actions.Children.Add(Button("Закрыть результат",() => { SaveProfile(profile with { ImageOperationId = null,PendingImageInputs = null }); ShowCard(); }));
        }
        else if (result.Status == "staging")
            actions.Children.Add(Button("Начать заново",async () =>
            {
                if (!Confirm("Подтвердите, что передача файлов остановлена. Будет создана отдельная операция сборки.", "Начать заново")) return;
                var build = new ServerImageBuild(transport,profile);
                var latest = await build.GetStatusAsync(operation,ct);
                if (latest?.Status != "staging") { await ShowBuildStatusAsync(profile,transport,operation,ct); return; }
                await build.DiscardStagingAsync(operation,ct);
                SaveProfile(profile = profile with { ImageOperationId = null,PendingImageInputs = null });
                await ShowImageBuild(profile,transport,ct);
            }));
        ContentPanel.Children.Add(actions);
        if (!finished)
        {
            if (!imageTimerRegistered)
            {
                imageTimerRegistered = true;
                imagePoll.Tick += async (_,_) =>
                {
                    if (!IsVisible || selected is not { ImageOperationId: { } current } active || ssh is null) { imagePoll.Stop(); return; }
                    await ExecuteAsync(() => ShowBuildStatusAsync(active,ssh,current,ConnectionToken));
                };
            }
            imagePoll.Start();
        }
    }

    private async Task ActivateImageAsync(ServerProfile profile,IServerSsh transport,string reference,string? expectedId,string? expectedDigest,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedId) || string.IsNullOrWhiteSpace(expectedDigest) || profile.WorkingImage is null)
            throw new InvalidOperationException("Невозможно подтвердить образ и текущий тег.");
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var previous = await provider.ReadImageVariableAsync(project,token,"*",ct);
        if (previous.Value != profile.WorkingImage) throw new InvalidOperationException("Рабочий образ изменился. Обновите подключение GitLab.");
        var rollback = profile.PendingImageChange;
        if (rollback is not null) throw new InvalidOperationException("Сначала проверьте результат предыдущего переключения.");
        await CoordinateGitLab(profile,transport,project,token,async operationCt =>
        {
            var current = await provider.ReadImageVariableAsync(project,token,"*",operationCt);
            if (current != previous) throw new IOException("Рабочий образ изменился во время ожидания.");
            var images = await Registry(profile,transport).ListImagesAsync(operationCt);
            var previousImage = images.FirstOrDefault(image => image.Reference == previous.Value)
                ?? throw new IOException("Предыдущий образ недоступен на сервере. Переключение остановлено.");
            var previousDigest = DigestFor(previousImage);
            if (await new ServerRegistry(transport,null,previous.Value,profile.DockerConfigPath).GetManifestDigestAsync(previous.Value,operationCt) != previousDigest)
                throw new IOException("Рабочий тег в registry изменился. Откат не гарантирован, переключение остановлено.");
            var candidate = images.FirstOrDefault(image => image.Reference == reference);
            var published = new ServerRegistry(transport,null,reference,profile.DockerConfigPath);
            if (candidate is null || candidate.Id != expectedId || DigestFor(candidate) != expectedDigest ||
                await published.GetManifestDigestAsync(reference,operationCt) != expectedDigest)
                throw new IOException("Опубликованный образ изменился. Переключение остановлено.");
            rollback = new(previous.Value,previousImage.Id,previousDigest,reference,expectedId,expectedDigest);
            SaveProfile((selected ?? profile) with { PendingImageChange = rollback });
            await provider.WriteImageVariableAsync(project,token,previous,reference,operationCt);
        },ct,imageSwitch:true);
        SaveProfile((selected ?? profile) with { WorkingImage = reference,RollbackImage = previous.Value,RollbackImageId = rollback!.PreviousId,
            RollbackImageDigest = rollback.PreviousDigest,PendingImageChange = null,ImageOperationId = null });
        StatusText.Text = "GitLab использует новый CI-образ. Проверка в pipeline ожидается.";
        ShowCard();
    }

    private async Task RollBackImageAsync(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        if (profile.RollbackImage is not { } rollback || profile.WorkingImage is not { } active ||
            !Confirm($"Текущий образ: {active}\nВернуть: {rollback}", "Откатить CI-образ")) return;
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var previous = await provider.ReadImageVariableAsync(project,token,"*",ct);
        if (previous.Value != active) throw new InvalidOperationException("Рабочий образ изменился. Обновите подключение GitLab.");
        var images = await Registry(profile,transport).ListImagesAsync(ct);
        var currentImage = images.FirstOrDefault(image => image.Reference == active);
        var candidate = images.FirstOrDefault(image => image.Reference == rollback);
        if (currentImage is null || candidate is null || profile.RollbackImageId != candidate.Id || profile.RollbackImageDigest is null)
            throw new InvalidOperationException("Сохранённый образ для отката отсутствует или изменился.");
        var next = new PendingImageChange(active,currentImage.Id,DigestFor(currentImage),rollback,candidate.Id,profile.RollbackImageDigest);
        await CoordinateGitLab(profile,transport,project,token,async operationCt =>
        {
            var listed = await Registry(profile,transport).ListImagesAsync(operationCt);
            var restored = listed.FirstOrDefault(image => image.Reference == rollback);
            if (restored is null || restored.Id != candidate.Id || DigestFor(restored) != next.NextDigest ||
                await new ServerRegistry(transport,null,rollback,profile.DockerConfigPath).GetManifestDigestAsync(rollback,operationCt) != next.NextDigest)
                throw new IOException("Образ для отката изменился во время ожидания.");
            SaveProfile((selected ?? profile) with { PendingImageChange = next });
            await provider.WriteImageVariableAsync(project,token,previous,rollback,operationCt);
        },ct,imageSwitch:true);
        SaveProfile((selected ?? profile) with { WorkingImage = rollback,RollbackImage = null,RollbackImageId = null,RollbackImageDigest = null,PendingImageChange = null });
        StatusText.Text = "Предыдущий CI-образ восстановлен.";
        ShowCard();
    }

    private static string DigestFor(ServerImage image)
    {
        var separator = image.Reference.LastIndexOf(':');
        var repository = separator > image.Reference.LastIndexOf('/') ? image.Reference[..separator] : image.Reference;
        return image.Digests.FirstOrDefault(value => value.StartsWith(repository + "@sha256:",StringComparison.Ordinal))?.Split('@',2)[1]
            ?? throw new IOException("Не удалось подтвердить идентификатор образа в registry.");
    }

    private async Task ReviewMaintenanceAsync(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var pending = profile.PendingImageChange;
        GitLabImageVariable? current = null;
        if (profile.PendingMaintenance is { ImageAccessOnly: true } browse)
        {
            if (browse.LockPath != MaintenanceLock(profile)) throw new InvalidOperationException("Запись блокировки не относится к этой операции.");
            _ = await provider.ReadImageVariableAsync(project,token,"*",ct);
            var ownership = new RemoteMaintenanceLock(transport,browse.LockPath,browse.Owner);
            if (await ownership.IsOwnedAsync(ct))
            {
                if (!Confirm("Убедитесь, что загрузка или удаление образа завершились, затем снимите блокировку операции.", "Завершить работу с образами")) return;
                await ownership.ReleaseAsync(ct);
            }
            else if (!await ownership.WasReleasedAsync(ct) && !await ownership.AbandonUnclaimedAsync(ct))
                throw new InvalidOperationException("Блокировка не принадлежит этой операции.");
            SaveProfile(profile with { PendingMaintenance = null });
            StatusText.Text = "Работа с образами доступна.";
            ShowCard();
            return;
        }
        async Task Verify(CancellationToken verifyCt)
        {
            if (pending is null)
            {
                if (profile.PendingMaintenance is { ImageSwitch: true })
                {
                    var active = await provider.ReadImageVariableAsync(project,token,"*",verifyCt);
                    if (active.Value != profile.WorkingImage) throw new IOException("Рабочий образ GitLab изменился. Нужна ручная сверка.");
                    return;
                }
                var binary = ServerSsh.Quote(ServerSsh.ValidateAbsolutePath(profile.BinaryPath));
                var manifest = ServerSsh.Quote(profile.BinaryPath + "-release.properties");
                var parent = profile.BinaryPath[..profile.BinaryPath.LastIndexOf('/')];
                var transactionLock = ServerSsh.Quote(parent + "/.v8-ci-install.lock");
                var result = await transport.RunAsync($"set -eu; if [ -f {transactionLock} ]; then exec 9<{transactionLock}; flock -n 9 || exit 75; fi; " +
                    $"actual=$(sha256sum -- {binary}); actual=${{actual%% *}}; grep -Fqx \"sha256=$actual\" {manifest}; printf '%s\\n' \"$actual\"",verifyCt);
                var actualHash = result.Output.Trim();
                var journal = profile.PendingMaintenance;
                if (result.ExitCode != 0 || (journal?.ExpectedBinaryHash is not null &&
                    actualHash != journal.ExpectedBinaryHash && actualHash != journal.PreviousBinaryHash))
                    throw new IOException("Текущий бинарник и манифест не удалось сверить. Runner остаётся в текущем состоянии.");
                return;
            }
            current = await provider.ReadImageVariableAsync(project,token,"*",verifyCt);
            var actual = (await Registry(profile,transport).ListImagesAsync(verifyCt)).FirstOrDefault(image => image.Reference == current.Value);
            var valid = actual is not null && ((current.Value == pending.NextReference && actual.Id == pending.NextId && DigestFor(actual) == pending.NextDigest) ||
                (current.Value == pending.PreviousReference && actual.Id == pending.PreviousId && DigestFor(actual) == pending.PreviousDigest));
            if (!valid || await new ServerRegistry(transport,null,current.Value,profile.DockerConfigPath).GetManifestDigestAsync(current.Value,verifyCt) != DigestFor(actual!))
                throw new IOException("Не удалось подтвердить рабочий образ GitLab. Runner остаётся в текущем состоянии.");
        }
        await Verify(ct);
        if (profile.PendingMaintenance is { } maintenance)
        {
            if (!Confirm("Состояние проверено. Подтвердите, что прежняя операция завершилась, чтобы восстановить состояние Runner и снять её блокировку.", "Завершить обслуживание")) return;
            await new GitLabMaintenance(provider,project,token,transport,MaintenanceLock(profile)).RecoverAsync(maintenance,Verify,ct);
        }
        if (pending is not null && current?.Value == pending.NextReference)
            profile = profile with { WorkingImage = pending.NextReference,RollbackImage = pending.PreviousReference,
                RollbackImageId = pending.PreviousId,RollbackImageDigest = pending.PreviousDigest,ImageOperationId = null };
        SaveProfile(profile with { PendingMaintenance = null,PendingImageChange = null });
        inspection = await new ServerMaintenance(transport,profile.BinaryPath).InspectAsync(ct);
        StatusText.Text = "Фактическое состояние проверено. Обслуживание завершено.";
        ShowCard();
    }
}
