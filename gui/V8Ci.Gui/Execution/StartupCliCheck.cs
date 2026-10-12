using System.IO;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public sealed class StartupCliCheck
{
    public Task<CliCompatibilityResult> CheckAsync(string applicationDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetFullPath(applicationDirectory);
        var executable = Path.Combine(directory, "v8-ci.exe");
        if (!File.Exists(executable))
            return Task.FromResult(new CliCompatibilityResult(false, null, null,
                ["Не найден v8-ci.exe. Разместите CLI рядом с v8-ci_gui.exe из того же релиза."]));
        // Startup only probes version/help; no project configuration or credentials are needed.
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "PATH" })
            if (Environment.GetEnvironmentVariable(key) is { } value) environment[key] = value;
        var snapshot = new OperationSnapshot(Guid.NewGuid(), new ProjectIdentity("startup", directory),
            OperationKind.Plan, executable, [], directory, environment, []);
        return new CliCompatibility().CheckAsync(snapshot, ct);
    }
}
