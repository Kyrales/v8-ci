using System.Collections;
using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerProfileConcurrencyTests
{
    [Fact]
    public void StaleCardCannotEraseActiveLocalDelivery()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(root);
            store.Save([new(){Host="example.test"}]);
            var key=new LocalProjectKey("project",Path.Combine(root,"v8ci.yaml"));
            var stale=store.Load(key).Single();
            var checkpoint=new LocalServerImageCheckpoint(Guid.NewGuid(),key,stale.Host,stale.Port,stale.Username,
                stale.HostKeyFingerprint,stale.DockerConfigPath,null,null,"prepare");
            store.UpdateConnected(stale,key,current=>current with{LocalImageDelivery=checkpoint});
            Assert.Throws<IOException>(()=>store.SaveOne(stale with{PolicyPath="/different/policy.yaml"}));
            Assert.Equal(checkpoint.DeliveryId,store.Load(key).Single().LocalImageDelivery!.DeliveryId);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void LegacyRecoveryPreservesLatestBindingsAndGlobalSettings()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new ServerProfileStore(root);
            var original = new ServerProfile { Host = "example.test", Username = "root", Name = "old name",
                WorkingImage = "legacy:before", PendingMaintenance = new("owner", 1, false, "/lock"), ImageOperationId = Guid.NewGuid() };
            store.Save([original]);
            var scoped = Assert.Single(store.Load(new("a", Path.Combine(root, "a.yaml"))));
            store.Save([scoped with { Name = "latest name", WorkingImage = "a:latest", DirectImages = new() { ["a"] = new("a:direct", "sha256:a") } }]);
            store.UpdateLegacyRecovery(original, original with { WorkingImage = "legacy:after", PendingMaintenance = null, ImageOperationId = null });
            var saved = Assert.Single(store.Load());
            Assert.Equal("latest name", saved.Name);
            Assert.Equal("legacy:after", saved.WorkingImage);
            Assert.Null(saved.PendingMaintenance);
            Assert.Null(saved.ImageOperationId);
            Assert.Single(saved.ProjectBindings);
            Assert.Equal("a:direct", saved.DirectImages["a"].Reference);
            Assert.Equal("a:latest", Assert.Single(store.Load(new("a", Path.Combine(root, "a.yaml")))).WorkingImage);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LateLegacyRecoveryCannotOverwriteNewJournalOrChangedConnection()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new ServerProfileStore(root);
            var original = new ServerProfile { Host = "example.test", Username = "root", WorkingImage = "legacy:original",
                PendingMaintenance = new("owner", 1, false, "/lock"), ImageOperationId = Guid.NewGuid() };
            foreach (var next in new[]
            {
                original with { PendingMaintenance = new("new owner", 2, false, "/new-lock") },
                original with { PendingImageChange = new("old:tag", "old-id", "old-digest", "new:tag", "new-id", "new-digest") },
                original with { ImageOperationId = Guid.NewGuid() }
            })
            {
                store.Save([next]);
                Assert.Throws<IOException>(() => store.UpdateLegacyRecovery(original, original with { PendingMaintenance = null, ImageOperationId = null }));
                var saved = Assert.Single(store.Load());
                Assert.Equal(next.PendingMaintenance, saved.PendingMaintenance);
                Assert.Equal(next.PendingImageChange, saved.PendingImageChange);
                Assert.Equal(next.ImageOperationId, saved.ImageOperationId);
            }
            store.Save([original]);
            Assert.Throws<IOException>(() => store.UpdateLegacyRecovery(original, original with { Host = "other.test", PendingMaintenance = null }));
            Assert.Equal("example.test", Assert.Single(store.Load()).Host);
            store.Save([]);
            Assert.Throws<IOException>(() => store.UpdateLegacyRecovery(original, original));
            Assert.Empty(store.Load());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveHandlesExitedOrBusyWriterWithoutLosingSettings(bool abandoned)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        Process? child = null;
        try
        {
            var store = new ServerProfileStore(root);
            var original = new ServerProfile { Host = "example.test", Username = "root", WorkingImage = "legacy:original" };
            store.Save([original]);
            child = StartWorker(root, "a");
            await WaitForFile(Path.Combine(root, "a.loaded"));
            File.WriteAllText(Path.Combine(root, "a.go"), "");
            await WaitForFile(Path.Combine(root, "a.merging"));
            if (abandoned)
            {
                child.Kill(true);
                await child.WaitForExitAsync();
                store.Save([original with { WorkingImage = "legacy:recovered" }]);
                Assert.Equal("legacy:recovered", Assert.Single(store.Load()).WorkingImage);
            }
            else
            {
                var error = Assert.Throws<IOException>(() => store.Save([original with { WorkingImage = "must-not-write" }]));
                Assert.Contains(Path.Combine(root, "servers.json"), error.Message);
                Assert.Equal("legacy:original", Assert.Single(store.Load()).WorkingImage);
                // A different store path is independent even while the first writer is blocked.
                var independent = new ServerProfileStore(Path.Combine(root, "other"));
                independent.Save([original]);
                Assert.Equal("legacy:original", Assert.Single(independent.Load()).WorkingImage);
                File.WriteAllText(Path.Combine(root, "a.release"), "");
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(0, child.ExitCode);
                store.Save([original with { WorkingImage = "legacy:retry" }]);
                Assert.Equal("legacy:retry", Assert.Single(store.Load()).WorkingImage);
            }
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(true); child.WaitForExit(); }
                child.Dispose();
            }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RawSaveStillReplacesListAndRemovesBindings()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new ServerProfileStore(root);
            var original = new ServerProfile { Host = "example.test", Username = "root" };
            store.Save([original, original with { Id = Guid.NewGuid() }]);
            var projected = store.Load(new("a", Path.Combine(root, "a.yaml")));
            store.Save(projected.Select(profile => profile with { WorkingImage = "a:original" }).ToArray());
            store.Save([original]);
            Assert.Empty(Assert.Single(store.Load()).ProjectBindings);
            store.Save([]);
            Assert.Empty(store.Load());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ConcurrentProcessesPreserveIndependentRepositoryBindings()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var children = new List<Process>();
        try
        {
            var store = new ServerProfileStore(root);
            store.Save([new ServerProfile { Host = "example.test", Username = "root" }]);
            children.Add(StartWorker(root, "a"));
            await WaitForFile(Path.Combine(root, "a.loaded"));
            children.Add(StartWorker(root, "b"));
            await WaitForFile(Path.Combine(root, "b.loaded"));
            File.WriteAllText(Path.Combine(root, "a.go"), "");
            await WaitForFile(Path.Combine(root, "a.merging"));
            File.WriteAllText(Path.Combine(root, "b.go"), "");
            // Without serialization B can finish from the same latest snapshot while A is paused.
            // With serialization B waits outside the read/merge/replace transaction.
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(root, "b.saved")) && timer.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(20);
            File.WriteAllText(Path.Combine(root, "a.release"), "");
            foreach (var child in children)
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(child.ExitCode == 0, await child.StandardOutput.ReadToEndAsync() + await child.StandardError.ReadToEndAsync());
            }
            Assert.Equal("a:updated", Assert.Single(store.Load(new("a", Path.Combine(root, "a.yaml")))).WorkingImage);
            Assert.Equal("b:updated", Assert.Single(store.Load(new("b", Path.Combine(root, "b.yaml")))).WorkingImage);
        }
        finally
        {
            foreach (var child in children)
            {
                if (!child.HasExited) { child.Kill(true); child.WaitForExit(); }
                child.Dispose();
            }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SaveWorker()
    {
        if (Environment.GetEnvironmentVariable("V8CI_PROFILE_SAVE_WORKER") is not { } root) return;
        var repository = Environment.GetEnvironmentVariable("V8CI_PROFILE_SAVE_REPOSITORY")!;
        var store = new ServerProfileStore(root);
        var profile = Assert.Single(store.Load(new(repository, Path.Combine(root, repository + ".yaml"))));
        File.WriteAllText(Path.Combine(root, repository + ".loaded"), "");
        await WaitForFile(Path.Combine(root, repository + ".go"));
        store.Save(new PausedProfiles(profile with { WorkingImage = repository + ":updated" }, root, repository));
        File.WriteAllText(Path.Combine(root, repository + ".saved"), "");
    }

    private static Process StartWorker(string root, string repository)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(ServerProfileConcurrencyTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=V8Ci.Gui.Tests.ServerProfileConcurrencyTests.SaveWorker");
        start.Environment["V8CI_PROFILE_SAVE_WORKER"] = root;
        start.Environment["V8CI_PROFILE_SAVE_REPOSITORY"] = repository;
        return Process.Start(start)!;
    }

    private static async Task WaitForFile(string path)
    {
        var timer = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Missing worker marker: " + path);
            await Task.Delay(20);
        }
    }

    private sealed class PausedProfiles(ServerProfile profile, string root, string repository) : IReadOnlyList<ServerProfile>
    {
        private int enumerations;
        public int Count => 1;
        public ServerProfile this[int index] => index == 0 ? profile : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<ServerProfile> GetEnumerator()
        {
            // First enumeration validates identities; the second follows Load() inside Save().
            if (++enumerations == 2 && repository == "a")
            {
                File.WriteAllText(Path.Combine(root, "a.merging"), "");
                WaitForFile(Path.Combine(root, "a.release")).GetAwaiter().GetResult();
            }
            yield return profile;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
