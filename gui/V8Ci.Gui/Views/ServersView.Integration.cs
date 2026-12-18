using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly SecretStore providerSecrets = new();
    private readonly CiProviderClient provider = new();

    private void AppendIntegration(ServerProfile profile)
    {
        var label = string.IsNullOrEmpty(profile.CiProvider) ? "GitLab / GitFlic" : profile.CiProvider;
        ContentPanel.Children.Add(Row(label,profile.ProjectUrl ?? "Проект не подключён",
            Button("Настроить " + (string.IsNullOrEmpty(profile.CiProvider) ? "CI" : profile.CiProvider), () => ShowProviderAsync(profile),CanRebind(profile))));
    }

    private async Task ShowProviderAsync(ServerProfile profile)
    {
        var formToken = ConnectionToken;
        var remote = await GitRemoteAsync(Shell.SelectedProject?.RepositoryPath,formToken);
        formToken.ThrowIfCancellationRequested();
        ContentPanel.Children.Clear();
        var kind = Options(ContentPanel,"Провайдер",["Не использовать","GitLab","GitFlic"],profile.CiProvider switch { "GitLab" => 1,"GitFlic" => 2,_ => 0 });
        var fields = new StackPanel();
        var address = Input(fields,"URL проекта",profile.ProjectUrl ?? "");
        var password = new PasswordBox { Margin = new Thickness(0,2,0,8) };
        fields.Children.Add(Text("Токен проекта"));
        fields.Children.Add(password);
        AutomationProperties.SetName(password,"Токен проекта");
        var tokenState = Text("");
        tokenState.Margin = new Thickness(0,0,0,10);
        tokenState.SetResourceReference(ForegroundProperty,"MutedBrush");
        fields.Children.Add(tokenState);
        ContentPanel.Children.Add(fields);
        var tokenRequest = 0;
        async Task RefreshTokenState()
        {
            var request = ++tokenRequest;
            tokenState.Text = "Токен не указан";
            try
            {
                if (kind.SelectedIndex == 0 || address.Text.Length == 0) return;
                var target = CiProjectLink.Resolve(address.Text,kind.SelectedIndex == 2 ? CiProvider.GitFlic : CiProvider.GitLab);
                var savedToken = await providerSecrets.GetAsync(target.CredentialKey,"CI_TOKEN");
                if (request != tokenRequest) return;
                tokenState.Text = string.IsNullOrEmpty(savedToken) ? "Токен не указан" :
                    "Токен сохранён в Windows · ••••••••" + (savedToken.Length > 8 ? savedToken[^4..] : "");
            }
            catch (ArgumentException) { }
            catch (IOException) { if (request == tokenRequest) tokenState.Text = "Сохранённый токен недоступен"; }
        }
        void SuggestAddress()
        {
            fields.Visibility = kind.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (kind.SelectedIndex == 0 || remote is null) return;
            var expected = kind.SelectedIndex == 2 ? CiProvider.GitFlic : CiProvider.GitLab;
            try
            {
                var detected = CiProjectLink.Resolve(remote,expected);
                if (expected == CiProvider.GitFlic && !detected.WebUrl.Host.Contains("gitflic",StringComparison.OrdinalIgnoreCase)) return;
                if (expected == CiProvider.GitLab && detected.WebUrl.Host.Contains("gitflic",StringComparison.OrdinalIgnoreCase)) return;
                if (address.Text.Length == 0) address.Text = detected.WebUrl.AbsoluteUri;
            }
            catch (ArgumentException) { }
        }
        SuggestAddress();
        address.TextChanged += async (_,_) => await RefreshTokenState();
        password.PasswordChanged += (_,_) =>
        {
            if (password.Password.Length > 0) { ++tokenRequest; tokenState.Text = "Будет сохранён новый токен"; }
            else _ = RefreshTokenState();
        };
        await RefreshTokenState();
        formToken.ThrowIfCancellationRequested();
        var save = Button(kind.SelectedIndex == 0 ? "Сохранить" : "Сохранить и проверить подключение",async () =>
        {
            if (kind.SelectedIndex == 0)
            {
                imageDrafts.Remove(profile.Id);
                SaveProfile(CurrentProfile(profile) with { CiProvider = "",ProjectUrl = null,CiProjectId = null,WorkingImage = null,LaunchRunnerName = null,
                    RollbackImage = null,RollbackImageId = null,RollbackImageDigest = null,ImageInputs = null,PendingImageInputs = null });
                ShowResult("Привязка CI удалена.");
                ShowCard();
                return;
            }
            var ct = ConnectionToken;
            var link = CiProjectLink.Resolve(address.Text,kind.SelectedIndex == 2 ? CiProvider.GitFlic : CiProvider.GitLab);
            var entered = password.Password;
            var token = entered.Length > 0 ? entered : await providerSecrets.GetAsync(link.CredentialKey,"CI_TOKEN");
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Введите токен проекта.");
            var verified = await provider.VerifyAsync(link,token,ct);
            if (entered.Length == 0 && profile.ProjectUrl == verified.WebUrl.AbsoluteUri && profile.CiProjectId is { } oldId && oldId != verified.ProjectId)
                throw new InvalidOperationException("Проект по этому адресу изменился. Введите токен нового проекта.");
            var same = profile.CiProjectId == verified.ProjectId && profile.ProjectUrl == verified.WebUrl.AbsoluteUri;
            if (!same) imageDrafts.Remove(profile.Id);
            var updated = CurrentProfile(profile) with { CiProvider = verified.Provider.ToString(),ProjectUrl = verified.WebUrl.AbsoluteUri,
                CiProjectId = verified.ProjectId,WorkingImage = null,LaunchRunnerName = null,
                RollbackImage = same ? profile.RollbackImage : null,RollbackImageId = same ? profile.RollbackImageId : null,
                RollbackImageDigest = same ? profile.RollbackImageDigest : null,ImageInputs = same ? profile.ImageInputs : null };
            if (verified.Provider == CiProvider.GitLab)
            {
                try { updated = updated with { WorkingImage = (await provider.ReadImageVariableAsync(verified,token,"*",ct)).Value }; }
                catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound) { }
                try
                {
                    var runners = await provider.ListProjectRunnersAsync(verified,token,ct);
                    var names = runners.Where(runner => runner.RunnerType == "project_type").Select(runner => runner.Description).Where(name => name.Length > 0).Distinct().ToArray();
                    var runner = names.Length switch { 0 => null,1 => names[0],_ => ChooseRunner(names,profile.LaunchRunnerName) };
                    updated = updated with { LaunchRunnerName = runner };
                }
                catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound) { }
                if (ssh is { } transport && verified.DefaultBranch is { Length: > 0 } branch)
                {
                    await ServerDirectRun.PrepareGitLabAllureLocksAsync(updated, transport, provider, verified, token,
                        new CiRef(branch, IsTag: false), () => ReferenceEquals(ssh, transport) && !ct.IsCancellationRequested, ct);
                }
            }
            if (entered.Length > 0) await providerSecrets.SetAsync(link.CredentialKey,"CI_TOKEN",entered);
            ct.ThrowIfCancellationRequested();
            SaveProfile(updated);
            password.Clear();
            ShowResult($"Настройки {updated.CiProvider} сохранены. Подключение проверено.");
            ShowCard();
        });
        kind.SelectionChanged += (_, _) =>
        {
            address.Text = "";
            password.Clear();
            SuggestAddress();
            save.Content = kind.SelectedIndex == 0 ? "Сохранить" : "Сохранить и проверить подключение";
        };
        ContentPanel.Children.Add(Buttons(save,Button("Отмена",ShowCard)));
    }

    private string? ChooseRunner(string[] names, string? previous)
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        var choices = Options(panel,"Runner проекта",names,Math.Max(0,Array.IndexOf(names,previous)));
        var finish = new Button { Content = "Выбрать", IsDefault = true };
        panel.Children.Add(finish);
        var dialog = new Window { Title = "Выберите Runner этого сервера", Content = panel, SizeToContent = SizeToContent.Height,
            Width = 480, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        finish.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? choices.SelectedItem as string : null;
    }

    internal static async Task<(CiProjectLink Project,string Token)> OpenProviderAsync(CiProviderClient client, ServerProfile profile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profile.ProjectUrl) || !Enum.TryParse<CiProvider>(profile.CiProvider,out var kind))
            throw new InvalidOperationException("Подключите проект GitLab или GitFlic.");
        var initial = CiProjectLink.Resolve(profile.ProjectUrl,kind);
        var token = await new SecretStore().GetAsync(initial.CredentialKey,"CI_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Введите токен проекта в настройках подключения.");
        var verified = await client.VerifyAsync(initial,token,ct);
        if (profile.CiProjectId != verified.ProjectId) throw new InvalidOperationException("Привязка CI изменилась. Проверьте проект повторно.");
        return (verified,token);
    }

    private async Task CoordinateGitLab(ServerProfile profile, IServerSsh transport, Func<CancellationToken,Task> apply, CancellationToken ct,bool imageSwitch=false,
        Action<PendingServerMaintenance?>? saveMaintenance=null)
    {
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        await CoordinateGitLab(profile,transport,project,token,apply,ct,imageSwitch,saveMaintenance);
    }

    private async Task CoordinateGitLab(ServerProfile profile, IServerSsh transport, CiProjectLink project, string token,
        Func<CancellationToken,Task> apply, CancellationToken ct,bool imageSwitch = false,Action<PendingServerMaintenance?>? saveMaintenance=null)
    {
        if (string.IsNullOrWhiteSpace(profile.LaunchRunnerName)) throw new InvalidOperationException("Настройте Runner проекта перед обновлением.");
        var eligible = (await provider.ListProjectRunnersAsync(project,token,ct)).Where(runner =>
            runner.RunnerType == "project_type" && runner.Description == profile.LaunchRunnerName).ToArray();
        if (eligible.Length != 1) throw new InvalidOperationException("Не удалось однозначно определить Runner проекта.");
        var path = MaintenanceLock(profile);
        if (profile.PendingMaintenance is not null) throw new InvalidOperationException("Сначала проверьте незавершённое обслуживание.");
        await new GitLabMaintenance(provider,project,token,transport,path).ApplyAsync(eligible[0],apply,ct,
            pending =>
            {
                var value=pending is null ? null : pending with { ImageSwitch = imageSwitch };
                if(saveMaintenance is not null)saveMaintenance(value);
                else SaveProfile(CurrentProfile(profile) with { PendingMaintenance=value });
            });
    }

    private static string MaintenanceLock(ServerProfile profile)
    {
        var projectRoot = profile.BinaryPath.EndsWith("/tools/v8-ci",StringComparison.Ordinal) ? profile.BinaryPath[..^"/tools/v8-ci".Length] : null;
        return profile.GitLabActivationLockPath ?? (projectRoot is not null ? projectRoot + "/locks/image-activation.lock"
            : ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/')+"/image-activation.lock");
    }

    private async Task WithCurrentImages(ServerProfile profile,IServerSsh transport,Func<ServerProfile,Task> apply,CancellationToken ct)
    {
        profile = CurrentProfile(profile);
        if (profile.CiProvider != "GitLab")
        {
            if (profile.CiProvider == "GitFlic")
                throw new InvalidOperationException("Для подключённого GitFlic нужно определить рабочий образ перед загрузкой или удалением.");
            if (profile.PendingImageChange is not null)
                throw new InvalidOperationException("Подключите рабочий проект GitLab, чтобы проверить защищённые образы.");
            await apply(profile);
            return;
        }
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var path = MaintenanceLock(profile);
        var owner = Guid.NewGuid().ToString("N");
        if (profile.PendingMaintenance is not null || profile.PendingImageChange is not null)
            throw new InvalidOperationException("Сначала сверите предыдущее обслуживание CI.");
        var ownership = new RemoteMaintenanceLock(transport,path,owner);
        SaveProfile(profile with { PendingMaintenance = new(owner,0,false,path,true) });
        if (!await ownership.AcquireAsync(ct))
        {
            SaveProfile(profile);
            throw new IOException("На сервере уже выполняется обслуживание CI.");
        }
        var safeToRelease = true;
        try
        {
            var variable = await provider.ReadImageVariableAsync(project,token,"*",ct);
            safeToRelease = false;
            await apply(profile with { WorkingImage = variable.Value });
            safeToRelease = true;
        }
        catch (Exception error) when (error is ServerRegistryException or ArgumentException or InvalidOperationException)
        { safeToRelease = true; throw; }
        finally
        {
            if (safeToRelease)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await ownership.ReleaseAsync(cleanup.Token);
                SaveProfile(CurrentProfile(profile) with { PendingMaintenance = null });
                try { await ownership.CleanupAsync(cleanup.Token); }
                catch (Exception error) when (error is IOException or TimeoutException or Renci.SshNet.Common.SshException or OperationCanceledException) { }
            }
        }
    }

    private static async Task<string?> GitRemoteAsync(string? workingDirectory,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var command = new Process { StartInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,UseShellExecute = false,CreateNoWindow = true,
            RedirectStandardOutput = true,RedirectStandardError = true,ArgumentList = { "remote","get-url","origin" }
        } };
        foreach (var key in command.StartInfo.Environment.Keys.Where(key => key.StartsWith("GIT_",StringComparison.OrdinalIgnoreCase)).ToArray())
            command.StartInfo.Environment.Remove(key);
        try
        {
            command.Start();
            var output = command.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = command.StandardError.ReadToEndAsync(timeout.Token);
            await command.WaitForExitAsync(timeout.Token);
            await error;
            return command.ExitCode == 0 ? (await output).Trim() : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { try { if (!command.HasExited) command.Kill(); } catch (InvalidOperationException) { } return null; }
    }
}
