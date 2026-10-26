using V8Ci.Gui.Runs;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace V8Ci.Gui.Tests;

public sealed class CleanPreviewTests
{
    [Theory]
    [InlineData("relative")]
    [InlineData("path")]
    public async Task LocalRetainedPreviewDistinguishesFilesAndServerOwnership(string payloadPathKey)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-local-cleanup-info-").FullName;
        try
        {
            var id = Guid.NewGuid(); var run = Directory.CreateDirectory(Path.Combine(root, id.ToString())).FullName;
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), JsonSerializer.Serialize(new {
                lifecycle = new { phase = "terminal", retained = true, exit = "success" },
                database_payloads = new[] { new Dictionary<string, string> { ["kind"] = "prepared-dump", [payloadPathKey] = "prepared/prepared.dt" } },
                server_resources = new { released = false, resources = new[] { new { kind = "server", cluster_id = "cluster", reference = "ci_syntax" } } }
            }));
            var info = await ManagedCleanupInfo.LoadAsync(id, "local", run, CancellationToken.None, localRun: true);
            Assert.True(info.Request.LocalRun); Assert.Null(info.Request.RootId);
            Assert.Contains(info.Resources, item => item.KindLabel == "Освободить серверную базу" && item.Path == "ci_syntax");
            Assert.Contains(info.Resources, item => item.Path == "prepared/prepared.dt");
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task FailedCliReportShowsTheRedactedReason()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-clean-error-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var service = new CleanService(registry);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Clean,
                Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), ["clean", "--dry-run", "--json"], root,
                new Dictionary<string, string> { ["V8CI_TEST_CLEAN_ERROR"] = "fixture failure: private-canary" }, [], ["private-canary"]);
            var failure = await Assert.ThrowsAsync<IOException>(() => service.PreviewAsync(snapshot, CancellationToken.None));
            Assert.Contains("fixture failure", failure.Message); Assert.Contains("[скрыто]", failure.Message);
            Assert.DoesNotContain("private-canary", failure.Message); Assert.False(service.CanDelete);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("C:\\fixture\\build\\v8-ci", "\\\\?\\C:\\fixture\\build\\v8-ci")]
    [InlineData("\\\\server\\share\\v8-ci", "\\\\?\\UNC\\server\\share\\v8-ci")]
    public void WindowsExtendedPathsReferToTheSameRoot(string root, string extendedRoot)
    {
        var id = Guid.NewGuid().ToString();
        var json = JsonSerializer.Serialize(new { protocol = 1, command = "clean", dry_run = true, older_than_seconds = 1,
            complete = true, roots = new[] { new { root_id = "local", path = root, kind = "local" } },
            actions = new[] { new { run_id = id, root_id = "local", path = extendedRoot + "\\" + id, outcome = "would-remove", size_bytes = 1 } },
            counters = new { examined = 1, deleted = 0, skipped = 0, failed = 0, candidate_size_bytes = 1, deleted_size_bytes = 0 }, diagnostics = Array.Empty<object>() });
        var report = CleanPreview.Parse(json);
        Assert.True(report.CanDelete);
        Assert.Equal(root + "\\" + id, Assert.Single(report.Actions).Path);
        Assert.ThrowsAny<Exception>(() => CleanPreview.Parse(json.Replace(extendedRoot.Replace("\\", "\\\\") + "\\\\" + id, extendedRoot.Replace("\\", "\\\\") + "-outside\\\\" + id, StringComparison.Ordinal)));
    }
    internal static string Report(bool complete = true, bool dryRun = true, int deleted = 0, int skipped = 2, int failed = 0) =>
        JsonSerializer.Serialize(new { protocol = 1, command = "clean", dry_run = dryRun, older_than_seconds = 86400, complete,
            roots = new[] { new { root_id = "local", path = "C:/fixture/build/v8-ci", kind = "local" } },
            actions = Enumerable.Range(0, dryRun ? 1 : deleted).Select(index => new { run_id = $"00000000-0000-0000-0000-{index + 1:D12}", root_id = "local",
                path = $"C:/fixture/build/v8-ci/00000000-0000-0000-0000-{index + 1:D12}", outcome = dryRun ? "would-remove" : "removed", size_bytes = 1024 }),
            counters = new { examined = skipped + failed + (dryRun ? 1 : deleted), deleted, skipped, failed,
                candidate_size_bytes = 1024 * (dryRun ? 1 : deleted), deleted_size_bytes = 1024 * deleted }, diagnostics = Array.Empty<object>() });

    [Fact]
    public void IncompletePreviewCannotDelete() => Assert.False(CleanPreview.Parse(Report(complete: false, failed: 1)).CanDelete);

    [Fact]
    public void ActiveAndRetainedSkipsAreNormal()
    {
        var preview = CleanPreview.Parse(Report());
        Assert.True(preview.CanDelete);
        Assert.Equal(2UL, preview.Counters.Skipped);
    }

    [Fact]
    public void ChangedSweepShowsActualOutcome()
    {
        var actual = CleanPreview.Parse(Report(dryRun: false, deleted: 1, skipped: 1));
        Assert.False(actual.CanDelete);
        Assert.Equal(1UL, actual.Counters.Deleted);
        Assert.Equal(1UL, actual.Counters.Skipped);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"protocol\":2}")]
    public void MalformedOrUnsupportedPreviewIsRejected(string json) => Assert.ThrowsAny<Exception>(() => CleanPreview.Parse(json));

    [Fact]
    public async Task ManagedCleanupDoesNotPretendDryRunAndUsesSavedDockerIdentity()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-managed-cleanup-info-").FullName;
        try
        {
            var id = Guid.NewGuid(); var runRoot = Directory.CreateDirectory(Path.Combine(root, id.ToString())).FullName;
            await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), JsonSerializer.Serialize(new
            {
                docker_identity = new { context = "saved-context", endpoint = "tcp://saved.example:2376", image_id = "sha256:" + new string('a', 64) },
                database_payloads = new[] { new { kind = "step-infobase", path = "steps/test/infobase" } }
            }));
            var info = await ManagedCleanupInfo.LoadAsync(id, "managed", runRoot, CancellationToken.None);
            Assert.Equal("saved-context", info.Request.Docker!.Context);
            Assert.Equal("tcp://saved.example:2376", info.Request.Docker.Endpoint);
            Assert.Null(info.Request.Docker.ImageId);
            Assert.Equal(id, info.Request.RunId);
            Assert.Equal("managed", info.Request.RootId);
            Assert.Contains(info.Resources, resource => resource.Path == "steps/test/infobase");
            Assert.False(info.IsGuaranteedPreview);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SweepRequiresCompletePreviewAndDisplaysFreshResult()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-clean-service-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var service = new CleanService(registry);
            var response = Path.Combine(root, "report.json");
            var project = ProjectCatalog.Resolve(root);
            OperationSnapshot Snapshot(bool dryRun) => new(Guid.NewGuid(), project, OperationKind.Clean,
                Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"),
                dryRun ? ["clean", "--dry-run", "--json"] : ["clean", "--json"], root,
                new Dictionary<string, string> { ["V8CI_TEST_CLEAN_REPORT"] = response }, []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(Snapshot(false), CancellationToken.None));
            await File.WriteAllTextAsync(response, Report(complete: false, failed: 1));
            await service.PreviewAsync(Snapshot(true), CancellationToken.None);
            Assert.False(service.CanDelete);
            await File.WriteAllTextAsync(response, Report());
            await service.PreviewAsync(Snapshot(true), CancellationToken.None);
            Assert.True(service.CanDelete);
            var changed = Snapshot(false);
            changed = new(changed.Id, changed.Project, changed.Kind, changed.Executable, changed.Arguments, changed.WorkingDirectory,
                new Dictionary<string, string> { ["V8CI_TEST_CLEAN_REPORT"] = response, ["CHANGED"] = "1" }, []);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(changed, CancellationToken.None));
            Assert.Equal(2, registry.Records.Count);
            await File.WriteAllTextAsync(response, Report(dryRun: false, deleted: 1, skipped: 1));
            var actual = await service.DeleteAsync(Snapshot(false), CancellationToken.None);
            Assert.Equal(1UL, actual.Counters.Deleted);
            Assert.False(service.CanDelete);
            Assert.Empty(registry.Active);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ManagedCleanupExecutesCliAndReleasesOperation()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-managed-clean-service-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var id = Guid.NewGuid(); var runRoot = Directory.CreateDirectory(Path.Combine(root, id.ToString())).FullName;
            var info = new ManagedCleanupInfo(new(id, "managed", new("saved", "tcp://saved.example:2376", null)), runRoot, []);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Cleanup,
                Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"),
                ["--gui-events", "--gui-control", "cleanup", "--run-id", id.ToString(), "--root-id", "managed", "--docker-context", "saved", "--expected-docker-endpoint", "tcp://saved.example:2376"],
                root, new Dictionary<string, string>(), [], configurationReady: true);
            var service = new ManagedCleanupService(registry);
            Assert.Equal(0, await service.ExecuteAsync(snapshot, info, CancellationToken.None));
            var record = Assert.Single(registry.Records);
            Assert.Equal(id, record.RunId);
            Assert.Equal(OperationState.Succeeded, record.State);
            Assert.Empty(registry.Active);
            Assert.DoesNotContain("--dry-run", record.Arguments);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealCliExactAndBulkCleanNormalizeWindowsPathsAndDeleteOnlyTemporaryRuns()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_CLEAN_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_CLEAN_ACCEPTANCE.");
        var root = Directory.CreateTempSubdirectory("v8-ci-clean-windows-paths-").FullName;
        try
        {
            var id = Guid.NewGuid(); var sibling = Guid.NewGuid();
            foreach (var runId in new[] { id, sibling })
            {
                var folder = Directory.CreateDirectory(Path.Combine(root, "build", "v8-ci", runId.ToString())).FullName;
                await File.WriteAllTextAsync(Path.Combine(folder, "run.json"), """
                    {"version":1,"started_unix_ms":1,"states":{},"artifacts":{},"database_payloads":[],
                     "cleanup":{"removed":[],"remaining":[],"retained":false,"entries":[],"total_bytes":0,"total_duration_ms":0},"terminal_exit":"success",
                     "lifecycle":{"phase":"terminal","exit":"success","retained":false},"publication":null}
                    """);
            }
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var service = new CleanService(registry);
            OperationSnapshot Snapshot(bool preview, bool exact)
            {
                var args = new List<string> { "clean", "--json", "--older-than", "1s" };
                if (exact) args.AddRange(["--local", "--run-id", id.ToString()]);
                if (preview) args.Add("--dry-run");
                return new(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Clean, executable, args, root, new Dictionary<string, string>(), []);
            }
            var target = Path.Combine(root, "build", "v8-ci", id.ToString());
            var exactPreview = await service.PreviewAsync(Snapshot(true, true), CancellationToken.None);
            Assert.True(exactPreview.Complete, JsonSerializer.Serialize(exactPreview));
            Assert.Equal(target, Assert.Single(exactPreview.Actions).Path);
            Assert.True(Directory.Exists(target));
            Assert.Single((await service.DeleteAsync(Snapshot(false, true), CancellationToken.None)).Actions);
            Assert.False(Directory.Exists(target)); Assert.True(Directory.Exists(Path.Combine(root, "build", "v8-ci", sibling.ToString())));
            Assert.Equal(sibling.ToString(), Assert.Single((await service.PreviewAsync(Snapshot(true, false), CancellationToken.None)).Actions).RunId);
            Assert.Single((await service.DeleteAsync(Snapshot(false, false), CancellationToken.None)).Actions);
            Assert.False(Directory.Exists(Path.Combine(root, "build", "v8-ci", sibling.ToString())));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealCleanPreviewAndSweepUseTemporaryRunStore()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_CLEAN_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_CLEAN_ACCEPTANCE.");
        var root = Directory.CreateTempSubdirectory("v8-ci-clean-actual-").FullName;
        try
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var service = new CleanService(registry);
            OperationSnapshot Snapshot(bool preview) => new(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Clean, executable,
                preview ? ["clean", "--json", "--older-than", "1ms", "--dry-run"] : ["clean", "--json", "--older-than", "1ms"],
                root, new Dictionary<string, string>(), []);
            var preview = await service.PreviewAsync(Snapshot(true), CancellationToken.None);
            Assert.True(preview.CanDelete);
            Assert.Equal(Path.Combine(root, "build", "v8-ci"), preview.Roots.Single().Path);
            var actual = await service.DeleteAsync(Snapshot(false), CancellationToken.None);
            Assert.True(actual.Complete);
            Assert.False(actual.DryRun);
            Assert.False(Directory.Exists(Path.Combine(root, "build")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CleanupViewsRenderAndDisableDeletionWithoutPreview()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-clean-render-").FullName;
            try
            {
                using var registry = new OperationRegistry(Path.Combine(root, "operations"));
                using var service = new CleanService(registry);
                using var model = new CleanPreviewViewModel(service, (_, _) => throw new InvalidOperationException(),
                    [new("", "Все каталоги истории", "scope")]);
                model.SelectedRoot = model.Roots[0];
                var id = Guid.NewGuid();
                var managed = new ManagedCleanupViewModel(new(new(id, "managed", new("desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", null)),
                    Path.Combine(root, id.ToString()), [new("step-infobase", "steps/test/infobase")]), new ManagedCleanupService(registry), (_, _) => throw new InvalidOperationException());
                foreach (var (name, content) in new[] { ("g14-history-clean-900", (FrameworkElement)new CleanPreviewView { DataContext = model }),
                    ("g14-managed-clean-900", (FrameworkElement)new ManagedCleanupView { DataContext = managed }) })
                {
                    var window = new Window { Content = content, Width = 900, Height = 650,
                        Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false };
                    try
                    {
                        window.Show();
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                        content.Measure(new Size(900, 650)); content.Arrange(new Rect(0, 0, 900, 650)); content.UpdateLayout();
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                        Assert.NotNull(content.FindResource("BackgroundBrush"));
                        if (content is CleanPreviewView) Assert.False(model.CanDelete);
                        if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                        {
                            Directory.CreateDirectory(output);
                            var bitmap = new RenderTargetBitmap(900, 650, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var stream = File.Create(Path.Combine(output, name + ".png")); encoder.Save(stream);
                        }
                    }
                    finally { window.Content = null; window.Close(); }
                }
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public async Task ShellCleanScopeDoesNotOfferUnsupportedLocalRootId()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-clean-scope-").FullName;
        try
        {
            var projectRoot = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var shell = new V8Ci.Gui.Shell.ShellViewModel(environmentRoot: Path.Combine(root, "state"));
            try
            {
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(projectRoot), CancellationToken.None), shell.Error);
                using var model = shell.CreateCleanPreview();
                Assert.DoesNotContain(model.Roots, item => item.RootId == "local");
                Assert.NotNull(model.SelectedRoot);
                Assert.Equal("", model.SelectedRoot.RootId);
                Assert.All(model.Roots.Where(item => item.RootId.Length != 0), item => Assert.Equal("managed", item.Kind));
            }
            finally { shell.DisposeOperations(); }
        }
        finally { Directory.Delete(root, true); }
    }
}
