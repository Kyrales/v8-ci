using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private Button DockerUpdateButton(ServerProfile profile, IServerSsh transport, CancellationToken ct, bool enabled = true) =>
        Button("Обновить Docker", async () =>
        {
            if (!Confirm($"Обновить Docker на {profile.Name} ({profile.Host}) до последней доступной версии из официального репозитория?\nСлужба Docker может перезапуститься. Обновление доступно, когда контейнеры и сборки остановлены. До завершения обновления не запускайте внешние CI-задачи и контейнеры.",
                "Обновить Docker")) return;
            StatusText.Text = "Проверка сервера и обновление Docker…";
            ServerInspection? updated = null;
            async Task Apply(CancellationToken token) => updated = await new ServerMaintenance(transport,profile.BinaryPath).UpdateDockerAsync(true,token,profile.StateRoot);
            if (profile.CiProvider == "GitLab" && !string.IsNullOrWhiteSpace(profile.ProjectUrl))
                await CoordinateGitLab(profile,transport,Apply,ct);
            else await Apply(ct);
            inspection = updated!;
            await RefreshImageCount(profile,transport,ct);
            ShowCard();
            StatusText.Text = updated!.Message ?? $"Docker обновлён и работает. Версия {updated.DockerVersion}.";
        }, enabled && profile.PendingMaintenance is null && profile.PendingImageChange is null);
}
