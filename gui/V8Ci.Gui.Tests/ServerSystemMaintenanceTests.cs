using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerSystemMaintenanceTests
{
    [Fact]
    public async Task RebootRequiresDifferentBootSessionAndDoesNotRepeatCommand()
    {
        var ssh = new RebootSsh();
        var service = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");
        await service.RebootAsync(null, default, pollInterval: TimeSpan.Zero);
        Assert.Equal(1, ssh.Dispatches);
        Assert.Equal(3, ssh.Probes);
    }

    [Fact]
    public async Task ReconnectToSameBootSessionDoesNotReportSuccess()
    {
        var ssh = new RebootSsh(changeSession: false);
        var service = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");
        await Assert.ThrowsAsync<TimeoutException>(() => service.RebootAsync(null, default,
            pollInterval: TimeSpan.FromMilliseconds(10), waitLimit: TimeSpan.FromMilliseconds(100)));
        Assert.Equal(1, ssh.Dispatches);
        Assert.Equal(0, ssh.DockerChecks);
    }

    private sealed class RebootSsh(bool changeSession = true) : IServerSsh
    {
        public int Dispatches { get; private set; }
        public int Probes { get; private set; }
        public int DockerChecks { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            if (standardInput?.Contains("systemctl --no-block reboot", StringComparison.Ordinal) == true)
            {
                Dispatches++;
                throw new IOException("Connection lost after request");
            }
            if (command.Contains("/proc/1/stat", StringComparison.Ordinal))
            {
                Probes++;
                return Task.FromResult(new ServerCommandResult(0,
                    changeSession && Probes >= 3 ? "100000.2\n" : "100000.1\n", ""));
            }
            Assert.Contains("docker version", command);
            DockerChecks++;
            return Task.FromResult(new ServerCommandResult(0, "29.10.1\n", ""));
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("required", "Required")]
    [InlineData("not-required", "NotRequired")]
    [InlineData("unknown", "Unknown")]
    public async Task PackageResultNeverDispatchesReboot(string marker, string expected)
    {
        var ssh = new PackageSsh(new(0, "v8ci-reboot-status=" + marker + "\n", ""));
        var service = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");
        Assert.Equal(expected, (await service.UpdatePackagesAsync(null, default)).ToString());
        Assert.Equal(1, ssh.Calls);
    }

    [Theory]
    [InlineData(65)]
    [InlineData(69)]
    [InlineData(73)]
    [InlineData(75)]
    [InlineData(77)]
    [InlineData(100)]
    public async Task FailedPackageUpdateCannotReturnSuccessfulRebootStatus(int status)
    {
        var ssh = new PackageSsh(new(status, "v8ci-reboot-status=required\n", ""));
        var service = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdatePackagesAsync(null, default));
        Assert.Equal(1, ssh.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("v8ci-reboot-status=required\nv8ci-reboot-status=not-required\n")]
    public async Task MissingOrAmbiguousCompletionIsAnError(string stdout)
    {
        var service = new ServerMaintenance(new PackageSsh(new(0, stdout, "")), "/usr/local/bin/v8-ci");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdatePackagesAsync(null, default));
    }

    private sealed class PackageSsh(ServerCommandResult result) : IServerSsh
    {
        public int Calls { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            Calls++;
            Assert.Contains("sudo -n", command);
            Assert.NotNull(standardInput);
            Assert.DoesNotContain("systemctl reboot", standardInput);
            Assert.True(timeout > TimeSpan.FromMinutes(5));
            return Task.FromResult(result);
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
