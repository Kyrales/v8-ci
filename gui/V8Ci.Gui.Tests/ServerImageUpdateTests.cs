using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ServerImageUpdateTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(7, false)]
    [InlineData(0, true)]
    public async Task OwnedScriptTracksExitAndCancellation(int exitCode, bool cancel)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-server-update-").FullName;
        try
        {
            var script = Path.Combine(root, "update.ps1");
            await File.WriteAllTextAsync(script, $"Write-Output 'ready secret-canary'\n" + (cancel ? "Start-Sleep -Seconds 60\n" : "") + $"exit {exitCode}\n");
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerUpdate,
                executable, ["-NoProfile", "-NonInteractive", "-File", script], root,
                new Dictionary<string, string> { ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) }, [script], ["secret-canary"], cancelProcessTree: true);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new ServerImageUpdateOperation(registry);
            var lines = new List<string>();
            operation.Output += line =>
            {
                lines.Add(line.Text);
                Assert.True(operation.IsBusy);
                Assert.Equal(snapshot.Id, operation.ActiveOperationId);
                Assert.Throws<InvalidOperationException>(() => { _ = operation.ExecuteAsync(snapshot, CancellationToken.None); });
                Assert.False(registry.CanUseProject(snapshot.Project));
                if (cancel && line.Text.StartsWith("ready")) _ = operation.CancelAsync();
            };
            var result = await operation.ExecuteAsync(snapshot, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(!cancel && exitCode == 0, result.Succeeded);
            Assert.Equal(cancel || exitCode != 0, result.Uncertain);
            Assert.False(operation.IsBusy);
            Assert.Null(operation.ActiveOperationId);
            var record = Assert.Single(registry.Records);
            Assert.Equal(cancel || exitCode != 0 ? OperationState.Unknown : OperationState.Succeeded, record.State);
            Assert.Null(record.ProcessId);
            Assert.Contains(lines, line => line.Contains("[скрыто]"));
            Assert.DoesNotContain(lines, line => line.Contains("secret-canary"));
            Assert.Equal(!cancel && exitCode == 0, registry.CanUseProject(snapshot.Project));
            if (cancel || exitCode != 0)
            {
                var recovered = Assert.Single(await new OperationRecovery(registry, _ => Task.FromResult(ProcessObservation.Exited)).ReconcileAsync(CancellationToken.None));
                Assert.Equal(OperationState.Unknown, recovered.State);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedHashOrMissingExecutableNeverLaunches(bool invalidHash)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-server-rejected-").FullName;
        try
        {
            var script = Path.Combine(root, "update.ps1");
            await File.WriteAllTextAsync(script, "throw 'must not execute'");
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerUpdate,
                Path.Combine(root, "missing.exe"), [], root, new Dictionary<string, string>(), [script], [],
                invalidHash ? new Dictionary<string, string?> { [script] = new string('0', 64) } : null);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new ServerImageUpdateOperation(registry);
            var result = await operation.ExecuteAsync(snapshot, CancellationToken.None);
            Assert.False(result.Succeeded);
            Assert.False(result.Uncertain);
            Assert.Null(result.ExitCode);
            Assert.True(registry.CanUseProject(snapshot.Project));
            Assert.False(operation.IsBusy);
            if (invalidHash) Assert.Empty(registry.Records);
            else Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LostOutputDoesNotClaimSuccessfulUpdate()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-server-output-").FullName;
        try
        {
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerUpdate,
                executable, ["-NoProfile", "-NonInteractive", "-Command", "Write-Output ready; exit 0"], root,
                new Dictionary<string, string> { ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows) }, [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new ServerImageUpdateOperation(registry);
            operation.Output += line => { if (line.Text == "ready") throw new IOException("Output transport disconnected"); };
            var result = await operation.ExecuteAsync(snapshot, CancellationToken.None);
            Assert.False(result.Succeeded);
            Assert.True(result.Uncertain);
            var record = Assert.Single(registry.Records);
            Assert.Equal(OperationState.Unknown, record.State);
            Assert.Null(record.ProcessId);
            Assert.False(registry.CanUseProject(snapshot.Project));
        }
        finally { Directory.Delete(root, true); }
    }
}
