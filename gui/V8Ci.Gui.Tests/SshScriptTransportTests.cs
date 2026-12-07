using V8Ci.Gui.Servers;
namespace V8Ci.Gui.Tests;
public sealed class SshScriptTransportTests
{
    [Fact]
    public void LargeOfflineScriptUsesStdinInsteadOfSingleExecPacket()
    {
        var script="# manifest\r\n"+new string('x',100_000)+"\r\n";
        var request=ServerSsh.PrepareScriptTransport(script,null);
        Assert.Equal("bash -s",request.Command);
        Assert.Equal(script.Replace("\r\n","\n"),request.StandardInput);
    }
    [Fact]
    public void NormalCommandsAndSeparateInputPreserveTheirProtocol()
    {
        Assert.Equal(("python3 -", "print(1)"),ServerSsh.PrepareScriptTransport("python3 -","print(1)"));
        Assert.Equal(("printf ok",(string?)null),ServerSsh.PrepareScriptTransport("printf ok",null));
    }
}
