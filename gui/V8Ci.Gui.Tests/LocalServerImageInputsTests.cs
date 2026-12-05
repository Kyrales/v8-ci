using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalServerImageInputsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-sources-").FullName;

    [Fact]
    public async Task ReusedServerImageRemembersNewLocalSelectionAndKeepsServerLocations()
    {
        var stored = await Inputs(RemoteBaseFormat.Dump);
        var selected = stored with { Base = new(await Write("new.dt", "selected local base")),
            Platform = new(await Write("new.run", "local installer")), Edt = new(await Write("new.tar.gz", "local EDT")) };
        var saved = ServerImageBuild.RememberLocalPaths(stored, selected);
        Assert.Equal(selected.Base.LocalPath, saved.Base.LocalPath);
        Assert.Equal(selected.Platform.LocalPath, saved.Platform.LocalPath);
        Assert.Equal(selected.Edt.LocalPath, saved.Edt!.LocalPath);
        Assert.Equal(stored.Base.ExistingServerPath, saved.Base.ExistingServerPath);
        Assert.Equal(stored.Platform.ExistingServerPath, saved.Platform.ExistingServerPath);
        Assert.Equal(stored.Edt!.ExistingServerPath, saved.Edt.ExistingServerPath);
        Assert.Equal(stored.Platform.StorageScope, saved.Platform.StorageScope);
    }

    [Theory]
    [InlineData(RemoteBaseFormat.Dump)]
    [InlineData(RemoteBaseFormat.File)]
    public async Task RepeatedBuildKeepsChosenLocalSourcesWithoutReadingServer(RemoteBaseFormat format)
    {
        var inputs = await Inputs(format);
        var service = Service();
        var first = await service.PrepareLocalInputsAsync(inputs, default);
        var again = await service.PrepareLocalInputsAsync(first, default);
        Assert.Equal(inputs.Base.LocalPath, again.Base.LocalPath);
        Assert.Equal(inputs.Platform.LocalPath, again.Platform.LocalPath);
        Assert.Equal(inputs.Edt!.LocalPath, again.Edt!.LocalPath);
        Assert.Null(again.Base.ExistingServerPath);
        Assert.Null(again.Platform.ExistingServerPath);
        Assert.Null(again.Edt.ExistingServerPath);
        Assert.Equal("selected local base", await File.ReadAllTextAsync(again.Base.LocalPath));
    }

    [Theory]
    [InlineData("base")]
    [InlineData("platform")]
    [InlineData("edt")]
    public async Task MissingLocalSourceFailsWithoutDownloadingServerCopy(string component)
    {
        var inputs = await Inputs(RemoteBaseFormat.Dump);
        File.Delete(component switch { "base" => inputs.Base.LocalPath, "platform" => inputs.Platform.LocalPath, _ => inputs.Edt!.LocalPath });
        await Assert.ThrowsAsync<IOException>(() => Service().PrepareLocalInputsAsync(inputs, default));
    }

    [Fact]
    public async Task CancelledPreparationDoesNotReadServer()
    {
        var inputs = await Inputs(RemoteBaseFormat.Dump);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().PrepareLocalInputsAsync(inputs, cancellation.Token));
    }

    [Fact]
    public async Task PinnedLocalRunnerDoesNotNeedHttp()
    {
        var bytes = "saved runner"u8.ToArray();
        var runner = Path.Combine(root, "v8-runner"); await File.WriteAllBytesAsync(runner, bytes);
        var inputs = new RemoteImageInputs { RunnerLocalPath = runner, RunnerCommit = new string('a', 40),
            RunnerVersion = "0.11.3", RunnerSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        using var result = await RunnerReleaseDownload.PrepareAsync(inputs, default);
        Assert.Equal(runner, result.LocalPath);
        Assert.Equal(inputs.RunnerSha256, result.Sha256);
    }

    private static ServerImageBuild Service() => new(new NoInputSsh(), new ServerProfile { Id = Guid.Parse("389045d2-48c6-40da-a259-904fe50c4521"), Name = "project", Registry = "local", ImageRepository = "project" });
    private async Task<RemoteImageInputs> Inputs(RemoteBaseFormat format)
    {
        var input = new RemoteImageInputs { BaseFormat = format,
            Base = new(await Write(format == RemoteBaseFormat.File ? "1Cv8.1CD" : "chosen.dt", "selected local base")),
            Platform = new(await Write("platform.run", "local installer")),
            Edt = new(await Write("edt.tar.gz", "local EDT")) };
        return Service().Describe(Guid.NewGuid(), input).Promote(input);
    }
    private async Task<string> Write(string name, string content)
    { var path = Path.Combine(root, name); await File.WriteAllTextAsync(path, content); return path; }
    public void Dispose() => Directory.Delete(root, true);

    private sealed class NoInputSsh : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
            => throw new InvalidOperationException("Local sources must not read the server");
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct)
            => throw new InvalidOperationException("Local sources must not be downloaded");
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct)
            => throw new InvalidOperationException("Local preparation must not upload");
    }
}
