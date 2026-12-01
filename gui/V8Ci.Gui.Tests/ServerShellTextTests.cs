using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerShellTextTests
{
    [Fact]
    public void LinuxCommandsPreserveHeredocTerminatorsOnWindows()
    {
        var command="if true; then\r\ncat <<'END'\r\ncontent\r\nEND\r\nfi\n";
        Assert.Equal("if true; then\ncat <<'END'\ncontent\nEND\nfi\n",ServerSsh.LinuxText(command));
    }
}
