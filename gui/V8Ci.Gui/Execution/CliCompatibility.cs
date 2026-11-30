using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Execution;

public sealed record CliCompatibilityResult(bool CanRun, string? Version, string? ExecutableHash, IReadOnlyList<string> Diagnostics);

public sealed class CliCompatibility
{
    private static readonly IReadOnlyDictionary<string, string[]> required = new Dictionary<string, string[]>
    {
        [""] = ["config", "policy", "gui-events", "gui-control"],
        ["validate"] = ["profile", "pipeline", "staged", "through", "context", "ci-context", "handoff-in", "handoff-out", "docker-context", "expected-docker-endpoint", "expected-docker-image-id"],
        ["plan"] = ["profile"],
        ["run"] = ["profile", "keep-failed-infobase", "through", "context", "ci-context", "handoff-out", "docker-context", "expected-docker-endpoint", "expected-docker-image-id"],
        ["continue"] = ["through", "context", "ci-context", "handoff", "handoff-out", "docker-context", "expected-docker-endpoint", "expected-docker-image-id"],
        ["cleanup"] = ["run-id", "root-id", "docker-context", "expected-docker-endpoint"],
        ["clean"] = ["json", "older-than", "root-id", "dry-run"]
    };

    public async Task<CliCompatibilityResult> CheckAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        string? version = null, hash = null;
        try
        {
            var versionProbe = await ProbeAsync(snapshot, ["--version"], ct).ConfigureAwait(false);
            hash = versionProbe.Hash;
            var match = Regex.Match(versionProbe.Text.Trim(), @"\Av8-ci (0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?<preview>-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant);
            if (!match.Success) return new(false, null, hash, ["CLI вернул неизвестный формат версии."]);
            version = match.Value[6..];
            if (!System.Version.TryParse(string.Join('.', match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value), out var parsed) ||
                parsed < new Version(0, 1, 14) || parsed == new Version(0, 1, 14) && match.Groups["preview"].Success)
                return new(false, version, hash, ["Нужен v8-ci версии 0.1.14 или новее."]);
            foreach (var command in required)
            {
                var help = await ProbeAsync(snapshot, command.Key.Length == 0 ? ["--help"] : [command.Key, "--help"], ct).ConfigureAwait(false);
                if (help.Hash != hash) return new(false, version, hash, ["CLI изменился во время проверки. Повторите проверку."]);
                var flags = Regex.Matches(help.Text, @"(?m)^\s+(?:-[A-Za-z],\s+)?--([a-z][a-z-]*)(?=\s|=|$)", RegexOptions.CultureInvariant)
                    .Select(item => item.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
                string[] scannerFlags = snapshot.SonarScannerImageReference is not null && command.Key is "run" or "validate"
                    ? ["sonar-docker-context", "expected-sonar-docker-endpoint", "expected-sonar-docker-image-id"] : [];
                var overrideFlags=command.Key.Length==0&&snapshot.Arguments.Contains("--execution-image")?new[]{"execution-image"}:Array.Empty<string>();
                var missing = command.Value.Concat(scannerFlags).Concat(overrideFlags).Where(flag => !flags.Contains(flag)).ToArray();
                var selectedFlags = snapshot.Arguments.Where(flag => flag is "--only-stage" or "--catalog-only").Select(flag => flag[2..]).Distinct();
                if (command.Key == "plan" && selectedFlags.Any(flag => !flags.Contains(flag)))
                    return new(false, version, hash, ["Для выбора этапов обновите v8-ci до версии 0.1.18 или новее."]);
                if (missing.Length != 0) return new(false, version, hash,
                    [$"CLI не поддерживает параметры {command.Key}: " + string.Join(", ", missing.Select(flag => "--" + flag))]);
            }
            return new(true, version, hash, []);
        }
        catch (TimeoutException)
        { return new(false, version, hash, ["CLI не ответил на проверку за 15 секунд. Повторите проверку после снижения нагрузки на компьютер."]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new(false, version, hash, ["Не удалось проверить CLI. Проверьте путь к приложению и повторите проверку."]); }
    }

    private static async Task<(string Text, string Hash)> ProbeAsync(OperationSnapshot snapshot, IReadOnlyList<string> args, CancellationToken ct)
    {
        var probe = new OperationSnapshot(Guid.NewGuid(), snapshot.Project, OperationKind.Plan, snapshot.Executable,
            args, snapshot.WorkingDirectory, snapshot.Environment, [], sensitiveValues: []);
        var invocation = await new CliClient().StartAsync(probe, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Cold process startup on a busy Windows host can exceed five seconds.
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var text = new StringBuilder(); var oversized = false;
        try
        {
            await foreach (var line in invocation.Output.ReadAllAsync(deadline.Token).ConfigureAwait(false))
                if (line.Stream == CliOutputStream.StandardOutput)
                {
                    if (text.Length + line.Text.Length > 128 * 1024) oversized = true;
                    else text.AppendLine(line.Text);
                }
            var exit = await invocation.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (exit != 0 || oversized || invocation.DroppedOutputLines != 0) throw new IOException("Проверка CLI не завершилась корректно.");
            return (text.ToString(), invocation.Identity.ExecutableHash);
        }
        catch (OperationCanceledException)
        {
            await invocation.StopProbeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Истекло время проверки CLI.");
        }
    }
}
