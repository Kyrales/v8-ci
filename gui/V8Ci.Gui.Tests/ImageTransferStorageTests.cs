using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ImageTransferStorageTests
{
    private const long GiB=1L<<30;
    private static string Id(char value)=>"sha256:"+new string(value,64);
    private static ImageLayer[] Layers=>[new(Id('a'),6*GiB),new(Id('b'),3*GiB),new(Id('c'),GiB)];

    [Theory]
    [InlineData("ab",11.5)]
    [InlineData("abc",10.5)]
    [InlineData("axc",14.5)]
    [InlineData("",20.5)]
    public async Task ReservesOnlyMissingLayersAndTheirImportMargin(string existing,double requiredGiB)
    {
        var ssh=new StorageSsh(JsonSerializer.Serialize(existing.Select(Id)));
        var result=await new ServerImageBuild(ssh,new()).CheckTransferStorageAsync(10*GiB,Layers,default);
        Assert.Equal((long)(requiredGiB*GiB),result.RequiredBytes);
        Assert.Contains("слои",result.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingMetadataUsesAnExplicitApproximateEstimate(bool serverFailure)
    {
        var ssh=new StorageSsh("invalid",serverFailure?1:0);
        var result=await new ServerImageBuild(ssh,new()).CheckTransferStorageAsync(10*GiB,serverFailure?Layers:null,default);
        Assert.Equal(20*GiB,result.RequiredBytes);
        Assert.Contains("Приблизительная оценка",result.Detail);
    }

    [Fact]
    public async Task InsufficientSpaceReportsAvailableAndRequiredBytes()
    {
        var ssh=new StorageSsh(JsonSerializer.Serialize(new[]{Id('a'),Id('b')}),available:GiB);
        var error=await Assert.ThrowsAsync<IOException>(()=>new ServerImageBuild(ssh,new()).CheckTransferStorageAsync(10*GiB,Layers,default));
        Assert.Contains("свободно 1",error.Message,StringComparison.OrdinalIgnoreCase);
        Assert.Contains("требуется ориентировочно 11",error.Message);
        Assert.Contains("Недостающие слои",error.Message);
    }

    [Fact]
    public void LocalLayerMetadataUsesRawHistoryBytesAndRejectsAmbiguousMapping()
    {
        var inspect=JsonSerializer.Serialize(new{Id=Id('d'),Size=10*GiB,RootFS=new{Layers=Layers.Select(item=>item.DiffId)}});
        var history=JsonSerializer.Serialize(new[]{new{Size=0L},new{Size=GiB},new{Size=3*GiB},new{Size=0L},new{Size=6*GiB}});
        Assert.Equal(Layers,LocalImageLayers.Parse(inspect,history,Id('d')));
        Assert.Null(LocalImageLayers.Parse(inspect,"[{\"Size\":1}]",Id('d')));
        Assert.Null(LocalImageLayers.Parse(inspect,history,Id('e')));
    }

    private sealed class StorageSsh(string inventory,int exit=0,long available=100*GiB):IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if((standardInput??command).Contains("# v8-ci-transfer-layer-inventory"))return Task.FromResult(new ServerCommandResult(exit,inventory,""));
            Assert.Contains("# v8-ci-component-storage-probe",command);
            return Task.FromResult(new ServerCommandResult(0,$"/var/lib/docker\t{available}\n",""));
        }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
