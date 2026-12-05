using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

internal static class ImageCompatibility
{
    internal static bool RequiresEdt(DocumentSet documents) => RunnerSourceRequirements.Read(documents).RequiresEdt;

    private const string EdtPresent = "test -x /opt/1C/1CE/components/1cedt/1cedt || command -v 1cedtcli >/dev/null 2>&1";

    internal static string Script(bool edt, bool reportOptionalEdt = false) => ("""
        if ! command -v v8-runner >/dev/null 2>&1; then echo V8CI_INCOMPATIBLE:runner-missing; exit 0; fi
        if ! v8-runner --version >/dev/null 2>&1; then echo V8CI_INCOMPATIBLE:runner-broken; exit 0; fi
        found=0; for file in /opt/1cv8/x86_64/*/1cv8; do if test -x "$file"; then found=1; break; fi; done
        if test "$found" = 0 && ! command -v 1cv8 >/dev/null 2>&1; then echo V8CI_INCOMPATIBLE:platform-missing; exit 0; fi
        """ + (edt || reportOptionalEdt
            ? "\nif " + EdtPresent + "; then echo V8CI_EDT_PRESENT" +
                (edt ? "; else echo V8CI_INCOMPATIBLE:edt-missing; exit 0" : "") + "; fi"
            : "") +
        "\necho V8CI_COMPATIBLE").ReplaceLineEndings("\n");

    internal static void ValidateMetadata(string json,string id)
    {
        try
        {
            using var document=JsonDocument.Parse(json);var row=document.RootElement;
            string Value(string key)=>row.ValueKind==JsonValueKind.Object&&row.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String
                ?value.GetString()!:throw new IOException("Не удалось проверить образ: Docker вернул неполные сведения.");
            if(Value("Id")!=id)throw new IOException("Образ изменился. Обновите список.");
            if(Value("Os")!="linux"||Value("Architecture")!="amd64")
                throw new InvalidOperationException("Образ не подходит: требуется Linux amd64.");
        }
        catch(JsonException error){throw new IOException("Не удалось проверить образ: Docker вернул некорректные сведения.",error);}
    }
    internal static void ValidateOutput(string output)
    {
        var lines=output.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var error=lines.FirstOrDefault(line=>line.StartsWith("V8CI_INCOMPATIBLE:",StringComparison.Ordinal));
        if(error is not null)throw new InvalidOperationException("Образ не подходит: "+(error[18..] switch
        {
            "runner-missing"=>"отсутствует v8-runner.","runner-broken"=>"v8-runner не запускается.",
            "platform-missing"=>"отсутствует платформа 1С.","edt-missing"=>"для EDT-исходников проекта требуется EDT.",
            _=>"не подтверждены необходимые компоненты."
        }));
        if(!lines.Contains("V8CI_COMPATIBLE"))throw new IOException("Не удалось проверить образ: проверка не вернула результат. Рабочий образ не изменён.");
    }
    private static void ValidateId(string id)
    {
        if(!Regex.IsMatch(id,@"\Asha256:[a-f0-9]{64}\z"))throw new IOException("Не подтверждён ID образа.");
    }
    internal static async Task CheckLocalAsync(string executable,OperationSnapshot owner,string context,string id,bool edt,CancellationToken ct)
    {
        ValidateId(id);
        var runtime=new DockerRuntime(executable){ProbeTimeout=TimeSpan.FromSeconds(30)};
        ValidateMetadata(await runtime.ProbeAsync(owner,["--context",context,"image","inspect",id,"--format",DockerClient.ComponentFormat],ct),id);
        var name="v8-ci-image-check-"+Guid.NewGuid().ToString("N");
        try
        {
            var output=await runtime.ProbeAsync(owner,["--context",context,"run","--rm","--pull=never","--name",name,"--network","none",
                "--read-only","--tmpfs","/tmp:rw","--cap-drop","ALL","--security-opt","no-new-privileges","--entrypoint","/bin/sh",id,"-c",Script(edt)],ct);
            ValidateOutput(output);
        }
        finally
        {
            try{await runtime.ProbeAsync(owner,["--context",context,"rm","-f",name],CancellationToken.None);}catch(Exception error)when(error is IOException or TimeoutException){}
        }
    }
    internal static async Task<bool> CheckRemoteAsync(IServerSsh ssh,string id,bool edt,CancellationToken ct,string? dockerConfigPath=null)
    {
        ValidateId(id);
        var docker = ServerRegistry.DockerCommand(dockerConfigPath);
        var metadata=await ssh.RunAsync(docker+" image inspect --format "+ServerSsh.Quote(DockerClient.ComponentFormat)+" -- "+ServerSsh.Quote(id),ct,timeout:TimeSpan.FromSeconds(30));
        if(metadata.ExitCode!=0)throw new IOException("Не удалось проверить образ: Docker на сервере не подтвердил его наличие.");
        ValidateMetadata(metadata.Output,id);
        var name="v8-ci-image-check-"+Guid.NewGuid().ToString("N");
        try
        {
            var result=await ssh.RunAsync(docker+" run --rm --pull=never --name "+ServerSsh.Quote(name)+
                " --network none --read-only --tmpfs /tmp:rw --cap-drop ALL --security-opt no-new-privileges --entrypoint /bin/sh "+
                ServerSsh.Quote(id)+" -c "+ServerSsh.Quote(Script(edt, reportOptionalEdt: true)),ct,timeout:TimeSpan.FromSeconds(30));
            if(result.ExitCode!=0)throw new IOException("Не удалось выполнить проверку образа на сервере. Рабочий образ не изменён.");
            ValidateOutput(result.Output);
            return edt || result.Output.Split(['\r','\n'], StringSplitOptions.TrimEntries).Contains("V8CI_EDT_PRESENT");
        }
        finally
        {
            try{await ssh.RunAsync(docker+" rm -f -- "+ServerSsh.Quote(name),CancellationToken.None,timeout:TimeSpan.FromSeconds(10));}
            catch(Exception error)when(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException){}
        }
    }
}
