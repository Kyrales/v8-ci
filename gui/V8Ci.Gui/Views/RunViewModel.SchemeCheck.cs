using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    internal string SchemeEnvironmentFingerprint => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            Documents = documents.Documents.Where(file => file.IsEnvironment).OrderBy(file => file.Path, StringComparer.Ordinal)
                .Select(file => new { file.Path, file.DraftHash }),
            Inherited = inheritedEnvironment().OrderBy(pair => pair.Key, StringComparer.Ordinal)
        }))));

    internal async Task<SchemePlanCheck> CheckSchemePlanAsync(string draftText, string pipelineName, string? profileName,
        IReadOnlyList<PipelineDraftStep> steps, IReadOnlyDictionary<string, string?> databases)
    {
        var source = documents;
        var environmentSettings = EnvironmentSettings;
        var file = executable;
        if (!File.Exists(file)) return new(false, Failure: "Укажите путь к v8-ci.exe в разделе «Запуск».");
        var arguments = new List<string> { "--config", source.ConfigurationPath };
        if (source.HostPolicy?.EffectivePath is { } policy && File.Exists(policy))
            arguments.AddRange(["--policy", policy]);
        arguments.AddRange(["plan", pipelineName]);
        if (!string.IsNullOrEmpty(profileName)) arguments.AddRange(["--profile", profileName]);
        arguments.Add("--draft-stdin");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        CliInvocation? child = null;
        try
        {
            var environment = await environmentSettings.CreateSnapshotAsync(inheritedEnvironment(), steps.Select(step => step.Kind).Distinct().ToArray());
            var sensitive = SensitiveValuesCollector.Collect(source, environmentSettings, environment);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), source.Project, OperationKind.Plan, file, arguments,
                source.Project.RepositoryPath, environment, [], sensitive);
            child = await new CliClient().StartAsync(snapshot, ct);
            var drain = ReadDiagnosticAsync(child, ct);
            try { await child.WriteInputAsync(draftText, ct); }
            catch (IOException) { /* An older CLI or a configuration error can reject input before reading it. */ }
            var exitCode = await child.Completion.WaitAsync(ct);
            var (diagnostic, hasPlan, parallelLimit, unsupported) = await drain;
            if (exitCode == 0 && hasPlan) return new(true, parallelLimit
                ? new SchemeIssue("На одном из участков схемы этапов больше, чем параллельных задач. Часть этапов будет ждать.", Warning: true)
                : null);
            if (unsupported) return new(false, Failure: "Установленный v8-ci.exe не поддерживает проверку черновика.");
            if (exitCode == 2 && diagnostic is not null) return PipelineSchemeChecks.ReadFailure(diagnostic, pipelineName, steps, databases);
            return new(false, Failure: diagnostic ?? "CLI не вернул план. Проверьте версию v8-ci.exe.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return new(false, Failure: "CLI не завершил проверку за 20 секунд."); }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException)
        { return new(false, Failure: "Не удалось прочитать окружение проекта или запустить CLI."); }
        finally
        {
            if (child is not null && !child.Completion.IsCompleted)
            {
                try { await child.StopProbeAsync(); }
                catch (Exception failure) when (failure is IOException or InvalidOperationException or TimeoutException) { }
            }
        }

        static async Task<(string? Diagnostic, bool HasPlan, bool ParallelLimit, bool Unsupported)> ReadDiagnosticAsync(CliInvocation invocation, CancellationToken ct)
        {
            string? diagnostic = null;
            var hasPlan = false;
            var parallelLimit = false;
            var unsupported = false;
            await foreach (var line in invocation.Output.ReadAllAsync(ct))
            {
                if (line.Stream == CliOutputStream.StandardOutput)
                {
                    var text = line.Text.Trim().TrimEnd(',');
                    if (text == "\"draft_plan_built\": true") hasPlan = true;
                    if (text == "\"parallel_limit_exceeded\": true") parallelLimit = true;
                    continue;
                }
                if (line.Text.StartsWith("v8-ci: ", StringComparison.Ordinal)) diagnostic = line.Text[7..];
                if (line.Text.Contains("unexpected argument '--draft-stdin'", StringComparison.Ordinal)) unsupported = true;
            }
            return (diagnostic, hasPlan, parallelLimit, unsupported);
        }
    }
}
