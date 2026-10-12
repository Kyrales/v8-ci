using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LegacyBuildEnvImportTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealOtusBuildParametersImportWithoutModifyingSource()
    {
        var source = Environment.GetEnvironmentVariable("V8CI_COMPONENT_IMPORT_SOURCE") ?? throw new InvalidOperationException("Set V8CI_COMPONENT_IMPORT_SOURCE.");
        var bytes = await File.ReadAllBytesAsync(source);
        var result = LegacyBuildEnvImport.Parse(await File.ReadAllTextAsync(source), Path.GetDirectoryName(source)!);
        Assert.Equal("8.5.1.1522_2026.1.2_dt", result.Fields["tag"]);
        Assert.Equal("otus-jenkinsexample-edt-ci", result.Fields["repository"]);
        Assert.Equal("server", result.Fields["seed"]);
        Assert.True(Path.IsPathFullyQualified(result.Fields["distributions.seed"]));
        Assert.True(Directory.Exists(result.Fields["distributions.seed"]) || File.Exists(result.Fields["distributions.seed"]));
        Assert.True(result.Credentials.Count != 0);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
    }
    private const string Required = "DOCKER_REGISTRY_URL=registry.gitflic.ru/project/rt-vt/onec-images\nCI_IMAGE_NAME=otus-jenkinsexample-edt-ci\nONEC_VERSION=8.5.1.1522\nEDT_VERSION=2026.1.2\nBASE_IB_PATH='build/ib_extend'\nServerMode1C=true\n";
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuiImportCreatesOnlyDraftsAndKeepsSecretsOutsideDockerJson(bool invalid)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-import-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); await File.WriteAllTextAsync(config, "version: 2\nprofiles: {}\npipelines: {}\n");
            var input = Path.Combine(root, "build.env"); var text = Required + "ServerPassword1C='test-private-password'\n" + (invalid ? "source should-not-run\n" : "");
            await File.WriteAllTextAsync(input, text);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, buildEnvironmentRoot: Path.Combine(root, "build-protected"));
            var draft = await model.ImportComponentParametersAsync(input, root, CancellationToken.None);
            Assert.Equal(!invalid, draft is not null);
            Assert.Equal(text, await File.ReadAllTextAsync(input)); Assert.Equal("version: 2\nprofiles: {}\npipelines: {}\n", await File.ReadAllTextAsync(config));
            Assert.False(File.Exists(settings.Document.Path)); Assert.Empty(registry.Records);
            if (invalid) { Assert.Equal("", settings.Document.Draft); Assert.NotNull(model.Error); return; }
            Assert.Equal("components", model.Mode); Assert.Contains("8.5.1.1522_2026.1.2_dt", model.BuildReference);
            Assert.DoesNotContain("test-private-password", settings.Document.Draft); Assert.True(settings.Document.IsDirty);
            Assert.Contains(documents.Documents, file => file.Role == DocumentRole.ProtectedEnvironment && file.Draft.Contains("test-private-password"));
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), CancellationToken.None)).Success);
            Assert.DoesNotContain("test-private-password", await File.ReadAllTextAsync(settings.Document.Path));
            var stored = Assert.Single(documents.Documents, file => file.Role == DocumentRole.ProtectedEnvironment && file.Draft.Length != 0);
            Assert.DoesNotContain("test-private-password", File.ReadAllText(stored.Path));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public void ImportOtusParametersResolvesPathsAndMapsExactServerTag()
    {
        var result = LegacyBuildEnvImport.Parse(Required + "ONEC_DESIGNER_PATH=\"C:\\Program Files\\1cv8\\8.5.1.1522\\bin\\1cv8.exe\" # path\nCI_SUFFIX=_custom\n", @"F:\1C\Projects\otus_JenkinsExample_EDT");
        Assert.Equal("8.5.1.1522_2026.1.2_custom_dt", result.Fields["tag"]);
        Assert.Equal(@"F:\1C\Projects\otus_JenkinsExample_EDT\build\ib_extend", result.Fields["distributions.seed"]);
        Assert.Equal(@"C:\Program Files\1cv8\8.5.1.1522\bin\1cv8.exe", result.Fields["components.designerPath"]);
        Assert.Equal("registry.gitflic.ru/project/rt-vt/onec-images/onec-platform:8.5.1.1522", result.Fields["components.platformImage"]);
        Assert.Equal("server", result.Fields["seed"]);
    }
    [Fact]
    public void ImportSeparatesSecretsPreservesCustomTagAndReportsUnsupportedNames()
    {
        var result = LegacyBuildEnvImport.Parse(Required + "ServerPassword1C='literal$\\secret'\nEXTRA_SETTING='private value'\nPUSH_IMAGE=true\nDOCKER_SYSTEM_PRUNE=true\nREBUILD_EDT=true\n", @"F:\source", "my-tag");
        Assert.Equal("literal$\\secret", result.Credentials["ServerPassword1C"]);
        Assert.DoesNotContain(result.Fields.Values, value => value.Contains("secret"));
        Assert.Equal("my-tag", result.Fields["tag"]);
        Assert.Contains(result.Notices, message => message.Contains("EXTRA_SETTING"));
        Assert.Contains(result.Notices, message => message.Contains("PUSH_IMAGE"));
        Assert.Contains(result.Notices, message => message.Contains("REBUILD_EDT"));
        Assert.DoesNotContain(result.Notices, message => message.Contains("private value"));
    }
    [Theory]
    [InlineData("BASE_IB_PATH=$(touch marker)")]
    [InlineData("BASE_IB_PATH=\"${HOME}/base\"")]
    [InlineData("BASE_IB_PATH=`whoami`")]
    [InlineData("source something.env")]
    [InlineData("ONEC_VERSION=8.5.1.1522")]
    [InlineData("BASE_IB_PATH='unterminated")]
    [InlineData("BASE_IB_PATH='first\nsecond'")]
    public void ImportDoesNotExecuteExpressionsOrAcceptAmbiguousInput(string line)
        => Assert.Throws<IOException>(() => LegacyBuildEnvImport.Parse(Required + line, @"F:\source"));
    [Fact]
    public void FalseServerModeAndQuotedWindowsBackslashesRemainLiteral()
    {
        var result = LegacyBuildEnvImport.Parse(Required.Replace("ServerMode1C=true", "ServerMode1C=false").Replace("'build/ib_extend'", "\"F:\\bases\\new\\test\""), @"F:\source");
        Assert.Equal(@"F:\bases\new\test", result.Fields["distributions.seed"]);
        Assert.Equal("file", result.Fields["seed"]);
        Assert.Equal("8.5.1.1522_2026.1.2", result.Fields["tag"]);
    }
}
