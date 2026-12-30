using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal static class ServerInstallationDiscovery
{
    internal sealed record InstallationPaths(string BinaryPath, string StateRoot, string PolicyPath);
    internal sealed record DiscoveryResult(InstallationPaths? Current, InstallationPaths[] Alternatives, string[] Issues)
    {
        internal string[] Notices { get; init; } = [];
    }

    private sealed record Candidate(string BinaryPath, string PolicyPath, string? Policy);
    private sealed record Report(Candidate[]? Candidates, string[]? Issues, string[]? IncompleteBinaries);

    internal static async Task<DiscoveryResult> DiscoverAsync(ServerProfile profile, IServerSsh ssh, CancellationToken ct)
    {
        try
        {
            var current = new InstallationPaths(CheckPath(profile.BinaryPath), CheckPath(profile.StateRoot),
                CheckPath(profile.PolicyPath));
            var request = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                new { current.BinaryPath, current.PolicyPath }));
            var script = DockerRecipeTemplate.Render("server-installation-discovery.py", new Dictionary<string, string>(), false);
            var result = await ssh.RunAsync("python3 - " + ServerSsh.Quote(request), ct, script, TimeSpan.FromSeconds(60));
            if (result.ExitCode != 0)
                return Unavailable();
            var report = JsonSerializer.Deserialize<Report>(result.Output);
            if (report?.Candidates is null || report.Issues is null)
                return Unavailable();

            var found = new HashSet<InstallationPaths>();
            var issues = report.Issues.ToList();
            foreach (var candidate in report.Candidates)
            {
                try
                {
                    var roots = ServerProjectFilesTimers.PolicyRoots(candidate.Policy, strict: true);
                    if (roots.Length != 1)
                    {
                        issues.Add("У политики нет единственного подтверждённого каталога данных.");
                        continue;
                    }
                    found.Add(new(CheckPath(candidate.BinaryPath), CheckPath(roots[0]), CheckPath(candidate.PolicyPath)));
                }
                catch (Exception error) when (error is InvalidDataException or ArgumentException)
                {
                    issues.Add("Один из наборов путей установки не прошёл проверку.");
                }
            }

            return new(found.Contains(current) ? current : null, found.Where(item => item != current)
                .OrderBy(item => item.BinaryPath, StringComparer.Ordinal)
                .ThenBy(item => item.PolicyPath, StringComparer.Ordinal).ToArray(),
                issues.Distinct(StringComparer.Ordinal).ToArray())
            {
                Notices = (report.IncompleteBinaries ?? []).Select(path =>
                    $"Найден бинарник v8-ci {CheckPath(path)}, но файл политики отсутствует.").ToArray()
            };
        }
        catch (Exception error) when (error is IOException or TimeoutException or JsonException or ArgumentException)
        {
            return Unavailable();
        }
    }

    private static DiscoveryResult Unavailable() =>
        new(null, [], ["Сервер не вернул полный результат поиска установки."]);

    private static string CheckPath(string path)
    {
        var normalized = ServerSsh.ValidateAbsolutePath(path).TrimEnd('/');
        return normalized.Length > 0 ? normalized : throw new ArgumentException("Ожидался путь внутри файловой системы.");
    }
}
