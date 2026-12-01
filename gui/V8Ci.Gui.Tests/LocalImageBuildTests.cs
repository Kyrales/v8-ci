using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageBuildTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-build-").FullName;
    [Fact]
    public void FileBaseValidationUsesUnixLineEndings()
    {
        Assert.DoesNotContain("\r", ServerImageBuild.FileBaseValidationScript("8.5.1.1621"));
    }
    [Theory]
    [InlineData("")]
    [InlineData("8.5")]
    [InlineData("../8.5.4.2072")]
    public void MissingOrInvalidPlatformDoesNotProduceAnApparentlyReadyTag(string version)
    {
        Assert.Throws<ArgumentException>(()=>LocalImageBuild.Reference(new RemoteImageInputs {PlatformVersion=version},"local/project"));
    }
    [Theory]
    [InlineData(false, false, "local/project:8.5.4.2072_no-edt_dt")]
    [InlineData(false, true, "local/project:8.5.4.2072_2026.2.2_dt")]
    [InlineData(true, false, "local/project:8.5.4.2072_no-edt_1cd")]
    [InlineData(true, true, "local/project:8.5.4.2072_2026.2.2_1cd")]
    public async Task LocalContextContainsLinuxCliAndDownloadedRunner(bool fileBase, bool edt, string reference)
    {
        var platform = Path.Combine(root, "platform.zip");
        using (var zip = ZipFile.Open(platform, ZipArchiveMode.Create))
        { using var writer = new StreamWriter(zip.CreateEntry("server.run").Open()); writer.Write("linux installer"); }
        var runner = Path.Combine(root, "v8-runner"); await File.WriteAllTextAsync(runner, "downloaded Linux runner");
        var seed = Path.Combine(root, fileBase ? "1Cv8.1CD" : "base.dt"); await File.WriteAllTextAsync(seed, "base");
        var edtPath = Path.Combine(root, "edt.tar.gz");
        if (edt)
        {
            using var compressed = new GZipStream(File.Create(edtPath), CompressionLevel.Fastest);
            using var tar = new TarWriter(compressed);
            using var contents = new MemoryStream("installer"u8.ToArray());
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "1ce-installer-cli") { DataStream = contents });
        }
        var inputs = new RemoteImageInputs { BaseFormat = fileBase ? RemoteBaseFormat.File : RemoteBaseFormat.Dump,
            Base = new(seed), Platform = new(platform), Edt = edt ? new(edtPath) : null,
            PlatformVersion = "8.5.4.2072", EdtVersion = edt ? "2026.2.2" : "", TargetRepository = "local/project" };
        Assert.Equal(reference, LocalImageBuild.Reference(inputs, "local/project"));
        var prepared = await LocalImageBuild.PrepareContextAsync(ProjectCatalog.Resolve(root), inputs, runner, "0.11.3", default);
        try
        {
            Assert.Equal("downloaded Linux runner", await File.ReadAllTextAsync(Path.Combine(prepared, "inputs", "v8-runner")));
            Assert.Equal("linux installer", await File.ReadAllTextAsync(Path.Combine(prepared, "inputs", "platform.run")));
            Assert.True(new FileInfo(Path.Combine(prepared, "v8-ci")).Length > 4);
            var recipe = await File.ReadAllTextAsync(Path.Combine(prepared, "Dockerfile"));
            Assert.Contains("v8-runner 0.11.3", recipe);
            Assert.DoesNotContain("__V8_CI_REMOTE_RUNNER_VERSION__", recipe);
            Assert.DoesNotContain("git clone " + inputs.RunnerRepository, recipe);
            Assert.Contains("COPY inputs/v8-runner", recipe);
            Assert.DoesNotContain(".exe", recipe);
            Assert.Contains(fileBase ? "1Cv8.1CD" : "base.dt", recipe);
            Assert.Equal(edt, File.Exists(Path.Combine(prepared, "inputs", "edt.tar.gz")));
            Assert.False(File.Exists(Path.Combine(prepared, "build.env")));
            Assert.False(Directory.Exists(Path.Combine(root, ".v8-ci", "gui")));
        }
        finally { await BuildContext.ClearPreparedAsync(prepared, new HashSet<string>(), default); }
    }
    public void Dispose() => Directory.Delete(root, true);
}
