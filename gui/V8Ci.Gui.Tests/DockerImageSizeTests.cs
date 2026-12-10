using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class DockerImageSizeTests
{
    [Theory]
    [InlineData("11.8GB",11800000000L)]
    [InlineData(" 1.5 kB ",1500L)]
    [InlineData("2MiB",2097152L)]
    [InlineData("0B",0L)]
    [InlineData("unknown",null)]
    [InlineData(null,null)]
    [InlineData("-1GB",null)]
    [InlineData("99999999999999999999999999PB",null)]
    public void ListedSizeUnitsAreParsedWithoutInspectFallback(string? text,long? expected)
        => Assert.Equal(expected,DockerImageSize.Parse(text));
}
