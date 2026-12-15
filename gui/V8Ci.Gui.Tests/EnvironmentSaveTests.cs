using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentSaveTests
{
    [Fact]
    public async Task ComparisonMasksYamlAndJsonLiteralPasswordsButKeepsReferences()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-masked-review-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ninfobase: {type: file, password: literal-canary}\nprofiles: {ci: {infobase: {type: file, password: '${PASSWORD}'}}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var comparison = await documents.ReadExternalComparisonAsync(config, CancellationToken.None);
            Assert.DoesNotContain("canary", comparison.DiskText); Assert.DoesNotContain("canary", comparison.DraftText);
            Assert.Contains("${PASSWORD}", comparison.DiskText);
            Assert.DoesNotContain("canary", comparison.DiskDiffText);
            Assert.Contains("${PASSWORD}", comparison.DiskDiffText);
            var json = Path.Combine(root, "params.json"); await File.WriteAllTextAsync(json, "{\"Пароль\":\"json-canary\",\"token\":\"${TOKEN}\"}");
            await documents.AddDocumentAsync(json, DocumentRole.TestSettings, CancellationToken.None);
            comparison = await documents.ReadExternalComparisonAsync(json, CancellationToken.None);
            Assert.DoesNotContain("canary", comparison.DiskText); Assert.Contains("${TOKEN}", comparison.DiskText);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ProtectedAndPlainEnvShareSaveRecoveryWithoutLeakingReviewValues()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-save-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); var env = Path.Combine(root, ".env");
            var protectedPath = Path.Combine(root, "outside", "environment.bin"); var backups = Path.Combine(root, "backups");
            await File.WriteAllTextAsync(config, "version: 2\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            await File.WriteAllTextAsync(env, "PASSWORD=original-canary\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, config, CancellationToken.None, recoveryRoot: backups);
            var plain = await documents.AddDocumentAsync(env, DocumentRole.Environment, CancellationToken.None);
            var secure = await documents.AddDocumentAsync(protectedPath, DocumentRole.ProtectedEnvironment, CancellationToken.None);
            documents.SetDraft(protectedPath, "{\"password\":\"protected-original-canary\"}");
            Assert.True((await new SaveCoordinator(backups).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var originalBytes = await File.ReadAllBytesAsync(protectedPath);
            Assert.DoesNotContain("protected-original-canary", Encoding.UTF8.GetString(originalBytes));
            Assert.DoesNotContain(documents.SourceDocuments, document => document.IsEnvironment);
            documents.SetDraft(env, "PASSWORD=changed-canary\n");
            documents.SetDraft(protectedPath, "{\"password\":\"protected-changed-canary\"}");
            var replacements = 0;
            var failing = new SaveCoordinator(backups, (temporary, target, _) =>
            {
                if (++replacements == 2) throw new IOException();
                File.Replace(temporary, target, null); return Task.CompletedTask;
            });
            Assert.False((await failing.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(documents.HasUnresolvedWrites);
            var reopened = await DocumentSet.LoadAsync(project, config, CancellationToken.None, recoveryRoot: backups);
            Assert.Equal("{\"password\":\"protected-changed-canary\"}", reopened.Get(protectedPath).Draft);
            var review = await new SaveCoordinator(backups).ReviewRecoveryAsync(reopened, CancellationToken.None);
            var serialized = JsonSerializer.Serialize(review.Files);
            Assert.DoesNotContain("canary", serialized);
            Assert.True((await new SaveCoordinator(backups).RestoreAsync(reopened, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(protectedPath));
            Assert.Equal("PASSWORD=original-canary\n", await File.ReadAllTextAsync(env));
            Assert.True(reopened.IsDirty);
            foreach (var path in Directory.GetFiles(backups, "*.bin", SearchOption.AllDirectories))
                Assert.DoesNotContain("canary", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)));
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class ProjectSecretSaveTests
{
    [Fact]
    public async Task ChangedOrchestratorRejectsLiteralSecretBeforeEitherFileIsWritten()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-secret-save-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string original = "version: 2\npipelines: {}\n";
            await File.WriteAllTextAsync(path, original);
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            documents.SetDraft(path, original + "infobase: {type: file, password: literal-canary}\n");
            var result = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(
                documents, new HashSet<string>(), CancellationToken.None);
            Assert.False(result.Success);
            Assert.Empty(result.WrittenPaths);
            Assert.DoesNotContain("literal-canary", string.Join(" ", result.Diagnostics));
            Assert.Equal(original, await File.ReadAllTextAsync(path));
            documents.SetDraft(path, "version: 2\nprofiles: {passwordless: {infobase: {type: file}}}\npipelines: {token: [sonar.scan]}\n");
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(
                documents, new HashSet<string>(), CancellationToken.None)).Success);
        }
        finally { Directory.Delete(root, true); }
    }
}
