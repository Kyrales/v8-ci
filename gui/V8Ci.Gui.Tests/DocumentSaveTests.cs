using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DocumentSaveTests
{
    [Fact]
    public async Task PartialSaveSurvivesReloadAndRestoresOriginalsWithoutLosingDraft()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "pending-secret-canary");
        documents.SetYamlValue(fixture.Runner, ["name"], "desired");
        var calls = 0;
        var saver = fixture.Saver((temp, target, ct) =>
        {
            if (++calls == 2) throw new IOException("second replace failed");
            File.Replace(temp, target, null);
            return Task.CompletedTask;
        });
        Assert.False((await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var loaded = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(fixture.Root), fixture.Config,
            CancellationToken.None, Path.Combine(fixture.Root, "backups"));
        Assert.True(loaded.HasUnresolvedWrites);
        Assert.False(loaded.CanExecute);
        Assert.Contains("desired", loaded.Get(fixture.Runner).Draft);
        foreach (var file in Directory.GetFiles(Path.Combine(fixture.Root, "backups"), "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("pending-secret-canary", System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
        var restored = await fixture.Saver().RestoreAsync(loaded, EmptyLocks, CancellationToken.None);
        Assert.True(restored.Success);
        Assert.Equal(fixture.Original, await File.ReadAllTextAsync(fixture.Config));
        Assert.Contains("name: original", await File.ReadAllTextAsync(fixture.Runner));
        Assert.Contains("pending-secret-canary", loaded.Get(fixture.Config).Draft);
        Assert.True(loaded.IsDirty);
        Assert.False(loaded.HasUnresolvedWrites);
    }

    [Fact]
    public async Task RestoreDoesNotOverwriteExternalEditOrLockedFile()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        documents.SetYamlValue(fixture.Runner, ["name"], "desired");
        var calls = 0;
        Assert.False((await fixture.Saver((temp, target, ct) =>
        {
            if (++calls == 2) throw new IOException();
            File.Replace(temp, target, null); return Task.CompletedTask;
        }).SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var locks = new HashSet<string> { fixture.Config };
        Assert.False((await fixture.Saver().RestoreAsync(documents, locks, CancellationToken.None)).Success);
        await File.AppendAllTextAsync(fixture.Config, "external: true\n");
        Assert.False((await fixture.Saver().RestoreAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.Contains("external: true", await File.ReadAllTextAsync(fixture.Config));
        Assert.True(documents.HasUnresolvedWrites);
    }

    [Fact]
    public async Task ExternalEditDuringReplacementIsNotAcceptedAsSaved()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "reviewed");
        var saver = fixture.Saver(async (temp, target, ct) =>
        {
            File.Replace(temp, target, null);
            await File.AppendAllTextAsync(target, "external: true\n", ct);
        });
        var result = await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Single(result.WrittenPaths);
        Assert.True(documents.Get(fixture.Config).HasExternalChange);
        Assert.True(documents.HasUnresolvedWrites);
        Assert.False(documents.CanExecute);
        Assert.Equal(fixture.Original, documents.Get(fixture.Config).OriginalText);
    }

    [Fact]
    public async Task EditDuringSaveStaysDirtyAndDoesNotBecomeSavedBaseline()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "reviewed");
        var saver = fixture.Saver((temp, target, ct) =>
        {
            File.Replace(temp, target, null);
            documents.SetDraft(fixture.Config, documents.Get(fixture.Config).Draft.Replace("reviewed", "later-edit"));
            return Task.CompletedTask;
        });
        var result = await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("reviewed", await File.ReadAllTextAsync(fixture.Config));
        Assert.Contains("reviewed", documents.Get(fixture.Config).OriginalText);
        Assert.Contains("later-edit", documents.Get(fixture.Config).Draft);
        Assert.True(documents.IsDirty);
        Assert.False(documents.CanExecute);
    }

    [Fact]
    public async Task LateExternalEditAfterFirstWriteMarksUnresolvedPacket()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        documents.SetYamlValue(fixture.Runner, ["name"], "desired");
        var saver = fixture.Saver(async (temp, target, ct) =>
        {
            File.Replace(temp, target, null);
            await File.AppendAllTextAsync(fixture.Runner, "external: true\n", ct);
        });
        var result = await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Single(result.WrittenPaths);
        Assert.True(documents.HasUnresolvedWrites);
        Assert.Contains("external: true", await File.ReadAllTextAsync(fixture.Runner));
    }

    [Fact]
    public async Task Utf16BomAndNewlinesSurviveFieldEdit()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Config, fixture.Original, new System.Text.UnicodeEncoding(false, true));
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "проверка");
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var bytes = await File.ReadAllBytesAsync(fixture.Config);
        Assert.Equal(0xff, bytes[0]); Assert.Equal(0xfe, bytes[1]);
        Assert.Equal(fixture.Original.Replace("ci # selected", "\"проверка\" # selected"), await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task SavingPipelineDraftAddsMissingSchemaVersion()
    {
        using var fixture = new Fixture();
        const string original = "pipelines: {ci: [v8.prepare]}\n";
        await File.WriteAllTextAsync(fixture.Config, original);
        var documents = await fixture.Load();
        documents.SetDraft(fixture.Config, original + "default_pipeline: ci\n");
        Assert.Equal(original, await File.ReadAllTextAsync(fixture.Config));
        var result = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.True(result.Success, string.Join(" / ", result.Diagnostics));
        Assert.StartsWith("version: 2", await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task SavingMovesSchemaVersionAboveOtherKeysAndPreservesComments()
    {
        using var fixture = new Fixture();
        const string original = "# Настройки CI\r\nsyntax: {} # синтаксис\r\nversion: 2 # формат\r\npipelines: {ci: [v8.prepare]}\r\n";
        await File.WriteAllTextAsync(fixture.Config, original);
        var documents = await fixture.Load();
        documents.SetDraft(fixture.Config, original + "default_pipeline: ci\r\n");
        var result = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.True(result.Success, string.Join(" / ", result.Diagnostics));
        Assert.Equal("# Настройки CI\r\nversion: 2 # формат\r\nsyntax: {} # синтаксис\r\npipelines: {ci: [v8.prepare]}\r\ndefault_pipeline: ci\r\n",
            await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task UnsupportedVersionIsReadOnly()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Config, "version: 1\ndefault_pipeline: ci\n");
        var documents = await fixture.Load();
        Assert.True(documents.Get(fixture.Config).IsReadOnly);
        Assert.False(documents.CanExecute);
        Assert.Throws<InvalidOperationException>(() => documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check"));
    }

    [Fact]
    public async Task UnknownFieldsAndCommentsSurvive()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        var result = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.True(result.Success);
        var saved = await File.ReadAllTextAsync(fixture.Config);
        Assert.Contains("# user comment", saved);
        Assert.Contains("custom_key: untouched", saved);
        Assert.Contains("\r\n", saved);
        Assert.Contains("default_pipeline: \"check\" # selected", saved);
        Assert.False(documents.IsDirty);
        Assert.True(documents.CanExecute);
    }

    [Fact]
    public async Task ExternalEditRequiresReloadOrDiff()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        await File.AppendAllTextAsync(fixture.Config, "external: true\r\n");
        var result = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(result.WrittenPaths);
        Assert.Contains("external: true", await File.ReadAllTextAsync(fixture.Config));
        Assert.True(documents.IsDirty);
        Assert.False(documents.CanExecute);
        Assert.True(documents.Get(fixture.Config).HasExternalChange);
    }

    [Fact]
    public async Task PartialSaveKeepsDirtyAndBlocksRun()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        documents.SetYamlValue(fixture.Runner, ["name"], "changed");
        var calls = 0;
        var saver = fixture.Saver((temp, target, ct) =>
        {
            if (++calls == 2) throw new IOException("failure-secret-canary");
            File.Replace(temp, target, null);
            return Task.CompletedTask;
        });
        var result = await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Single(result.WrittenPaths);
        Assert.Contains("\"check\"", await File.ReadAllTextAsync(fixture.Config));
        Assert.Contains("name: original", await File.ReadAllTextAsync(fixture.Runner));
        Assert.True(documents.IsDirty);
        Assert.True(documents.HasUnresolvedWrites);
        Assert.False(documents.CanExecute);
        Assert.DoesNotContain("failure-secret-canary", string.Join("\n", result.Diagnostics));
        var retry = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.True(retry.Success);
        Assert.False(documents.HasUnresolvedWrites);
        Assert.True(documents.CanExecute);
    }

    [Fact]
    public async Task InvalidTextCannotBeOverwrittenByForm()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        const string invalid = "version: 2\npassword: \"syntax-secret-canary\n";
        documents.SetDraft(fixture.Config, invalid);
        Assert.False(documents.Get(fixture.Config).IsSyntaxValid);
        Assert.Throws<InvalidOperationException>(() => documents.SetYamlValue(fixture.Config, ["version"], 2));
        Assert.Equal(invalid, documents.Get(fixture.Config).Draft);
        var result = await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.DoesNotContain("syntax-secret-canary", string.Join("\n", result.Diagnostics));
        Assert.Equal(fixture.Original, await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task SharedCanonicalFileIsLockedButDraftRemainsEditable()
    {
        using var fixture = new Fixture();
        var second = Directory.CreateDirectory(Path.Combine(fixture.Root, "second")).FullName;
        await File.WriteAllTextAsync(Path.Combine(second, "v8ci.yaml"), "version: 2\nproject: ../v8project.yaml\n");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(second), CancellationToken.None);
        documents.SetYamlValue(fixture.Runner, ["name"], "second-project");
        var locks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fixture.Runner.ToUpperInvariant() };
        var result = await fixture.Saver().SaveAsync(documents, locks, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("name: original", await File.ReadAllTextAsync(fixture.Runner));
        Assert.Contains("second-project", documents.Get(fixture.Runner).Draft);
        Assert.True(documents.IsDirty);
    }

    [Fact]
    public async Task JsonNodeEditPreservesUnicodeAndUnknownValues()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        var json = Path.Combine(fixture.Root, "vanessa.json");
        const string original = "{\n  \"custom_key\": \"Привет 😀\",\n  \"nested\": { \"timeout\": 10, \"untouched\": true }\n}\n";
        await File.WriteAllTextAsync(json, original);
        await documents.AddDocumentAsync(json, DocumentRole.TestSettings, CancellationToken.None);
        documents.SetJsonValue(json, ["nested", "timeout"], JsonValue.Create(20));
        Assert.Equal(original.Replace("\"timeout\": 10", "\"timeout\": 20"), documents.Get(json).Draft);
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
    }

    [Fact]
    public async Task LossyRewriteRequiresExactDiffApproval()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.ProposeRewrite(fixture.Config, "version: 2\ndefault_pipeline: check\n");
        Assert.False((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var hash = documents.Get(fixture.Config).DraftHash;
        documents.ApproveRewrite(fixture.Config, hash);
        documents.SetDraft(fixture.Config, "version: 2\ndefault_pipeline: other\n");
        Assert.False((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        documents.ApproveRewrite(fixture.Config, documents.Get(fixture.Config).DraftHash);
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
    }

    [Fact]
    public async Task ExternalConfigurationRootOwnsRelativePaths()
    {
        using var fixture = new Fixture();
        var repo = Directory.CreateDirectory(Path.Combine(fixture.Root, "repository")).FullName;
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(repo), fixture.Config, CancellationToken.None);
        Assert.Equal(fixture.Root, documents.ConfigurationRoot);
        Assert.Equal(repo, documents.Project.RepositoryPath);
        Assert.Equal(fixture.Runner, documents.Get(fixture.Runner).Path);
        Assert.False(File.Exists(Path.Combine(repo, "v8ci.yaml")));
    }

    private static readonly IReadOnlySet<string> EmptyLocks = new HashSet<string>();
    [Fact]
    public async Task InvalidRunnerPathRemainsEditableWithoutEscapingUi()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Config, "version: 2\nproject: \"\\0\"\n");
        var documents = await fixture.Load();
        Assert.NotEmpty(documents.ReferenceDiagnostics);
        Assert.False(documents.CanExecute);
        Assert.True(documents.Get(fixture.Config).IsSyntaxValid);
        documents.SetYamlValue(fixture.Config, ["project"], "v8project.yaml");
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.Empty(documents.ReferenceDiagnostics);
        Assert.True(documents.CanExecute);
    }
    [Fact]
    public async Task ChangedRunnerReferenceSavesOldDraftBeforeRetiringItsDocument()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Runner, ["name"], "pending");
        documents.SetYamlValue(fixture.Config, ["project"], "new.yaml");
        Assert.False(await documents.RefreshRunnerReferencesAsync(CancellationToken.None));
        Assert.Equal(fixture.Original, await File.ReadAllTextAsync(fixture.Config));
        Assert.Contains("original", await File.ReadAllTextAsync(fixture.Runner));
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.Contains("pending", await File.ReadAllTextAsync(fixture.Runner));
        Assert.Contains("new.yaml", await File.ReadAllTextAsync(fixture.Config));
        Assert.DoesNotContain(documents.Documents, d => d.Path == fixture.Runner);
        Assert.Contains(documents.Documents, d => d.Path == Path.Combine(fixture.Root, "new.yaml"));
        Assert.False(documents.CanExecute);
    }
    [Fact]
    public async Task AcceptingCurrentRecoveryRequiresUnchangedReviewedFilesAndPreservesDraft()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        Assert.False((await fixture.Saver((_, _, _) => throw new IOException()).SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var saver = fixture.Saver();
        var review = await saver.ReviewRecoveryAsync(documents, CancellationToken.None);
        await File.AppendAllTextAsync(fixture.Config, "external: true\n");
        Assert.False((await saver.AcceptCurrentAsync(documents, review, EmptyLocks, CancellationToken.None)).Success);
        Assert.True(documents.HasUnresolvedWrites);
        review = await saver.ReviewRecoveryAsync(documents, CancellationToken.None);
        Assert.False((await saver.AcceptCurrentAsync(documents, review, new HashSet<string> { fixture.Config }, CancellationToken.None)).Success);
        Assert.True((await saver.AcceptCurrentAsync(documents, review, EmptyLocks, CancellationToken.None)).Success);
        Assert.False(documents.HasUnresolvedWrites);
        Assert.True(documents.IsDirty);
        Assert.Contains("check", documents.Get(fixture.Config).Draft);
        Assert.Contains("external: true", await File.ReadAllTextAsync(fixture.Config));
        Assert.True((await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
    }
    [Fact]
    public async Task ExternalDiffApprovalRejectsChangedDiskAndKeepsDraft()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        await File.AppendAllTextAsync(fixture.Config, "external: true\n");
        var review = await documents.ReadExternalComparisonAsync(fixture.Config, CancellationToken.None);
        await File.AppendAllTextAsync(fixture.Config, "later: true\n");
        Assert.False(await documents.AcceptExternalBaseAsync(review, CancellationToken.None));
        Assert.Contains("check", documents.Get(fixture.Config).Draft);
        Assert.False((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        review = await documents.ReadExternalComparisonAsync(fixture.Config, CancellationToken.None);
        Assert.True(await documents.AcceptExternalBaseAsync(review, CancellationToken.None));
        Assert.True((await fixture.Saver().SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.Contains("check", await File.ReadAllTextAsync(fixture.Config));
    }

    [Fact]
    public async Task DuplicateJsonKeysCannotBeChangedByForm()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        var path = Path.Combine(fixture.Root, "tests.json");
        await File.WriteAllTextAsync(path, "{\"nested\": {\"password\": \"duplicate-secret\", \"password\": \"other\"}}");
        var document = await documents.AddDocumentAsync(path, DocumentRole.TestSettings, CancellationToken.None);
        Assert.False(document.IsSyntaxValid);
        Assert.DoesNotContain("duplicate-secret", string.Join("\n", document.Diagnostics));
        Assert.Throws<InvalidOperationException>(() => documents.SetJsonValue(path, ["nested", "password"], JsonValue.Create("changed")));
    }
    [Fact]
    public async Task CorruptRecoveryCannotBeSilentlyClearedBySave()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        var saver = fixture.Saver((_, _, _) => throw new IOException());
        Assert.False((await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        var pending = Directory.GetFiles(Path.Combine(fixture.Root, "backups"), "pending-*.bin", SearchOption.AllDirectories).Single();
        await File.WriteAllBytesAsync(pending, [1, 2, 3]);
        var reloaded = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(fixture.Root), fixture.Config,
            CancellationToken.None, Path.Combine(fixture.Root, "backups"));
        Assert.True(reloaded.HasUnresolvedWrites);
        Assert.False(reloaded.CanRestore);
        Assert.NotNull(reloaded.RecoveryDiagnostic);
        reloaded.SetYamlValue(fixture.Config, ["default_pipeline"], "other");
        Assert.False((await fixture.Saver().SaveAsync(reloaded, EmptyLocks, CancellationToken.None)).Success);
        Assert.Equal(fixture.Original, await File.ReadAllTextAsync(fixture.Config));
        Assert.True(File.Exists(pending));
        var review = await fixture.Saver().ReviewRecoveryAsync(reloaded, CancellationToken.None);
        Assert.True(review.OriginalBackupUnavailable);
        Assert.True((await fixture.Saver().AcceptCurrentAsync(reloaded, review, EmptyLocks, CancellationToken.None)).Success);
        Assert.False(reloaded.HasUnresolvedWrites);
        Assert.False(File.Exists(pending));
        Assert.Contains("other", reloaded.Get(fixture.Config).Draft);
    }

    [Fact]
    public async Task EarlierFileChangedDuringLaterReplaceKeepsRecoveryPending()
    {
        using var fixture = new Fixture();
        var documents = await fixture.Load();
        documents.SetYamlValue(fixture.Config, ["default_pipeline"], "check");
        documents.SetYamlValue(fixture.Runner, ["name"], "changed");
        var calls = 0;
        var saver = fixture.Saver(async (temp, target, ct) =>
        {
            File.Replace(temp, target, null);
            if (++calls == 2) await File.AppendAllTextAsync(fixture.Config, "external: true\n", ct);
        });
        Assert.False((await saver.SaveAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.True(documents.HasUnresolvedWrites);
        Assert.False(documents.CanExecute);
        Assert.False((await fixture.Saver().RestoreAsync(documents, EmptyLocks, CancellationToken.None)).Success);
        Assert.Contains("external: true", await File.ReadAllTextAsync(fixture.Config));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "v8-ci-gui-documents-" + Guid.NewGuid());
        public string Config => Path.Combine(Root, "v8ci.yaml");
        public string Runner => Path.Combine(Root, "v8project.yaml");
        public string Original { get; } = "version: 2\r\nproject: v8project.yaml\r\ndefault_pipeline: ci # selected\r\n# user comment\r\ncustom_key: untouched\r\n";
        public Fixture() { Directory.CreateDirectory(Root); File.WriteAllText(Config, Original); File.WriteAllText(Runner, "name: original\n"); }
        public Task<DocumentSet> Load() => DocumentSet.LoadAsync(ProjectCatalog.Resolve(Root), CancellationToken.None);
        public SaveCoordinator Saver(Func<string, string, CancellationToken, Task>? replace = null) => new(Path.Combine(Root, "backups"), replace);
        public void Dispose() => Directory.Delete(Root, true);
    }
}
