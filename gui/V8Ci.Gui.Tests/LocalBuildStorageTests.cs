using System.IO;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class LocalBuildStorageTests
{
    [Fact]
    public void DockerFreeSpaceUsesAvailableBlocksNotVirtualFilesystemSize()
    {
        var bytes=LocalBuildStorage.AvailableFromDf("Filesystem 1024-blocks Used Available Capacity Mounted on\noverlay 1000000000 999990000 10000 99% /\n");
        Assert.Equal(10000L*1024,bytes);
    }
    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("overlay 100 10 -20 /\n")]
    public void MissingOrInvalidDiskProbeIsActionable(string response)
        =>Assert.Throws<IOException>(()=>LocalBuildStorage.AvailableFromDf(response));
}
