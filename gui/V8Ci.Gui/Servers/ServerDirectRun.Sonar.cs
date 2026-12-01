using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    private sealed record ScannerIdentity(string Context,string Endpoint,string ImageId);
    private async Task<ScannerIdentity> PrepareScannerAsync(JsonObject sonar,CancellationToken ct)
    {
        var result=await ssh.RunAsync("python3 -",ct,PythonParameters(new {binary=profile.BinaryPath,config=profile.DockerConfigPath})+ScannerProbe);
        if(result.ExitCode!=0)throw new IOException("Sonar Scanner не готов. Обновите серверный v8-ci и CI-образ. "+result.Error.Trim());
        ScannerIdentity identity;
        try {identity=JsonSerializer.Deserialize<ScannerIdentity>(result.Output)??throw new JsonException();}
        catch(JsonException error){throw new IOException("Не удалось проверить Sonar Scanner на сервере.",error);}
        if(!Regex.IsMatch(identity.ImageId,@"\Asha256:[0-9a-f]{64}\z")||string.IsNullOrWhiteSpace(identity.Context)||string.IsNullOrWhiteSpace(identity.Endpoint))throw new IOException("Сервер вернул неверную идентичность Sonar Scanner.");
        var scanner=sonar["scanner"] as JsonObject??new JsonObject();sonar["scanner"]=scanner;
        scanner["image"]=SonarScannerDownload.Reference;
        scanner["context"]=identity.Context;
        return identity;
    }
    private const string ScannerProbe="""
# managed-scanner-probe
import subprocess,os
docker=['docker']+(['--config',p['config']] if p['config'] else [])
help=subprocess.run([p['binary'],'run','--help'],capture_output=True,text=True)
if help.returncode!=0 or '--managed-sonar-scanner-image' not in help.stdout:
 raise RuntimeError('Обновите серверный v8-ci: managed Sonar Scanner не поддерживается')
def query(args):
 result=subprocess.run(docker+args,capture_output=True,text=True)
 if result.returncode!=0: raise RuntimeError('Sonar Scanner отсутствует: обновите CI-образ')
 return result.stdout.strip()
context=query(['context','show'])
endpoint=query(['--context',context,'context','inspect','--format','{{.Endpoints.docker.Host}}',context])
image=json.loads(query(['--context',context,'image','inspect','--format','{{json .}}','sonarsource/sonar-scanner-cli:latest']))
if image['Os']!='linux' or image['Architecture']!='amd64': raise RuntimeError('Sonar Scanner должен быть linux/amd64')
print(json.dumps({'Context':context,'Endpoint':endpoint,'ImageId':image['Id']}))
""";
}
