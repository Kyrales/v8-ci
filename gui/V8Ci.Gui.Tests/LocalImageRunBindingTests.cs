using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageRunBindingTests
{
    [Fact]
    public async Task OpeningProjectDoesNotLoadLegacyAndLegacyIsInitializedExplicitly()
    {
        var root = Directory.CreateTempSubdirectory("current-pc-run-binding-").FullName;
        try
        {
            var repository = Path.Combine(root, "project"); Directory.CreateDirectory(repository);
            await File.WriteAllTextAsync(Path.Combine(repository, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
            try
            {
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(repository), default));
                Assert.DoesNotContain(shell.Documents!.Documents, document => document.Role == DocumentRole.DockerPreferences);
                Assert.Null(shell.DockerSettings);
                Assert.Equal("Docker (Legacy)", shell.Sections[5]);
                await shell.EnsureLegacyDockerAsync(default);
                Assert.NotNull(shell.DockerSettings);
                Assert.Contains(shell.Documents.Documents, document => document.Role == DocumentRole.DockerPreferences);
            }
            finally { shell.DisposeOperations(); }
        }
        finally { Directory.Delete(root, true); }
    }
}
