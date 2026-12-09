using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class ServerImageTransferTests
{
    private static readonly Guid Delivery = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Build = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly string ImageId = "sha256:" + new string('a', 64);
    private static readonly string RunnerHash = new('b', 64);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedOriginalBuildIdentityIsVerifiedBeforeAndAfterFinalization(bool finalized)
    {
        var ssh = new ReceiptSsh { Finalized = finalized };
        var service = new ServerImageBuild(ssh, new() { Registry = "local", ImageRepository = "project" });
        var state = await service.GetStatusAsync(Delivery, default);
        Assert.True(state!.Verified);
        Assert.Contains(ssh.Commands, command => command.Contains(ImageId + " " + Build.ToString("N")));
        Assert.DoesNotContain(ssh.Commands, command => command.Contains(ImageId + " " + Delivery.ToString("N")));
    }

    [Fact]
    public async Task ReceiptFromDifferentDeliveryCannotValidateCandidate()
    {
        var ssh = new ReceiptSsh { ReceiptDelivery = Guid.NewGuid() };
        var service = new ServerImageBuild(ssh, new() { Registry = "local", ImageRepository = "project" });
        await Assert.ThrowsAsync<IOException>(() => service.GetStatusAsync(Delivery, default));
    }

    [Fact]
    public async Task ImportedFinalizerPreservesOriginalLabelAndChecksRemoteEngine()
    {
        var ssh = new ReceiptSsh();
        var service = new ServerImageBuild(ssh, new() { Registry = "local", ImageRepository = "project" });
        var candidate = (await service.GetStatusAsync(Delivery, default))!;
        var result = await service.FinalizeAsync(candidate, new(), default);
        Assert.True(result.Verified);
        Assert.True(ssh.Finalized);
        var finalize = Assert.Single(ssh.Commands, command => command.Contains("publication_started="));
        Assert.Contains(ImageId + " " + Build.ToString("N"), finalize);
        Assert.Contains("remote-engine", finalize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportUsesTemporaryTagAndSkipsStreamForExactExistingId(bool alreadyPresent)
    {
        var profile = new ServerProfile { Registry = "local", ImageRepository = "project", Host = "192.0.2.10" };
        var ssh = new ImportSsh { AlreadyPresent = alreadyPresent };
        var service = new ServerImageBuild(ssh, profile);
        var desktop = new LocalDesktopInfo(new("desktop-linux", "endpoint", "fingerprint"), "local-engine", "version");
        var artifact = new LocalServerImageArtifact(Build, desktop, new("local/project:ready", ImageId, 1, "desktop-linux", "endpoint", "fingerprint"),
            new() { RunnerVersion = "0.11.3", RunnerSha256 = RunnerHash }, "fingerprint");
        var checkpoint = new LocalServerImageCheckpoint(Delivery, new("project", Path.Combine(Path.GetTempPath(),"v8ci.yaml")),
            profile.Host, profile.Port, profile.Username, profile.HostKeyFingerprint, null, "remote-engine", artifact, "ready");
        var sends = 0;
        var state = await service.ImportLocalAsync(checkpoint, (tag, command, ct) =>
        {
            sends++;
            Assert.Equal("local/project:" + Delivery.ToString("N"), tag);
            Assert.DoesNotContain("docker image save", command);
            Assert.DoesNotContain(".tar", command);
            Assert.Contains("image load", command);
            ssh.Loaded = true;
            return Task.CompletedTask;
        }, null, default);
        Assert.Equal(alreadyPresent ? 0 : 1, sends);
        Assert.True(state.Verified);
        Assert.Equal("local/project:" + Delivery.ToString("N"), state.Reference);
        Assert.All(ssh.Uploads, path => Assert.DoesNotContain("/context/", path));
    }

    [Fact]
    public async Task CompletedImportRecoveryCleanupRemovesUntaggedOldRemoteImage()
    {
        var previousId = "sha256:" + new string('c', 64);
        var profile = new ServerProfile { Registry = "local", ImageRepository = "project", Host = "192.0.2.10" };
        var ssh = new ReceiptSsh { Finalized = true, PreviousImageId = previousId, TargetCaptured = true };
        var service = new ServerImageBuild(ssh, profile);
        var desktop = new LocalDesktopInfo(new("desktop-linux", "endpoint", "fingerprint"), "local-engine", "version");
        var artifact = new LocalServerImageArtifact(Build, desktop, new("local/project:8.5.1.1522_no-edt_dt", ImageId, 1, "desktop-linux", "endpoint", "fingerprint"),
            new() { TargetRepository = "local/project", PlatformVersion = "8.5.1.1522", Edt = null, RunnerVersion = "0.11.3", RunnerSha256 = RunnerHash }, "fingerprint");
        var checkpoint = new LocalServerImageCheckpoint(Delivery, new("project", Path.Combine(Path.GetTempPath(), "v8ci.yaml")),
            profile.Host, profile.Port, profile.Username, profile.HostKeyFingerprint, null, "remote-engine", artifact, "ready")
        { RemoteTargetCaptured = true, PreviousRemoteImageId = previousId };
        var state = await service.ImportLocalAsync(checkpoint, (_, _, _) => Task.CompletedTask, null, default);
        Assert.True(state.Verified);
        var cleanup = Assert.Single(ssh.Commands, command => command.Contains("# v8-ci-completed-import-cleanup"));
        Assert.Contains("{{if .RepoTags}}{{len .RepoTags}}{{else}}0{{end}}", cleanup);
        Assert.Contains("image rm --no-prune -- \"$old\"", cleanup);
    }

    private sealed class ImportSsh : IServerSsh
    {
        internal bool AlreadyPresent;
        internal bool Loaded;
        internal List<string> Uploads = [];
        private bool scanner;
        private string receipt = "";
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            var script = standardInput ?? command;
            var code = 0; var output = "";
            if (script.Contains("# v8-ci-transfer-engine")) output = "{\"ID\":\"remote-engine\",\"OSType\":\"linux\",\"Architecture\":\"x86_64\"}";
            else if (script.Contains("# v8-ci-component-storage-probe")) output = "/srv\t99999999999\n/var/lib/docker\t99999999999\n";
            else if (script.Contains("# v8-ci-local-image-probe")) code = AlreadyPresent || Loaded ? 0 : 44;
            else if (script.Contains("# v8-ci-import-receipt")) output = receipt;
            else if (script.Contains("# v8-ci-transfer-scanner")) scanner = true;
            else if (script.Contains("# v8-ci-transfer-record"))
                receipt = JsonSerializer.Serialize(new ImportedCiImage(Delivery, Build, ImageId, null, "0.11.3", RunnerHash, "remote-engine"));
            else if (script.Contains("head -c 2048 -- \"$op/reference\""))
            {
                if (!scanner) code = 44;
                else output = $"local/project:{Delivery:N}\nsucceeded\timported\t{ImageId}\t-\t-\t0.11.3\t{RunnerHash}\n";
            }
            return Task.FromResult(new ServerCommandResult(code, output, ""));
        }
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) { Uploads.Add(remotePath); return Task.CompletedTask; }
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new InvalidOperationException("No build input downloads during delivery");
    }

    private sealed class ReceiptSsh : IServerSsh
    {
        internal bool Finalized;
        internal bool TargetCaptured;
        internal string? PreviousImageId;
        internal Guid ReceiptDelivery = Delivery;
        internal List<string> Commands = [];
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            var script = standardInput ?? command;
            Commands.Add(script);
            string output;
            if (script.Contains("# v8-ci-transfer-engine"))
                output = "{\"ID\":\"remote-engine\",\"OSType\":\"linux\",\"Architecture\":\"x86_64\"}";
            else if (script.Contains("# v8-ci-import-receipt"))
                output = JsonSerializer.Serialize(new ImportedCiImage(ReceiptDelivery, Build, ImageId, null, "0.11.3", RunnerHash, "remote-engine")
                { TargetCaptured = TargetCaptured, PreviousImageId = PreviousImageId, FinalReference = TargetCaptured ? "local/project:8.5.1.1522_no-edt_dt" : null });
            else if (script.Contains("publication_started=")) { Finalized = true; output = "published\n"; }
            else if (script.Contains("head -c 2048 -- \"$op/reference\""))
                output = $"local/project:{(Finalized ? "8.5.1.1522_no-edt_dt" : Delivery.ToString("N"))}\nsucceeded\t{(Finalized ? "complete" : "imported")}\t{ImageId}\t-\t-\t0.11.3\t{RunnerHash}\n";
            else output = "";
            return Task.FromResult(new ServerCommandResult(0, output, ""));
        }
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotImplementedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotImplementedException();
    }
}
