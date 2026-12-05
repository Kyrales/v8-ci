using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal async Task<bool> IsOfflineImageReadyAsync(OfflineSystemBuild definition,bool baseOnly,CancellationToken ct)
    {
        var result=await ssh.RunAsync("# v8-ci-offline-probe "+(baseOnly?"base":"system")+"\n"+definition.ProbeScript(docker,baseOnly),ct,timeout:TimeSpan.FromMinutes(2));
        if(result.ExitCode==44)return false;
        if(result.ExitCode!=0||!Hash.IsMatch(result.Output.Trim()))throw new IOException("Не удалось проверить подготовленный системный образ на сервере.");
        return true;
    }

    internal async Task<string> StageOfflineSystemAsync(OfflineImageBundle bundle,OfflineSystemBuild definition,bool baseReady,string operation,
        CancellationToken ct,IProgress<RemoteImageTransferProgress>? transfers,IProgress<string>? progress)
    {
        progress?.Report("Проверка файлов на сервере");
        var system=operation+"/system";
        var directories=bundle.Files.Where(file=>!baseReady||!profile.DoNotStoreSystemDistributions||file.Component!="01_AstraLinux")
            .Select(file=>system+"/"+file.Component).Append(system).Distinct().OrderBy(path=>path.Length).ToArray();
        await RequireAsync("umask 077; "+string.Join(" && ",directories.Select(path=>
            $"test \"$(realpath -m -- {Quote(path)})\" = {Quote(path)} && mkdir -p -- {Quote(path)} && test \"$(realpath -e -- {Quote(path)})\" = {Quote(path)}")),
            "Не удалось создать закрытый каталог системного набора.",ct);
        var selected=bundle.Files.Where(file=>!baseReady||!profile.DoNotStoreSystemDistributions||file.Component!="01_AstraLinux").ToArray();
        var reusable=await ReuseSystemSourcesAsync(operation,definition,selected,ct);
        var checksums=new StringBuilder();
        foreach(var file in bundle.Files.Where(file=>!baseReady||!profile.DoNotStoreSystemDistributions||file.Component!="01_AstraLinux"))
        {
            // Paths originate in the validated built-in component catalog, never a remote archive.
            if(file.RelativePath!=file.Component+"/"+Path.GetFileName(file.LocalPath))throw new IOException("Неверный путь компонента системного набора.");
            if(!reusable.Contains(file.RelativePath))
            {
                if(bundle.ServerSourcesOnly)throw new IOException("Сохранённый системный источник больше недоступен. Повторите подготовку.");
                SeedPreparation.RequireRegular(file.LocalPath);
                await using var source=File.OpenRead(file.LocalPath);
                await StageUploadAsync(source,file.RelativePath,system+"/"+file.RelativePath,ct,transfers,progress);
            }
            checksums.Append(file.Sha256).Append("  ").Append(file.RelativePath).Append('\n');
        }
        var recipe=DockerRecipeTemplate.Render("offline-system.Dockerfile",new Dictionary<string,string>
            {["BASE_REFERENCE"]=definition.BaseReference,["RECIPE_REVISION"]=definition.Revision},false);
        using(var source=new MemoryStream(Encoding.UTF8.GetBytes(recipe)))
            await StageUploadAsync(source,"Системный рецепт",system+"/Dockerfile",ct,transfers,progress);
        checksums.Append(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipe)))).Append("  Dockerfile\n");
        var bytes=Encoding.UTF8.GetBytes(checksums.ToString());
        using(var source=new MemoryStream(bytes))await StageUploadAsync(source,"Состав системного набора",system+"/.checksums",ct,transfers,progress);
        var checksum=Convert.ToHexStringLower(SHA256.HashData(bytes));
        await RequireAsync("(cd "+Quote(system)+"; test \"$(sha256sum .checksums | cut -d' ' -f1)\" = "+Quote(checksum)+" && sha256sum -c .checksums)",
            "Не совпадают контрольные суммы системного набора.",ct);
        if(!profile.DoNotStoreSystemDistributions)
        {
            var result=await ssh.RunAsync(SystemStorageScript(root,operation,definition.Revision,"publish",bundle.Files,bundle),
                ct,timeout:TimeSpan.FromMinutes(10));
            if(result.ExitCode!=0)
                throw new IOException("Не удалось сохранить общие системные источники: "+result.Error);
        }
        return checksum;
    }
}
