using System.IO;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class OperationLifecycleTests
{
    [Fact]
    public void CompatibleRunsShareReadLeasesButServerBasesAndMaintenanceStayExclusive()
    {
        WithRegistry((registry, root) =>
        {
            var original = Snapshot(root, "first"); var config = original.LockedPaths[0]; File.WriteAllText(config, "version: 2");
            OperationSnapshot Create(OperationKind kind, string[] keys) => new(Guid.NewGuid(), original.Project, kind, original.Executable,
                ["--config", config, "run", "ci"], original.WorkingDirectory, original.Environment, original.LockedPaths, [], resourceKeys: keys.Append("run-isolation|v1").ToArray());
            var first = Create(OperationKind.Run, ["docker-tag|endpoint|image:latest", "server-db|base"]); registry.Reserve(first);
            var second = Create(OperationKind.Run, ["docker-tag|endpoint|image:latest", "server-db|other"]); registry.Reserve(second);
            Assert.Equal(2, registry.Active.Count);
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Create(OperationKind.Run, ["server-db|base"])));
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Create(OperationKind.Clean, [])));
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Create(OperationKind.DockerBuild, ["docker-tag|endpoint|image:latest"])));
            Assert.Throws<IOException>(() => File.WriteAllText(config, "changed"));
        });
    }

    [Fact]
    public async Task CancelledDockerClientKeepsDaemonOutcomeUnknownUntilChecked()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            var original = Snapshot(root, "first");
            var snapshot = new OperationSnapshot(original.Id, original.Project, OperationKind.DockerBuild,
                Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), ["--wait-control"], original.WorkingDirectory,
                new Dictionary<string, string>(), [], [], resourceKeys: ["docker-tag|endpoint|image:latest"]);
            registry.Reserve(snapshot);
            var child = await new CliClient().StartAsync(snapshot, CancellationToken.None);
            registry.AttachProcess(snapshot.Id, child.Identity);
            await child.SendCancelAsync();
            var exit = await child.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(child.DockerOutcomeUncertain);
            registry.Release(snapshot.Id, exit);
            var recovered = Assert.Single(await new OperationRecovery(registry).ReconcileAsync(CancellationToken.None));
            Assert.Equal(OperationState.Unknown, recovered.State);
            Assert.False(registry.CanUseProject(snapshot.Project));
            registry.Detach(snapshot.Id);
            Assert.Empty(registry.Active);
        });
    }

    [Fact]
    public async Task KilledWpfOwnerCanRecoverLiveChildAfterRestart()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            var project = Snapshot(root, "first").Project;
            await File.WriteAllTextAsync(Path.Combine(project.RepositoryPath, "v8ci.yaml"), "version: 2\ninfobase: {type: file}\npipelines: {ci: [v8.prepare]}\n");
            var marker = Path.Combine(root, "owner-ready.json");
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "--owner-gui", Path.Combine(root, "operations"), project.RepositoryPath, marker }) start.ArgumentList.Add(argument);
            using var owner = Process.Start(start)!;
            var ownerError = owner.StandardError.ReadToEndAsync(); var ownerOutput = owner.StandardOutput.ReadToEndAsync();
            Process? child = null;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!File.Exists(marker) && !owner.HasExited && DateTime.UtcNow < deadline) await Task.Delay(25);
                Assert.True(File.Exists(marker), $"Owner fixture did not initialize; exited={owner.HasExited}" +
                    (owner.HasExited ? "\n" + await ownerError + "\n" + await ownerOutput : ""));
                using var payload = JsonDocument.Parse(await File.ReadAllTextAsync(marker));
                var identity = payload.RootElement.GetProperty("identity").Deserialize<CliProcessIdentity>()!;
                child = Process.GetProcessById(identity.ProcessId);
                Assert.Equal(identity.CreationTime, new DateTimeOffset(child.StartTime.ToUniversalTime()));
                owner.Kill(); await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var recovered = Assert.Single(await new OperationRecovery(registry).ReconcileAsync(CancellationToken.None));
                Assert.Equal(OperationState.Running, recovered.State);
                Assert.Equal(identity.ProcessId, recovered.ProcessId);
                Assert.Equal(payload.RootElement.GetProperty("runRoot").GetString(), recovered.RunRoot);
                Assert.False(child.HasExited);
                Assert.False(registry.CanUseProject(project));
                Assert.Contains(Path.Combine(project.RepositoryPath, "v8ci.yaml"), registry.GetLockedPaths());
            }
            finally
            {
                if (!owner.HasExited) { owner.Kill(entireProcessTree: child is null); await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                if (child is not null) { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } child.Dispose(); }
            }
        });
    }

    [Fact]
    public async Task CancelTargetsSelectedInvocationAndOtherProjectKeepsRunning()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            var first = await StartChildAsync(registry, root, "first");
            var second = await StartChildAsync(registry, root, "second");
            try
            {
                Assert.Equal(2, registry.Active.Count);
                await first.SendCancelAsync();
                Assert.Equal(130, await first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.False(second.Completion.IsCompleted);
                var restored = await new OperationRecovery(new OperationRegistry(Path.Combine(root, "operations"))).ReconcileAsync(CancellationToken.None);
                Assert.Equal(OperationState.Running, restored.Single(record => record.ProcessId == second.Identity.ProcessId).State);
            }
            finally
            {
                await first.SendCancelAsync(); await second.SendCancelAsync();
                await Task.WhenAll(first.Completion, second.Completion).WaitAsync(TimeSpan.FromSeconds(10));
            }
        });
    }

    [Fact]
    public async Task ActualPidWithWrongCreationTimeCannotBeRecoveredAsOwned()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            using var process = Process.GetCurrentProcess();
            var executable = process.MainModule!.FileName!;
            using var file = File.OpenRead(executable);
            var record = registry.Reserve(Snapshot(root, "first"));
            var mismatched = record with { ProcessId = process.Id, ProcessCreationTime = new DateTimeOffset(process.StartTime.ToUniversalTime()).AddSeconds(-1), Executable = executable, ExecutableIdentity = Convert.ToHexString(SHA256.HashData(file)) };
            Assert.Equal(ProcessObservation.Unknown, await OperationRecovery.InspectAsync(mismatched));
        });
    }

    [Fact]
    public void ReservationPreventsConfigurationReplacementUntilReleased()
    {
        WithRegistry((registry, root) =>
        {
            var snapshot = Snapshot(root, "first"); var path = snapshot.LockedPaths.Single();
            File.WriteAllText(path, "original");
            registry.Reserve(snapshot);
            Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
            var replacement = Path.Combine(root, "replacement"); File.WriteAllText(replacement, "replacement");
            Assert.True(Record.Exception(() => File.Move(replacement, path, true)) is IOException or UnauthorizedAccessException);
            registry.Release(snapshot.Id);
            File.Move(replacement, path, true);
            Assert.Equal("replacement", File.ReadAllText(path));
        });
    }

    [Fact]
    public void DifferentProjectsRunTogether()
    {
        WithRegistry((registry, root) =>
        {
            var first = registry.Reserve(Snapshot(root, "first"));
            var second = registry.Reserve(Snapshot(root, "second"));
            Assert.Equal(2, registry.Active.Count);
            registry.Release(first.Id); registry.Release(second.Id);
            Assert.Empty(registry.Active);
        });
    }

    [Theory]
    [InlineData("alpine:3.22", "docker.io/library/alpine:3.22")]
    [InlineData("alpine", "index.docker.io/library/alpine:latest")]
    [InlineData("team/image", "docker.io/team/image:latest")]
    public void DockerAliasesShareReservationAcrossPullAndCi(string first, string second)
    {
        WithRegistry((registry, root) =>
        {
            OperationSnapshot Build(string project, OperationKind kind, string reference)
            {
                var original = Snapshot(root, project);
                return new(original.Id, original.Project, kind, original.Executable, [], original.WorkingDirectory,
                    new Dictionary<string, string>(), [], [], resourceKeys: ["docker-tag|endpoint|" + reference]);
            }
            registry.Reserve(Build("first", OperationKind.DockerPull, first));
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Build("second", OperationKind.Run, second)));
            Assert.Single(registry.Active);
        });
    }

    [Fact]
    public void ResourceReservationsSerializeSameDockerTagOnSameEndpoint()
    {
        WithRegistry((registry, root) =>
        {
            OperationSnapshot Build(string name, string key)
            {
                var original = Snapshot(root, name);
                return new(original.Id, original.Project, OperationKind.DockerBuild, original.Executable, [], original.WorkingDirectory,
                    new Dictionary<string, string>(), [], [], resourceKeys: [key]);
            }
            registry.Reserve(Build("first", "docker-tag|endpoint1|image:latest"));
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Build("second", "docker-tag|endpoint1|image:latest")));
            registry.Reserve(Build("second", "docker-tag|endpoint2|image:latest"));
            Assert.Equal(2, registry.Active.Count);
        });
    }

    [Fact]
    public void CorruptJournalDoesNotDiscardKnownReservations()
    {
        WithRegistry((registry, root) =>
        {
            var record = registry.Reserve(Snapshot(root, "first"));
            File.WriteAllText(Path.Combine(root, "operations", record.Id + ".json"), "{");
            Assert.Throws<IOException>(() => registry.Refresh());
            Assert.NotNull(registry.Diagnostic);
            Assert.Single(registry.Active);
            Assert.Throws<IOException>(() => registry.Reserve(Snapshot(root, "second")));
        });
    }

    [Fact]
    public void AliasesAndSharedFilesAreLockedAcrossRegistryInstances()
    {
        WithRegistry((registry, root) =>
        {
            var first = Snapshot(root, "first");
            registry.Reserve(first);
            var other = new OperationRegistry(Path.Combine(root, "operations"));
            Assert.Throws<ResourceBusyException>(() => other.Reserve(Snapshot(root, "FIRST")));
            var second = Snapshot(root, "second", first.LockedPaths);
            Assert.Throws<ResourceBusyException>(() => other.Reserve(second));
            Assert.Contains(first.LockedPaths.Single(), other.GetLockedPaths());
        });
    }

    [Fact]
    public async Task ReusedPidIsUnknownAndBlocksSaveAndRun()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            var snapshot = Snapshot(root, "first");
            var record = registry.Reserve(snapshot);
            registry.AttachProcess(record.Id, new(12345, DateTimeOffset.UtcNow, snapshot.Executable, new string('A', 64)));
            var recovery = new OperationRecovery(registry, _ => Task.FromResult(ProcessObservation.Unknown));
            var restored = Assert.Single(await recovery.ReconcileAsync(CancellationToken.None));
            Assert.Equal(OperationState.Unknown, restored.State);
            Assert.False(registry.CanUseProject(snapshot.Project));
            Assert.Contains(snapshot.LockedPaths.Single(), registry.GetLockedPaths());
            Assert.Throws<ResourceBusyException>(() => registry.Reserve(Snapshot(root, "first")));
            registry.Detach(record.Id);
            Assert.True(registry.CanUseProject(snapshot.Project));
            Assert.Empty(registry.GetLockedPaths());
        });
    }

    [Fact]
    public async Task ConfirmedExitReleasesLocksWithoutInventingSuccessfulCleanup()
    {
        await WithRegistryAsync(async (registry, root) =>
        {
            var record = registry.Reserve(Snapshot(root, "first"));
            var recovered = Assert.Single(await new OperationRecovery(registry, _ => Task.FromResult(ProcessObservation.Exited)).ReconcileAsync(CancellationToken.None));
            Assert.Equal(OperationState.Interrupted, recovered.State);
            Assert.Empty(registry.GetLockedPaths());
            Assert.Null(recovered.RunId);
        });
    }

    [Fact]
    public void DurableReservationContainsNoEnvironmentSecretsOrRawArguments()
    {
        WithRegistry((registry, root) =>
        {
            registry.Reserve(Snapshot(root, "first"));
            var text = File.ReadAllText(Directory.GetFiles(Path.Combine(root, "operations"), "*.json").Single());
            Assert.DoesNotContain("private-canary", text);
            using var json = JsonDocument.Parse(text);
            Assert.False(json.RootElement.TryGetProperty("Environment", out _));
            Assert.Equal(0, json.RootElement.GetProperty("Arguments").GetArrayLength());
            Assert.Equal("private-canary", Assert.Single(registry.ReadSensitiveValues(registry.Active.Single().Id)));
            var encrypted = File.ReadAllBytes(Directory.GetFiles(Path.Combine(root, "operations"), "*.secrets").Single());
            Assert.DoesNotContain("private-canary", System.Text.Encoding.UTF8.GetString(encrypted));
        });
    }
    private static async Task<CliInvocation> StartChildAsync(OperationRegistry registry, string root, string name)
    {
        var original = Snapshot(root, name);
        var snapshot = new OperationSnapshot(original.Id, original.Project, OperationKind.Run,
            Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), ["run", "ci", "--wait-control"], original.WorkingDirectory,
            new Dictionary<string, string>(), original.LockedPaths, []);
        registry.Reserve(snapshot);
        var child = await new CliClient().StartAsync(snapshot, CancellationToken.None);
        registry.AttachProcess(snapshot.Id, child.Identity);
        return child;
    }

    private static OperationSnapshot Snapshot(string root, string name, IReadOnlyList<string>? locked = null)
    {
        var repository = Path.Combine(root, name); Directory.CreateDirectory(repository);
        return new(Guid.NewGuid(), ProjectCatalog.Resolve(repository), OperationKind.Run, Path.Combine(root, "v8-ci.exe"),
            ["run", "private-canary"], repository, new Dictionary<string, string> { ["PASSWORD"] = "private-canary" },
            locked ?? [Path.Combine(repository, "v8ci.yaml")], ["private-canary"]);
    }
    private static void WithRegistry(Action<OperationRegistry, string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-operations-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try { using var registry = new OperationRegistry(Path.Combine(root, "operations")); action(registry, root); }
        finally { Directory.Delete(root, true); }
    }
    private static async Task WithRegistryAsync(Func<OperationRegistry, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-operations-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        Exception? failure = null;
        try { using var registry = new OperationRegistry(Path.Combine(root, "operations")); await action(registry, root); }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { await DeleteExitedFixtureAsync(root); }
            catch (IOException) when (failure is not null) { /* Preserve the original failure and its fixture for diagnosis. */ }
            catch (IOException error) { throw new IOException($"Fixture cleanup failed; retained root: {root}", error); }
        }
    }
    private static async Task DeleteExitedFixtureAsync(string root)
    {
        // The killed WPF process can leave a briefly busy file after its exit has been observed.
        // Retry only sharing/lock violations, never access-denied or a test assertion.
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(root, true); return; }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && attempt < 8)
            { await Task.Delay(20 << attempt); }
        }
    }
}
