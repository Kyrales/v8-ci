using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentWorkspaceTests
{
    [Theory]
    [InlineData(false, "ref: refs/heads/feature/30_ext_otkat", "feature-30-ext-otkat")]
    [InlineData(true, "ref: refs/heads/Release/1.2", "release-1-2")]
    [InlineData(false, "0123456789abcdef0123456789abcdef01234567", "local")]
    public async Task MissingAllureProjectUsesCurrentBranchWithoutWritingFiles(bool worktree, string head, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-auto-allure-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var git = Path.Combine(root, worktree ? "git-worktree" : ".git"); Directory.CreateDirectory(git);
            if (worktree) await File.WriteAllTextAsync(Path.Combine(root, ".git"), "gitdir: git-worktree\n");
            var headPath = Path.Combine(git, "HEAD"); await File.WriteAllTextAsync(headPath, head + "\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nreport:\n  publish:\n    allure:\n      project_id: ${ALLURE_PROJECT_ID}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var envPath = Path.Combine(root, ".env"); await File.WriteAllTextAsync(envPath, "# unchanged\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "storage"), CancellationToken.None);
            var snapshot = await workspace.CreateSnapshotAsync(new Dictionary<string, string>());
            Assert.Equal(expected, snapshot.GetValueOrDefault("ALLURE_PROJECT_ID"));
            Assert.Equal("# unchanged\n", await File.ReadAllTextAsync(envPath));
            Assert.False(documents.IsDirty);
            await File.WriteAllTextAsync(headPath, "ref: refs/heads/develop\n");
            Assert.Equal("develop", (await workspace.CreateSnapshotAsync(new Dictionary<string, string>()))["ALLURE_PROJECT_ID"]);
            Assert.Equal(expected, snapshot["ALLURE_PROJECT_ID"]);
            Assert.Equal("explicit", (await workspace.CreateSnapshotAsync(new Dictionary<string, string> { ["ALLURE_PROJECT_ID"] = "explicit" }))["ALLURE_PROJECT_ID"]);
            workspace.Set("ALLURE_PROJECT_ID", EnvValueKind.Value, "custom-project");
            Assert.Equal("custom-project", (await workspace.CreateSnapshotAsync(new Dictionary<string, string>()))["ALLURE_PROJECT_ID"]);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SnapshotDoesNotCreateAllureLockDirectoryBeforeExplicitPreparation()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-auto-allure-lock-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nreport:\n  publish:\n    allure:\n      locks: {root: ${ALLURE_LOCK_ROOT}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var envPath = Path.Combine(root, ".env"); await File.WriteAllTextAsync(envPath, "# unchanged\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "storage"), CancellationToken.None);
            var snapshot = await workspace.CreateSnapshotAsync(new Dictionary<string, string>());
            Assert.False(snapshot.ContainsKey("ALLURE_LOCK_ROOT"));
            Assert.False(Directory.Exists(Path.Combine(root, ".v8-ci")));
            Assert.Equal("# unchanged\n", await File.ReadAllTextAsync(envPath));
            Assert.False(documents.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExplicitPreparationCreatesLocalAllureLockDirectoryWithoutEditingEnvironment()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-prepare-allure-lock-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nreport:\n  publish:\n    allure:\n      locks: {mode: local, root: ${ALLURE_LOCK_ROOT}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var envPath = Path.Combine(root, ".env"); await File.WriteAllTextAsync(envPath, "# unchanged\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "storage"), CancellationToken.None);
            var message = workspace.PrepareLocalAllureLockRoot();
            var snapshot = await workspace.CreateSnapshotAsync(new Dictionary<string, string>());
            Assert.Contains("Подготовлен", message);
            Assert.Equal(Path.Combine(root, ".v8-ci", "locks"), snapshot["ALLURE_LOCK_ROOT"]);
            Assert.Equal("# unchanged\n", await File.ReadAllTextAsync(envPath));
            Assert.False(documents.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SharedAllureLocksRequireExplicitSharedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-shared-allure-lock-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nreport:\n  publish:\n    allure:\n      locks: {mode: shared, root: ${ALLURE_LOCK_ROOT}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "storage"), CancellationToken.None);
            var error = Assert.Throws<InvalidOperationException>(() => workspace.PrepareLocalAllureLockRoot());
            Assert.Contains("общий ALLURE_LOCK_ROOT", error.Message);
            Assert.False(Directory.Exists(Path.Combine(root, ".v8-ci")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task InvalidLinesCanBeRemovedWithHashGuardAndUnknownLinesStayUntilExplicitRemoval()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-repair-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); await File.WriteAllTextAsync(config, "version: 2\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var env = Path.Combine(root, ".env"); var original = "# comment\nNAME=first\nNAME=second\nsource unknown-secret\n";
            await File.WriteAllTextAsync(env, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None);
            await workspace.UsePlainFileAsync(env, CancellationToken.None);
            var hash = documents.Get(env).DraftHash;
            workspace.RemoveInvalidLine(3, hash);
            Assert.Throws<InvalidOperationException>(() => workspace.RemoveInvalidLine(3, hash));
            Assert.Contains("source unknown-secret", documents.Get(env).Draft);
            workspace.RemoveInvalidLine(3, documents.Get(env).DraftHash);
            Assert.True(workspace.Current.IsValid); Assert.Equal("first", workspace.ReadValue("NAME"));
            workspace.Remove("NAME"); Assert.Null(workspace.ReadValue("NAME")); Assert.Contains("# comment", documents.Get(env).Draft);
            Assert.Equal(original, await File.ReadAllTextAsync(env));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ProtectedSourceReopensAndPlainSourceDoesNotMigrateValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-workspace-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); var storage = Path.Combine(root, "outside");
            await File.WriteAllTextAsync(config, "version: 2\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var env = Path.Combine(root, ".env"); await File.WriteAllTextAsync(env, "# keep\nPASSWORD=plain-canary\nOTHER=other\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, storage, CancellationToken.None);
            workspace.UseProtected();
            Assert.Equal(EnvironmentSource.Protected, workspace.Source);
            workspace.Set("PASSWORD", EnvValueKind.SecretReference, "protected-canary");
            Assert.True(documents.IsDirty);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reopened = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var loaded = await EnvironmentWorkspace.LoadAsync(reopened, storage, CancellationToken.None);
            Assert.Equal("protected-canary", (await loaded.CreateSnapshotAsync(new Dictionary<string, string>()))["PASSWORD"]);
            Assert.DoesNotContain("canary", loaded.Current.ExportMetadata());
            await loaded.UsePlainFileAsync(env, CancellationToken.None);
            Assert.Equal("plain-canary", loaded.ReadValue("PASSWORD"));
            Assert.False(reopened.Get(env).IsDirty);
            loaded.UseProtected();
            Assert.Equal("protected-canary", loaded.ReadValue("PASSWORD"));
            Assert.Equal("# keep\nPASSWORD=plain-canary\nOTHER=other\n", await File.ReadAllTextAsync(env));
            await Assert.ThrowsAsync<InvalidOperationException>(() => loaded.UsePlainFileAsync(config, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
}
