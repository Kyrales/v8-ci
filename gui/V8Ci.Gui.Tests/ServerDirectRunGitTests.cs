using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectRunGitTests
{
    [Fact]
    public async Task SubmissionCapturesLocalBranchAtStartAndPreservesItsHistoricalValue()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-direct-git-").FullName;
        try
        {
            var (service, request, ssh) = await Fixture(root);
            await Git(root, "init", "--initial-branch=feature/source-branch");
            await Git(root, "-c", "user.name=Visual Test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "fixture");
            var commit = await Git(root, "rev-parse", "HEAD");
            var first = await service.StartAsync(request, default);
            Assert.Equal("feature/source-branch", first.Branch);
            Assert.Equal(commit, first.Commit);
            Assert.Equal(first.Branch, first.BranchDisplay);
            var persisted = JsonSerializer.Deserialize<DirectRunSubmission>(ssh.Submission!)!;
            Assert.Equal(first, persisted);
            await Git(root, "switch", "-c", "feature/next-branch");
            var second = await service.StartAsync(request, default);
            Assert.Equal("feature/next-branch", second.Branch);
            Assert.Equal("feature/source-branch", first.Branch);
            await Git(root, "checkout", "--detach", commit);
            var detached = await service.StartAsync(request, default);
            Assert.Null(detached.Branch);
            Assert.Equal(commit, detached.Commit);
            Assert.Equal("Без ветки · " + commit[..8], detached.BranchDisplay);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task OrdinaryDirectoryStillStartsAndOldSubmissionJsonRemainsReadable()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-direct-no-git-").FullName;
        try
        {
            var (service, request, _) = await Fixture(root);
            var submission = await service.StartAsync(request, default);
            Assert.Null(submission.Branch);
            Assert.Null(submission.Commit);
            Assert.Equal("Ветка не сохранена", submission.BranchDisplay);
            var old = JsonSerializer.Deserialize<DirectRunSubmission>("""{"Id":"old","Root":"/srv/old","ConfigurationPath":"/srv/old/config.json","Pipeline":"ci","Profile":"file"}""")!;
            Assert.Null(old.Branch);
            Assert.Null(old.Commit);
            Assert.Equal("Ветка не сохранена", old.BranchDisplay);
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task<(ServerDirectRun Service, DirectRunRequest Request, FakeSsh Ssh)> Fixture(string root)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: EDT\n");
        var config = Path.Combine(root, "v8ci.yaml");
        await File.WriteAllTextAsync(config, "profiles: {file: {executor: {type: local}}}\npipelines: {ci: [v8.prepare]}\n");
        var ssh = new FakeSsh();
        return (new(ssh, new ServerProfile(), root), new(root, config, "ci", "file", null, new Dictionary<string, string>(), "ci:ready"), ssh);
    }

    private static async Task<string> Git(string root, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(process.ExitCode == 0, await error);
        return (await output).Trim();
    }

    private sealed class FakeSsh : IServerSsh
    {
        public string? Submission { get; private set; }
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            var hash = "sha256:" + new string('a', 64);
            if (command.Contains("image ls --digests")) return Task.FromResult(new ServerCommandResult(0, "ci\tready\t" + hash + "\t<none>", ""));
            if (command.Contains("label=v8-ci.runtime")) return Task.FromResult(new ServerCommandResult(0, hash, ""));
            if (standardInput?.Contains("def allocate(") == true)
            {
                using var encoded = JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                using var payload = JsonDocument.Parse(encoded.RootElement.GetString()!);
                return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(payload.RootElement.GetProperty("home").GetString()+"/project/2026-12-04_12-00-00"),""));
            }
            if (standardInput?.Contains("tarfile.open") == true)
            {
                using var encoded = JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                using var payload = JsonDocument.Parse(encoded.RootElement.GetString()!);
                Submission = payload.RootElement.GetProperty("submission").GetRawText();
            }
            return Task.FromResult(new ServerCommandResult(0, "started", ""));
        }
        public Task UploadAsync(Stream source, string path, CancellationToken ct) => Task.CompletedTask;
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
