using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentWorkspaceTests
{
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
