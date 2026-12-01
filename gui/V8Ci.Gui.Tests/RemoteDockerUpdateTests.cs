using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteDockerUpdateTests
{
    [Fact]
    public async Task ConfirmationIsRequiredBeforeConnecting()
    {
        var ssh = new UpdateSsh();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintenance(ssh).UpdateDockerAsync(false, default));
        Assert.Equal(0, ssh.Calls);
    }

    [Theory]
    [InlineData("arch\n\nArch Linux")]
    [InlineData("debian\nbullseye\nDebian 11")]
    public async Task UnsupportedOperatingSystemCannotRunUpdate(string os)
    {
        var ssh = new UpdateSsh { Os = os };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintenance(ssh).UpdateDockerAsync(true, default));
        Assert.Null(ssh.Script);
    }

    [Theory]
    [InlineData("На сервере работают контейнеры.")]
    [InlineData("Выполняется сборка CI-образа v8-ci.")]
    [InlineData("Автоматически обновляется только Docker CE.")]
    [InlineData("Could not get lock /var/lib/dpkg/lock-frontend")]
    public async Task RemoteSafetyFailureIsReportedWithoutRetryingUpdate(string message)
    {
        var ssh = new UpdateSsh { UpdateResult = new(75, "", message) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Maintenance(ssh).UpdateDockerAsync(true, default));
        Assert.Contains(message, error.Message);
        Assert.Equal(1, ssh.Updates);
    }

    [Fact]
    public async Task RunningDockerIsUpgradedAndInspectedAgain()
    {
        var ssh = new UpdateSsh { AfterVersion = "29.1.1" };
        var result = await Maintenance(ssh).UpdateDockerAsync(true, default);
        Assert.Equal("29.1.1", result.DockerVersion);
        Assert.Contains("28.2.2 → 29.1.1", result.Message);
        Assert.Equal(1, ssh.Updates);
        Assert.Equal(TimeSpan.FromMinutes(15), ssh.UpdateTimeout);
        Assert.Contains("sudo -n sh -s", ssh.UpdateCommand);
        var script = Assert.IsType<string>(ssh.Script);
        Assert.Contains("docker ps -q", script);
        Assert.Contains("-name worker.lock -o -name finalize.lock", script);
        Assert.Contains("flock -n \"$lock\" -c true", script);
        Assert.Contains("exec 9>/run/v8-ci-docker-update.lock\nchmod 0644 /run/v8-ci-docker-update.lock", script);
        Assert.Contains("shared read lock", script);
        Assert.True(script.IndexOf("flock -n 9", StringComparison.Ordinal) < script.IndexOf("check_idle\napt-get", StringComparison.Ordinal));
        Assert.DoesNotContain("rm ", script);
        Assert.True(script.IndexOf("check_idle\napt-get", StringComparison.Ordinal) >= 0);
        Assert.Contains("check_idle\n# apt itself", script);
        Assert.Contains("--no-remove --only-upgrade", script);
        Assert.Contains("APT::Update::Error-Mode=any", script);
        Assert.Contains("https://download.docker.com/linux/$ID", script);
        Assert.Contains("dpkg --compare-versions", script);
        Assert.Contains("\"$version\" = \"$engine_version\"", script);
        Assert.DoesNotContain("docker stop", script);
        Assert.DoesNotContain("apt-get remove", script);
        Assert.DoesNotContain("systemctl stop", script);
    }

    [Fact]
    public async Task AlreadyCurrentVersionStillChecksPackages()
    {
        var ssh = new UpdateSsh();
        var result = await Maintenance(ssh).UpdateDockerAsync(true, default);
        Assert.Equal(1, ssh.Updates);
        Assert.Equal("28.2.2", result.DockerVersion);
        Assert.Contains("Пакеты Docker проверены", result.Message);
    }

    [Fact]
    public async Task UnavailableEngineAfterUpdateCannotBeReportedAsSuccess()
    {
        var ssh = new UpdateSsh { AfterVersion = null };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Maintenance(ssh).UpdateDockerAsync(true, default));
        Assert.Equal(1, ssh.Updates);
    }

    private static ServerMaintenance Maintenance(UpdateSsh ssh) => new(ssh, "/usr/local/bin/v8-ci");

    private sealed class UpdateSsh : IServerSsh
    {
        public int Calls { get; private set; }
        public int Updates { get; private set; }
        public string? Script { get; private set; }
        public string? UpdateCommand { get; private set; }
        public TimeSpan? UpdateTimeout { get; private set; }
        public string Os { get; init; } = "ubuntu\nnoble\nUbuntu 24.04";
        public string? AfterVersion { get; init; } = "28.2.2";
        public ServerCommandResult UpdateResult { get; init; } = new(0, "", "");

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null,
            TimeSpan? timeout = null)
        {
            Calls++;
            ServerCommandResult result;
            if (standardInput is not null)
            {
                Updates++;
                Script = standardInput;
                UpdateCommand = command;
                UpdateTimeout = timeout;
                result = UpdateResult;
            }
            else if (command.Contains("docker version", StringComparison.Ordinal))
                result = Updates == 0 ? new(0, "28.2.2", "") : AfterVersion is { } version ? new(0, version, "")
                    : new(1, "", "Cannot connect to the Docker daemon");
            else if (command.Contains("VERSION_CODENAME", StringComparison.Ordinal)) result = new(0, Os, "");
            else if (command.Contains("--version", StringComparison.Ordinal)) result = new(0, "v8-ci 0.1.23", "");
            else throw new InvalidOperationException(command);
            return Task.FromResult(result);
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
