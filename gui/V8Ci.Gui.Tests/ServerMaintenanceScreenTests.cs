using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerMaintenanceScreenTests
{
    [Fact]
    public void EmptyBinarySelectionResolvesExistingReleaseButKeepsUserSelection()
    {
        var root=Directory.CreateTempSubdirectory("server-binary-path-").FullName;
        try
        {
            var windows=Path.Combine(root,"windows");Directory.CreateDirectory(windows);
            var binary=Path.Combine(root,"linux","musl","v8-ci");Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            File.WriteAllText(binary,"fixture");
            Assert.Equal(binary,ServersView.LocalUpdateBinaryPath("",windows));
            Assert.Equal("chosen-file",ServersView.LocalUpdateBinaryPath("chosen-file",windows));
        }
        finally{Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExistingCleanupReflectsItsStateAndKeepsItsScheduleLocked(bool enabled, bool active)
    {
        await Sta.RunAsync(async () =>
        {
            var status = new ServerAutoCleanStatus("existing.timer", enabled, active, "168h", "original-calendar", "next-run");
            var ssh = new InspectSsh(status);
            var view = new ServersView();
            var show = typeof(ServersView).GetMethod("ShowBinaryUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)show.Invoke(view, [new ServerProfile(), ssh, CancellationToken.None])!;
            var panel = Assert.IsType<StackPanel>(view.FindName("ContentPanel"));
            var checkbox = Assert.Single(panel.Children.OfType<CheckBox>());
            Assert.Equal(enabled && active, checkbox.IsChecked);
            Assert.False(checkbox.IsEnabled);
            var retention = panel.Children.OfType<TextBox>().Single(box => box.Text == "7");
            Assert.False(retention.IsEnabled);
            Assert.Contains(panel.Children.OfType<TextBlock>(), text => text.Text.Contains(status.Description));
            Assert.Equal(1, ssh.Calls);
        });
    }

    private sealed class InspectSsh(ServerAutoCleanStatus status) : IServerSsh
    {
        public int Calls { get; private set; }
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            Assert.Contains("# inspect-auto-clean", standardInput);
            Calls++;
            return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new[] { status }), ""));
        }
        public Task UploadAsync(Stream source, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
