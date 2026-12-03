using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalServerImageInputsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-server-inputs-").FullName;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public async Task ServerSelectionOverridesStaleLocalCopyAndReusesVerifiedCache()
    {
        var ssh = new InputSsh("server bytes"u8.ToArray());
        var service = Service(ssh);
        var stale = Path.Combine(root, "base.dt"); await File.WriteAllTextAsync(stale, "stale");
        var inputs = Inputs(service, stale);
        var first = await service.PrepareLocalInputsAsync(inputs, root, default);
        Assert.Equal("server bytes", await File.ReadAllTextAsync(first.Base.LocalPath));
        Assert.NotEqual(stale, first.Base.LocalPath);
        Assert.Equal(inputs.Base.ExistingServerPath, first.Base.ExistingServerPath);
        Assert.Equal(1, ssh.Downloads);
        var again = await service.PrepareLocalInputsAsync(inputs, root, default);
        Assert.Equal(first.Base.LocalPath, again.Base.LocalPath);
        Assert.Equal(1, ssh.Downloads);
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
        Assert.Equal(new[]{"start","ready","start","ready"},ssh.Reservations);
    }

    [Fact]
    public async Task CorruptedDownloadNeverBecomesCachedInput()
    {
        var ssh = new InputSsh("right"u8.ToArray()) { DownloadBytes = "wrong"u8.ToArray() };
        var service = Service(ssh);
        await Assert.ThrowsAsync<IOException>(() => service.PrepareLocalInputsAsync(Inputs(service, ""), root, default));
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(root, "base.dt", SearchOption.AllDirectories));
        Assert.Equal(new[]{"start","failed"},ssh.Reservations);
    }

    [Fact]
    public async Task UnavailableSelectedServerFileDoesNotFallBackToLocal()
    {
        var ssh = new InputSsh("expected"u8.ToArray()) { Available = false };
        var service = Service(ssh);
        var local = Path.Combine(root, "base.dt"); await File.WriteAllTextAsync(local, "old");
        await Assert.ThrowsAsync<IOException>(() => service.PrepareLocalInputsAsync(Inputs(service, local), root, default));
        Assert.Equal(0, ssh.Downloads);
        Assert.Equal(new[]{"start","failed"},ssh.Reservations);
    }

    [Fact]
    public async Task LocalOnlySelectionStaysLocalAndDoesNotInventRemotePath()
    {
        var ssh = new InputSsh([]);
        var service = Service(ssh);
        var inputs = Inputs(service, "") with { Base = new(await Write("base.dt", "base")) };
        var prepared = await service.PrepareLocalInputsAsync(inputs, root, default);
        Assert.Equal(inputs.Base, prepared.Base);
        Assert.Null(prepared.Base.ExistingServerPath);
        Assert.Equal(0, ssh.Downloads);
        Assert.Empty(ssh.Reservations);
    }

    [Fact]
    public async Task CancelledDownloadClosesServerReadReservation()
    {
        using var cancellation=new CancellationTokenSource();
        var ssh=new InputSsh("server bytes"u8.ToArray()){OnDownload=cancellation.Cancel};
        var service=Service(ssh);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.PrepareLocalInputsAsync(Inputs(service,""),root,cancellation.Token));
        Assert.Equal(new[]{"start","failed"},ssh.Reservations);
        Assert.Empty(Directory.GetFiles(root,"*.part",SearchOption.AllDirectories));
    }

    [Fact]
    public async Task PinnedLocalRunnerDoesNotNeedHttp()
    {
        var bytes = "saved runner"u8.ToArray();
        var runner = Path.Combine(root, "v8-runner"); await File.WriteAllBytesAsync(runner, bytes);
        var inputs = new RemoteImageInputs { RunnerLocalPath = runner, RunnerCommit = new string('a', 40),
            RunnerVersion = "0.11.3", RunnerSha256 = Hash(bytes) };
        using var result = await RunnerReleaseDownload.PrepareAsync(inputs, default);
        Assert.Equal(runner, result.LocalPath);
        Assert.Equal(inputs.RunnerSha256, result.Sha256);
    }

    private ServerImageBuild Service(InputSsh ssh) => new(ssh, new ServerProfile { Name = "project", Registry = "local", ImageRepository = "project" });
    private RemoteImageInputs Inputs(ServerImageBuild service, string local)
    {
        var platform = Path.Combine(root, "platform.run"); File.WriteAllText(platform, "installer");
        var inputs = new RemoteImageInputs { Base = new(local), Platform = new(platform), Edt = null };
        var plan = service.Describe(Guid.NewGuid(), inputs);
        return inputs with { Base = new(local, plan.BasePath) { StorageScope = plan.StorageScope } };
    }
    private async Task<string> Write(string name, string content)
    { var path = Path.Combine(root, name); await File.WriteAllTextAsync(path, content); return path; }
    public void Dispose() => Directory.Delete(root, true);

    private sealed class InputSsh(byte[] bytes) : IServerSsh
    {
        internal bool Available = true;
        internal byte[]? DownloadBytes;
        internal int Downloads;
        internal Action? OnDownload;
        internal List<string> Reservations {get;}=[];
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            ct.ThrowIfCancellationRequested();
            if(command.StartsWith("# v8-ci-local-input-read-start",StringComparison.Ordinal))
            {
                Assert.Contains(".input-store.lock",command);
                Assert.Contains("flock -s 7",command);
                Reservations.Add("start");
            }
            if(command.StartsWith("# v8-ci-local-input-read-finish",StringComparison.Ordinal))
                Reservations.Add(command.Contains("'ready",StringComparison.Ordinal)?"ready":"failed");
            return Task.FromResult(new ServerCommandResult(
                command.StartsWith("# v8-ci-local-input-read",StringComparison.Ordinal)||Available?0:1,Hash(bytes)+"\t"+bytes.Length+"\n",""));
        }
        public async Task DownloadAsync(string remotePath, Stream target, CancellationToken ct)
        { Downloads++; Assert.Equal("start",Reservations.LastOrDefault()); OnDownload?.Invoke(); await target.WriteAsync(DownloadBytes ?? bytes, ct); }
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new InvalidOperationException("Must not upload build distributions");
    }
}
