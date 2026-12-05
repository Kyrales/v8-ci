using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal const string SoftwareStorageScope="v8-ci-software-v1";
    internal const string SharedRunnerPath="/srv/v8-ci/inputs/software/v8-runner/v8-runner";
    internal static string SharedSoftwarePath(string component,string version,string sha256)
    {
        if(component is not ("platform" or "edt" or "v8-runner")||!Regex.IsMatch(sha256,@"\A[0-9a-f]{64}\z"))
            throw new ArgumentException("Неверный компонент или SHA-256 общего файла.");
        if(component=="v8-runner")return SharedRunnerPath;
        var name=component=="platform"?"platform.run":"edt.tar.gz";
        return "/srv/v8-ci/inputs/software/"+component+"/"+ReadableSegment(version)+"/"+name;
    }
    internal string CheckStoredSoftwareInput(RemoteImageInput input,string path)=>StoredInputCheck(input,path);
    private string LegacyInputStorageScope=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    private string InputStorageScope=>string.IsNullOrWhiteSpace(profile.ProjectUrl)&&profile.ProjectScope is {} project
        ?Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope+"/"+project))):LegacyInputStorageScope;
    private string ReadableInputRoot
    {
        get
        {
            var label=Uri.TryCreate(profile.ProjectUrl,UriKind.Absolute,out var project)
                ?Uri.UnescapeDataString(project.AbsolutePath.TrimEnd('/').Split('/').Last())
                :profile.ImageRepository??profile.Name;
            if(label.EndsWith(".git",StringComparison.OrdinalIgnoreCase))label=label[..^4];
            label=Regex.Replace(label.ToLowerInvariant(),"[^a-z0-9_-]+","_").Trim('_','-');
            if(label.Length==0)label="server";
            if(label=="software")label="software-project";
            if(string.IsNullOrWhiteSpace(profile.ProjectUrl)&&profile.ProjectScope is not null)
                label=label[..Math.Min(50,label.Length)]+"-"+InputStorageScope[..12];
            return root+"/inputs/"+label[..Math.Min(64,label.Length)];
        }
    }

    private static string ReadableSegment(string value,bool keepDots=false)
    {
        if(!keepDots)value=value.Replace('.','_');
        var segment=Regex.Replace(value,@"[^\p{L}\p{Nd}_.-]+","_").Trim('_','.','-');
        if(segment.Length==0)segment="current";
        return segment[..Math.Min(80,segment.Length)];
    }
    private static string LocalFileName(string path)=>Path.GetFileName(path.Replace('\\','/'));
    private static string DumpName(string path)=>ReadableSegment(string.IsNullOrWhiteSpace(path)?"base":Path.GetFileNameWithoutExtension(LocalFileName(path)),true)+".dt";
    private static string BaseFolder(string path)
    {
        var normalized=path.Replace('\\','/');var slash=normalized.LastIndexOf('/');
        return slash<0?"base":ReadableSegment(LocalFileName(normalized[..slash]),true);
    }

    internal static string ValidateBaseName(string value,RemoteBaseFormat format)
    {
        value=value.Trim();
        if(value.Length is <1 or >80 || value is "." or ".." || value.StartsWith('.') ||
            !Regex.IsMatch(value,@"\A[\p{L}\p{Nd}_-][\p{L}\p{Nd}_.-]*\z") ||
            (format==RemoteBaseFormat.Dump && (!value.EndsWith(".dt",StringComparison.OrdinalIgnoreCase) || value.Length<=3)))
            throw new ArgumentException(format==RemoteBaseFormat.Dump
                ?"Укажите имя файла с расширением .dt без слешей."
                :"Укажите имя папки базы без слешей: буквы, цифры, точка, дефис или подчёркивание.");
        return value;
    }
    private (string Path, ServerBaseUploadTarget? Retained) BaseDestination(RemoteImageInputs inputs,string name)
    {
        var selected=inputs.BaseName is null?null:ValidateBaseName(inputs.BaseName,inputs.BaseFormat);
        var relative=inputs.BaseFormat==RemoteBaseFormat.Dump
            ?"base/"+(selected??DumpName(inputs.Base.LocalPath))
            :"base/"+(selected??BaseFolder(inputs.Base.LocalPath))+"/1Cv8.1CD";
        var source=inputs.Base;
        var retained=source.ExistingServerPath is null ? inputs.BaseUploadTarget : null;
        if(retained is not null && InputStorageScope!=LegacyInputStorageScope &&
            (retained.Path.StartsWith($"{root}/ci-image-inputs/{scope}/",StringComparison.Ordinal) ||
             retained.StorageScope==LegacyInputStorageScope) &&
            profile.ImageInputs?.Base.ExistingServerPath!=retained.Path)
            retained=null;
        if(retained is not null)
        {
            var candidate=new RemoteImageInput("",retained.Path){StorageScope=retained.StorageScope};
            try { _=Destination(candidate,"ci-image-inputs",name,relative); source=candidate; }
            catch(ArgumentException) { retained=null; }
        }
        var original=Destination(source,"ci-image-inputs",name,relative);
        if(selected is null || source.ExistingServerPath is null)return (original,retained);
        var prefix=root+"/inputs/";
        var readable=ReadableStoredPath(original,"ci-image-inputs",name,relative);
        if(retained is not null && !readable && selected==(name=="base.dt"?"base.dt":"base"))
            return (original,retained);
        if(readable || retained is null && original.StartsWith(prefix,StringComparison.Ordinal))
        {
            var parts=original[prefix.Length..].Split('/');
            if(parts[2]==selected)return (original,retained);
            if(source.StorageScope==InputStorageScope)
            {
                parts[2]=selected;
                return (prefix+string.Join('/',parts),null);
            }
        }
        return (ReadableInputRoot+"/"+relative,null);
    }

    private string RetainedBaseOwner(ServerBaseUploadTarget target) =>
        ReadableStoredPath(target.Path,"ci-image-inputs",target.Path.EndsWith(".dt",StringComparison.OrdinalIgnoreCase)?"base.dt":"1Cv8.1CD","")
            ?target.StorageScope!:"-";

    private string RetainedBaseDestinationCheck(ServerBaseUploadTarget target)
    {
        var path=Quote(target.Path);
        var owner=RetainedBaseOwner(target);
        var check=$"test \"$(realpath -m -- {path})\" = {path} && test ! -L {path} && {{ test ! -e {path} || {{ test -f {path} && test -O {path}; }}; }}";
        if(owner=="-")
        {
            var parent=Quote(target.Path[..target.Path.LastIndexOf('/')]);
            return check+$" && test -d {parent} && test -O {parent}";
        }
        var project=target.Path[(root+"/inputs/").Length..].Split('/')[0];
        var marker=root+"/inputs/"+project+"/.v8-ci-owner";
        return check+" && "+RegularFile(marker)+" && test \"$(cat -- "+Quote(marker)+")\" = "+Quote(owner);
    }

    private string Destination(RemoteImageInput input,string component,string name,string relative)
    {
        var destination=component=="v8-runner"?SharedRunnerPath:component=="ci-image-inputs"?ReadableInputRoot+"/"+relative:
            input.ContentSha256 is {} hash?SharedSoftwarePath(component,relative.Split('/')[1],hash):root+"/inputs/software/"+relative;
        if(input.ExistingServerPath is not { } existing)return destination;
        ValidateAbsolutePath(existing);
        if(component=="v8-runner"&&input.StorageScope==SoftwareStorageScope&&
            (existing==SharedRunnerPath||Regex.IsMatch(existing,@"\A/srv/v8-ci/inputs/software/v8-runner/[^/]+/(?:[0-9a-f]{64}/)?v8-runner\z")))return destination;
        if(component!="ci-image-inputs"&&input.StorageScope==SoftwareStorageScope&&input.ContentSha256 is {} checksum&&
            (existing==SharedSoftwarePath(component,relative.Split('/')[1],checksum)||
             existing==root+"/inputs/software/"+component+"/"+relative.Split('/')[1]+"/"+checksum+"/"+name))return destination;
        if(component!="ci-image-inputs"&&input.StorageScope==SoftwareStorageScope&&existing==root+"/inputs/software/"+relative)return destination;
        var oldPrefix=$"{root}/{component}/{scope}/";
        var oldPath=existing.StartsWith(oldPrefix,StringComparison.Ordinal) &&
            Regex.IsMatch(existing[oldPrefix.Length..],@"\A[0-9a-f]{32}/"+Regex.Escape(name)+@"\z");
        var storageKey=InputStorageScope[..12];
        var shortPath=Regex.IsMatch(existing,"\\A"+Regex.Escape(root+"/inputs/")+"[a-z0-9_-]{1,36}-"+storageKey+"/[0-9a-f]{12}/"+Regex.Escape(name)+"\\z");
        var readable=(input.StorageScope==InputStorageScope||input.StorageScope==LegacyInputStorageScope) && ReadableStoredPath(existing,component,name,relative);
        if(!oldPath && !shortPath && !readable)throw new ArgumentException("Сохранённый вход не принадлежит этому серверу и CI-проекту.");
        return component=="ci-image-inputs"?existing:destination;
    }
    private bool ReadableStoredPath(string path,string component,string name,string expectedRelative)
    {
        var prefix=root+"/inputs/";
        if(!path.StartsWith(prefix,StringComparison.Ordinal))return false;
        var parts=path[prefix.Length..].Split('/');
        if(parts.Length<3 || !Regex.IsMatch(parts[0],@"\A[a-z0-9_-]{1,64}\z") ||
            parts.Skip(1).Any(part=>part is "" or "." or ".." || !Regex.IsMatch(part,@"\A[\p{L}\p{Nd}_.-]+\z")))return false;
        if(component=="ci-image-inputs")return parts[0]!="software" && parts[1]=="base" &&
            (name=="base.dt"?parts.Length==3 && parts[2].EndsWith(".dt",StringComparison.OrdinalIgnoreCase):parts.Length==4 && parts[3]=="1Cv8.1CD");
        return parts.Length==4 && parts[1]==component && parts[3]==name &&
            parts[2]==expectedRelative.Split('/')[1];
    }
    private string StoredInputCheck(RemoteImageInput input,string path)
    {
        var check=RegularFile(path);
        if(input.StorageScope is null)return check;
        if(input.StorageScope==SoftwareStorageScope)
        {
            if(!path.StartsWith(root+"/inputs/software/",StringComparison.Ordinal)||path.Split('/').Any(part=>part is "." or "..")||
                input.ContentSha256 is {} hash&&(!Regex.IsMatch(hash,@"\A[0-9a-f]{64}\z")||
                path!=SharedRunnerPath&&!path.Contains("/"+hash+"/",StringComparison.Ordinal)&&!Regex.IsMatch(path,@"\A/srv/v8-ci/inputs/software/(platform|edt|v8-runner)/[^/]+/(platform\.run|edt\.tar\.gz|v8-runner)\z")))
                throw new ArgumentException("Неверный путь или SHA-256 общего компонента.");
            var softwareMarker=root+"/inputs/software/.v8-ci-owner";
            return check+" && "+RegularFile(softwareMarker)+" && test \"$(cat -- "+Quote(softwareMarker)+")\" = "+Quote(SoftwareStorageScope)+
                (input.ContentSha256 is {} expected?" && test \"$(sha256sum -- "+Quote(path)+" | cut -d' ' -f1)\" = "+Quote(expected):"");
        }
        var project=path[(root+"/inputs/").Length..].Split('/')[0];
        var marker=root+"/inputs/"+project+"/.v8-ci-owner";
        if(input.StorageScope!=InputStorageScope&&input.StorageScope!=LegacyInputStorageScope)
            throw new ArgumentException("Сохранённый вход не принадлежит этому проекту.");
        return check+" && "+RegularFile(marker)+" && test \"$(cat -- "+Quote(marker)+")\" = "+Quote(input.StorageScope);
    }

    internal async Task<RemoteImageInputs> RemoveStoredDistributionsAsync(RemoteImageInputs inputs,string imageReference,string imageId,CancellationToken ct)
    {
        if(!profile.DoNotStoreDistributions)return inputs;
        var platform=inputs.Platform.ExistingServerPath;
        var edt=inputs.Edt?.ExistingServerPath;
        var runner=inputs.RunnerServerPath;
        var prefix=root+"/inputs/";
        if(platform?.StartsWith(prefix,StringComparison.Ordinal)!=true)platform=null;
        if(edt?.StartsWith(prefix,StringComparison.Ordinal)!=true)edt=null;
        if(runner?.StartsWith(prefix,StringComparison.Ordinal)!=true)runner=null;
        if(platform is null&&edt is null&&runner is null)return inputs;
        var referenced=ServerProjectProfiles.Configurations(profile)
            .SelectMany(configuration=>new[]{configuration.PendingImageInputs,configuration.LocalImageDelivery?.Inputs,configuration.LocalImageDelivery?.Artifact?.Inputs})
            .OfType<RemoteImageInputs>()
            .SelectMany(value=>new[]{value.Platform.ExistingServerPath,value.Edt?.ExistingServerPath,value.RunnerServerPath})
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        if(platform is not null&&referenced.Contains(platform))platform=null;
        if(edt is not null&&referenced.Contains(edt))edt=null;
        if(runner is not null&&referenced.Contains(runner))runner=null;
        if(platform is null&&edt is null&&runner is null)return inputs;
        // Validate the saved path and its project scope before using either value in a removal command.
        _=Describe(Guid.NewGuid(),inputs);
        ComponentImageRecipe.ValidateReference(imageReference);
        if(!Hash.IsMatch(imageId))throw new IOException("Не подтверждён ID итогового образа.");
        var checks=new[]{(Path:platform,Input:inputs.Platform),(Path:edt,Input:inputs.Edt),
            (Path:runner,Input:new RemoteImageInput("",runner){StorageScope=inputs.RunnerStorageScope,ContentSha256=runner==SharedRunnerPath?null:inputs.RunnerSha256})}
            .Where(item=>item.Path is not null)
            .Select(item=>$"if test -e {Quote(item.Path!)} || test -L {Quote(item.Path!)}; then {StoredInputCheck(item.Input!,item.Path!)}; fi");
        var targets=new[]{platform,edt,runner}.OfType<string>().Select(Quote);
        var inputLock=Quote(root+"/locks/inputs.lock");
        var idleCheck=DockerRecipeTemplate.Render("remote-distribution-idle.py",new Dictionary<string,string>(),false);
        var removal=await ssh.RunAsync(LinuxText($$"""
            # v8-ci-distribution-removal
            set -eu
            test ! -L {{inputLock}}
            exec 7>>{{inputLock}}; flock -x 7
            python3 - {{Quote(root+"/ci-image-builds")}} <<'V8CI_DISTRIBUTION_IDLE'
            {{idleCheck}}
            V8CI_DISTRIBUTION_IDLE
            {{DistributionMountCheck(new[]{platform,edt,runner}.OfType<string>())}}
            test "$({{docker}} image inspect --format '{{"{{.Id}}"}}' -- {{Quote(imageReference)}})" = {{Quote(imageId)}}
            {{string.Join("\n",checks)}}
            rm -f -- {{string.Join(" ",targets)}}
            """),ct);
        if(removal.ExitCode==75)return inputs;
        if(removal.ExitCode!=0)throw new IOException("Итоговый образ сохранён, но не удалось удалить дистрибутивы из inputs.");
        return inputs with
        {
            Platform=platform is null?inputs.Platform:inputs.Platform with{ExistingServerPath=null,StorageScope=null},
            Edt=edt is null?inputs.Edt:inputs.Edt! with{ExistingServerPath=null,StorageScope=null},
            RunnerServerPath=runner is null?inputs.RunnerServerPath:null,
            RunnerStorageScope=runner is null?inputs.RunnerStorageScope:null
        };
    }

    internal static RemoteImageInputs ClearRemovedDistributionPaths(RemoteImageInputs inputs,IReadOnlySet<string> removed)
        =>inputs with
        {
            Platform=inputs.Platform.ExistingServerPath is {} platform&&removed.Contains(platform)
                ?inputs.Platform with{ExistingServerPath=null,StorageScope=null}:inputs.Platform,
            Edt=inputs.Edt?.ExistingServerPath is {} edt&&removed.Contains(edt)
                ?inputs.Edt with{ExistingServerPath=null,StorageScope=null}:inputs.Edt,
            RunnerServerPath=inputs.RunnerServerPath is {} runner&&removed.Contains(runner)?null:inputs.RunnerServerPath,
            RunnerStorageScope=inputs.RunnerServerPath is {} path&&removed.Contains(path)?null:inputs.RunnerStorageScope
        };
}
