using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageSaveTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-save-").FullName;

    [Fact]
    public async Task TargetedSaveLeavesOtherDirtyDocumentsUntouched()
    {
        var docs = await Documents();
        var runner = Path.Combine(root, "v8project.yaml");
        var before = await File.ReadAllTextAsync(runner);
        docs.SetDraft(runner, "version: 1\nname: unrelated-draft\n");
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/ci:new");
        var result = await new SaveCoordinator(Path.Combine(root, "recovery")).SaveOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        Assert.True(result.Success, string.Join("; ", result.Diagnostics));
        Assert.Equal(before, await File.ReadAllTextAsync(runner));
        Assert.True(docs.Get(runner).IsDirty);
        Assert.Contains("local/ci:new", await File.ReadAllTextAsync(docs.ConfigurationPath));
    }

    [Fact]
    public async Task PreparedSaveKeepsRecoveryUntilBindingCommittedAndCanRestore()
    {
        var docs = await Documents();
        var previous = await File.ReadAllBytesAsync(docs.ConfigurationPath);
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/ci:new");
        var journal = await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        Assert.True(File.Exists(journal));
        Assert.Equal(previous, await File.ReadAllBytesAsync(docs.ConfigurationPath));
        Assert.True((await saver.WritePreparedAsync(docs, default)).Success);
        Assert.True(File.Exists(journal));
        var reopened = await DocumentSet.LoadAsync(docs.Project, docs.ConfigurationPath, default, recoveryRoot: Path.Combine(root, "recovery"));
        Assert.True(reopened.CanRestore);
        Assert.True((await saver.RestoreAsync(reopened, new HashSet<string>(), default)).Success);
        Assert.Equal(previous, await File.ReadAllBytesAsync(docs.ConfigurationPath));
    }

    [Fact]
    public async Task CompletePreparedVerifiesDiskAndArchivesJournal()
    {
        var docs = await Documents();
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/ci:new");
        var journal = await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        Assert.True((await saver.WritePreparedAsync(docs, default)).Success);
        await saver.CompletePreparedAsync(docs, default);
        Assert.False(File.Exists(journal));
        Assert.False(docs.HasUnresolvedWrites);
        Assert.False(docs.Get(docs.ConfigurationPath).IsDirty);
    }

    [Fact]
    public async Task OtherRecoveryCannotBeMergedAndExternalEditCannotBeOverwritten()
    {
        var docs = await Documents();
        var saver = new SaveCoordinator(Path.Combine(root, "recovery"));
        docs.SetYamlValue(docs.ConfigurationPath, ["executor", "image"], "local/ci:new");
        await saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default);
        await Assert.ThrowsAsync<IOException>(() => saver.PrepareOnlyAsync(docs, new HashSet<string>(), new HashSet<string> { docs.ConfigurationPath }, default));
        await File.WriteAllTextAsync(docs.ConfigurationPath, "# externally edited\n");
        Assert.False((await saver.WritePreparedAsync(docs, default)).Success);
        await Assert.ThrowsAsync<IOException>(() => saver.CompletePreparedAsync(docs, default));
        Assert.Equal("# externally edited\n", await File.ReadAllTextAsync(docs.ConfigurationPath));
    }

    private async Task<DocumentSet> Documents()
    {
        await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "version: 1\nname: fixture\n");
        var config = Path.Combine(root, "v8ci.yaml");
        await File.WriteAllTextAsync(config, "version: 2\nproject: v8project.yaml\nexecutor:\n  type: docker\n  image: local/ci:old\n");
        return await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, default, recoveryRoot: Path.Combine(root, "recovery"));
    }
    public void Dispose() => Directory.Delete(root, true);
}
