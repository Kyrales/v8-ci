using System.IO;
using System.Text;
using System.Text.Json;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal static string ScannerWorkerSource=>Docker.DockerRecipeTemplate.Render("sonar-scanner-worker.py",new Dictionary<string,string>(),false);
    internal static string ScannerWorkerScript(RegistryImageMetadata? metadata)=>"stage=sonar-scanner; state running\npython3 scanner.py scanner.json\n";

    private async Task<bool> IsScannerInstalledAsync(RegistryImageMetadata metadata,CancellationToken ct)
    {
        var result=await ssh.RunAsync($"# v8-ci-scanner-probe\nset -e\nids=$({docker} image ls --quiet --no-trunc)\nfor candidate in {Quote(SonarScannerDownload.Reference)} $ids; do {docker} image inspect --format '{{{{json .}}}}' -- \"$candidate\" 2>/dev/null || true; done",ct);
        if(result.ExitCode!=0)return false;
        foreach(var line in result.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries))try
        {
            using var image=JsonDocument.Parse(line);
            if(image.RootElement.GetProperty("Os").GetString()=="linux"&&image.RootElement.GetProperty("Architecture").GetString()=="amd64"&&
                image.RootElement.GetProperty("RootFS").GetProperty("Layers").EnumerateArray().Select(value=>value.GetString()).SequenceEqual(metadata.RootFsDiffIds)&&
                RegistryImageMetadata.RuntimeMatches(metadata.RuntimeConfig,image.RootElement.GetProperty("Config")))return true;
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or KeyNotFoundException){}
        return false;
    }

    private async Task StageScannerAsync(RegistryImageBundle? bundle,string operation,CancellationToken ct,
        IProgress<RemoteImageTransferProgress>? transfers,IProgress<string>? progress,bool checkStorage=false)
    {
        var metadata=bundle?.Metadata;
        string? archive=null;
        if(bundle is not null)
        {
            // Probe before archive staging, even when the system image is already cached.
            var installed=await IsScannerInstalledAsync(metadata!,ct);
            if(!installed)
            {
                if(bundle.ArchivePath.Length==0)throw new IOException("Sonar Scanner изменился после проверки. Повторите обновление CI-образа.");
                archive=operation+"/scanner.tar";
                await using var input=File.OpenRead(bundle.ArchivePath);
                await StageCachedAsync(input,"06_SonarScanner",archive,ct,transfers,progress);
            }
            else progress?.Report("Sonar Scanner: уже подготовлен");
        }
        await UploadTextAsync(ScannerWorkerSource,operation+"/scanner.py",ct);
        await UploadTextAsync(JsonSerializer.Serialize(new {Docker=docker,Reference=SonarScannerDownload.Reference,Archive=archive,Metadata=metadata,CheckStorage=checkStorage}),operation+"/scanner.json",ct);
    }
}
