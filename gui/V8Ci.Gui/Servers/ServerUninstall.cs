using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal sealed class ServerUninstall(ServerProfile profile, IServerSsh ssh)
{
    internal const string ScannerEvidencePrefix = "scanner:";
    internal sealed record UninstallReport(string[] Removed, Resource[] Preserved, bool Verified, string[] Issues);

    internal async Task<UninstallPlan> PreviewAsync(CancellationToken ct) =>
        Build(await new ServerUninstallInventory(profile, ssh).ReadAsync(ct));

    internal async Task<UninstallReport> ExecuteAsync(UninstallPlan approved, CancellationToken ct)
    {
        if (approved.Blockers.Length != 0 || approved.Remove.Length != 1)
            throw new InvalidOperationException("Нет однозначно подтверждённого списка удаления.");

        var scanner = approved.Remove[0];
        if (scanner.Kind != "image" || !scanner.Evidence.StartsWith(ScannerEvidencePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Для этого ресурса безопасное удаление ещё не поддерживается.");

        var current = await PreviewAsync(ct);
        if (!string.Equals(current.Fingerprint, approved.Fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Состав ресурсов изменился. Проверьте обновлённый список.");

        var request = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Mode = "remove-scanner", RequireLocal = true, Config = profile.DockerConfigPath,
            approved.Source.EngineId, ScannerId = scanner.Id,
            ScannerTags = JsonSerializer.Deserialize<string[]>(scanner.Evidence[ScannerEvidencePrefix.Length..])
        }));
        var script = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        var result = await ssh.RunAsync("python3 - " + ServerSsh.Quote(request), ct, script, TimeSpan.FromMinutes(2));
        if (result.ExitCode != 0)
            throw new IOException("Сервер отклонил удаление или не подтвердил его. Проверьте ресурсы заново.");

        using var report = JsonDocument.Parse(result.Output);
        if (!report.RootElement.TryGetProperty("Removed", out var removed) || removed.GetString() != scanner.Id
            || !report.RootElement.TryGetProperty("EngineId", out var engine) || engine.GetString() != approved.Source.EngineId)
            throw new IOException("Сервер не подтвердил удаление выбранного образа.");

        var after = await new ServerUninstallInventory(profile, ssh).ReadAsync(ct);
        var verified = ServerUninstallVerification.Verify(approved, after);
        return new([scanner.Id], Build(after).Keep.Concat(verified.Remaining)
            .DistinctBy(item => (item.Kind, item.Id)).ToArray(), verified.Complete, Build(after).Blockers);
    }
}
