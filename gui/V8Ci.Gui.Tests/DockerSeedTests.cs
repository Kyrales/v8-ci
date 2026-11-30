using System.IO;
using System.Diagnostics;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class DockerSeedTests
{
    [Fact]
    public async Task CancelDumpDoesNotApplyOrDeleteSourceAndRecoveryKeepsLiveLease()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-designer-cancel-").FullName;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        Task<PreparedSeed>? task = null;
        try
        {
            var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
            var file = Path.Combine(source, "1Cv8.1CD"); await File.WriteAllTextAsync(file, "wait");
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, new Dictionary<string, string>(), [], sensitiveValues: []);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var preparation = new SeedPreparation(registry, line => { if (line.Text == "designer-ready") started.TrySetResult(); }, (_, _) => executable);
            task = preparation.PrepareAsync(owner, new DockerBuildSettings { SeedMode = "server", SeedPath = source, OnecVersion = "8.3.27.1859" }, context, cancellation.Token);
            // Surface early preparation failures instead of waiting for a signal that cannot arrive.
            await Task.WhenAny(started.Task, task).WaitAsync(TimeSpan.FromSeconds(30));
            if (task.IsCompleted) await task;
            Assert.True(started.Task.IsCompletedSuccessfully);
            using (var reopened = new OperationRegistry(Path.Combine(root, "operations")))
            {
                var observed = Assert.Single(await new OperationRecovery(reopened).ReconcileAsync(CancellationToken.None));
                Assert.Equal(OperationState.Running, observed.State);
                Assert.Contains(Path.GetFullPath(file), reopened.GetLockedPaths());
                Assert.False(reopened.CanUseProject(owner.Project));
            }
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal("wait", await File.ReadAllTextAsync(file));
            Assert.False(File.Exists(Path.Combine(context, "payload", "base.dt")));
            Assert.False(File.Exists(Path.Combine(context, "source", "1Cv8.1CD")));
            Assert.Empty(registry.Active);
        }
        finally
        {
            cancellation.Cancel();
            if (task is not null)
                try { await task; } catch (OperationCanceledException) { }
            Directory.Delete(root, true);
        }
    }
    [Theory]
    [InlineData("wait")]
    [InlineData("wait-before-ready")]
    public async Task DumpTimeoutDoesNotApplyOrDeleteSourceAndReleasesLease(string mode)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-designer-timeout-").FullName;
        try
        {
            var source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
            var file = Path.Combine(source, "1Cv8.1CD"); await File.WriteAllTextAsync(file, mode);
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, new Dictionary<string, string>(), [], sensitiveValues: []);
            var preparation = new SeedPreparation(registry, designerLocator: (_, _) => executable, timeout: TimeSpan.FromSeconds(2));
            // The deadline includes process startup: readiness is not a prerequisite for timeout.
            await Assert.ThrowsAsync<TimeoutException>(() => preparation.PrepareAsync(owner,
                new DockerBuildSettings { SeedMode = "server", SeedPath = source, OnecVersion = "8.3.27.1859" }, context, CancellationToken.None));
            Assert.Equal(mode, await File.ReadAllTextAsync(file));
            Assert.False(File.Exists(Path.Combine(context, "payload", "base.dt")));
            Assert.False(File.Exists(Path.Combine(context, "source", "1Cv8.1CD")));
            Assert.False(File.Exists(Path.Combine(context, "designer.log")));
            Assert.Empty(registry.Active);
            Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("success")]
    [InlineData("fail")]
    [InlineData("empty")]
    public async Task ServerSeedUsesIsolatedCopyAndRedactsDesignerLog(string mode)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-designer-").FullName;
        try
        {
            var source = Path.Combine(root, "Исходная база"); Directory.CreateDirectory(source);
            var file = Path.Combine(source, "1Cv8.1CD"); await File.WriteAllTextAsync(file, mode);
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, new Dictionary<string, string>(), [], sensitiveValues: []);
            var lines = new List<string>();
            var preparation = new SeedPreparation(registry, line => lines.Add(line.Text), (_, _) => executable);
            var settings = new DockerBuildSettings { SeedPath = source, SeedMode = "server", OnecVersion = "8.3.27.1859", BuildParameters = new Dictionary<string, string> { ["ServerUser1C"] = "Admin", ["ServerPassword1C"] = "пароль $secret & canary" } };
            if (mode == "success")
            {
                var result = await preparation.PrepareAsync(owner, settings, context, CancellationToken.None);
                Assert.Equal("fixture-dt", await File.ReadAllTextAsync(result.PayloadPath));
                Assert.Equal(OperationState.Succeeded, Assert.Single(registry.Records).State);
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => preparation.PrepareAsync(owner, settings, context, CancellationToken.None));
                Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
            }
            Assert.Equal(mode, await File.ReadAllTextAsync(file));
            Assert.All(lines, line => Assert.DoesNotContain("пароль $secret & canary", line));
            Assert.Contains(lines, line => line.Contains("[скрыто]"));
            Assert.False(File.Exists(Path.Combine(context, "designer.log")));
            Assert.False(File.Exists(Path.Combine(context, "source", "1Cv8.1CD")));
            Assert.DoesNotContain("пароль $secret & canary", await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(root, "operations"), "*.json").Single()));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task FileSeedCopiedWithoutSourceChanges()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-seed-copy-").FullName;
        try
        {
            var source = Path.Combine(root, "Исходная база"); Directory.CreateDirectory(source);
            var file = Path.Combine(source, "1Cv8.1CD"); await File.WriteAllBytesAsync(file, [1, 2, 3, 4]);
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, Environment.ProcessPath!, [], root, new Dictionary<string, string>(), [], sensitiveValues: []);
            var prepared = await new SeedPreparation(registry).PrepareAsync(owner, new DockerBuildSettings { SeedPath = source, SeedMode = "file" }, context, CancellationToken.None);
            Assert.NotEqual(file, prepared.PayloadPath);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(prepared.PayloadPath));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(file));
            Assert.True(prepared.SourceHashes.ContainsKey(file));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(prepared.PayloadPath)!));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DesignerMissingOrVersionMismatch()
    {
        Assert.Throws<IOException>(() => SeedPreparation.FindDesigner("8.3.27.1859", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe")));
        var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
        var root = Directory.CreateTempSubdirectory("v8-ci-designer-version-").FullName;
        try
        {
            var otherVersion = Path.Combine(root, "1cv8.exe"); File.Copy(executable, otherVersion);
            Assert.Throws<IOException>(() => SeedPreparation.FindDesigner("8.3.27.1859", otherVersion));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task SeedProcessCancellationStopsOwnProcessInsteadOfSendingCliJson()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-seed-cancel-").FullName;
        CliInvocation? child = null;
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            // Appended enum value: persisted numeric values for existing operations must not change.
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), (OperationKind)8,
                executable, ["plan"], root, new Dictionary<string, string> { ["V8CI_TEST_PLAN_WAIT"] = Path.Combine(root, "started") }, [],
                sensitiveValues: [], cancelProcessTree: true);
            child = await new CliClient().StartAsync(snapshot, CancellationToken.None);
            Assert.True(child.CanCancel);
            await child.SendCancelAsync();
            Assert.NotEqual(0, await child.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(child.DockerOutcomeUncertain);
        }
        finally
        {
            if (child is not null && !child.Completion.IsCompleted)
            {
                using var process = Process.GetProcessById(child.Identity.ProcessId);
                process.Kill(entireProcessTree: true); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Directory.Delete(root, true);
        }
    }
}
