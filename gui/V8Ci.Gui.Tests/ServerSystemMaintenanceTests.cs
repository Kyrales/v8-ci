using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerSystemMaintenanceTests
{
    [Theory]
    [InlineData("required", false)]
    [InlineData("required", true)]
    [InlineData("not-required", false)]
    public async Task PackageDialogRequiresConsentBeforeReboot(string marker, bool confirmReboot)
    {
        await Sta.RunAsync(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var profile = new ServerProfile { Host = "test-host", BinaryPath = "/usr/local/bin/v8-ci" };
            var ssh = new DialogSsh();
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var observer = ObserveAsync();
                await view.RunSystemMaintenanceDialogAsync(profile, ssh, timeout.Token, update: true, () => true);
                await observer;
                Assert.Equal(confirmReboot ? 1 : 0, ssh.Reboots);
            }
            finally { owner.Close(); }

            async Task ObserveAsync()
            {
                Window? dialog = null;
                try
                {
                    while (dialog is null)
                    {
                        await Task.Delay(20, timeout.Token);
                        dialog = owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible);
                    }
                    var panel = Assert.IsType<StackPanel>(dialog.Content);
                    void Click(string text) => Assert.Single(panel.Children.OfType<Panel>()
                        .SelectMany(row => row.Children.OfType<Button>()), button => Equals(button.Content, text))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    bool Shows(string text) => panel.Children.OfType<TextBlock>().Any(label => label.Text == text);

                    Click("Продолжить");
                    Assert.Single(panel.Children.OfType<ProgressBar>());
                    dialog.Close();
                    Assert.True(dialog.IsVisible);
                    Assert.Equal(0, ssh.Reboots);
                    ssh.Packages.SetResult(new(0, "v8ci-reboot-status=" + marker + "\n", ""));

                    var expected = marker == "required" ? "Требуется перезагрузка сервера" : "Результат операции";
                    while (!Shows(expected))
                        await Task.Delay(20, timeout.Token);
                    Assert.Equal(0, ssh.Reboots);
                    if (confirmReboot)
                    {
                        Click("Перезагрузить сервер");
                        while (!Shows("Результат операции"))
                            await Task.Delay(20, timeout.Token);
                        Assert.True(Shows("Новая загрузка сервера и работа Docker подтверждены."));
                    }
                    else if (marker == "not-required")
                    {
                        Assert.True(Shows("Пакеты обновлены. Перезагрузка не требуется."));
                    }
                }
                finally
                {
                    ssh.Packages.TrySetCanceled();
                    dialog?.Close();
                }
            }
        });
    }

    private sealed class DialogSsh : IServerSsh
    {
        internal TaskCompletionSource<ServerCommandResult> Packages { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reboots { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            if (standardInput?.Contains("systemctl --no-block reboot", StringComparison.Ordinal) == true)
            {
                Reboots++;
                return Task.FromResult(new ServerCommandResult(0, "", ""));
            }
            if (standardInput is not null)
                return Packages.Task.WaitAsync(ct);
            if (command.Contains("/proc/1/stat", StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(0, "100000." + (Reboots + 1), ""));
            Assert.Contains("docker version", command);
            return Task.FromResult(new ServerCommandResult(0, "29.10.2", ""));
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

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
