using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    private string InputStorageScope=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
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
    private string BaseDestination(RemoteImageInputs inputs,string name)
    {
        var selected=inputs.BaseName is null?null:ValidateBaseName(inputs.BaseName,inputs.BaseFormat);
        var relative=inputs.BaseFormat==RemoteBaseFormat.Dump
            ?"base/"+(selected??DumpName(inputs.Base.LocalPath))
            :"base/"+(selected??BaseFolder(inputs.Base.LocalPath))+"/1Cv8.1CD";
        var original=Destination(inputs.Base,"ci-image-inputs",name,relative);
        if(selected is null || inputs.Base.ExistingServerPath is null)return original;
        var prefix=root+"/inputs/";
        if(inputs.Base.StorageScope==InputStorageScope && original.StartsWith(prefix,StringComparison.Ordinal))
        {
            var parts=original[prefix.Length..].Split('/');
            parts[2]=selected;return prefix+string.Join('/',parts);
        }
        return ReadableInputRoot+"/"+relative;
    }

    private string Destination(RemoteImageInput input,string component,string name,string relative)
    {
        if(input.ExistingServerPath is not { } existing)return ReadableInputRoot+"/"+relative;
        ValidateAbsolutePath(existing);
        var oldPrefix=$"{root}/{component}/{scope}/";
        var oldPath=existing.StartsWith(oldPrefix,StringComparison.Ordinal) &&
            Regex.IsMatch(existing[oldPrefix.Length..],@"\A[0-9a-f]{32}/"+Regex.Escape(name)+@"\z");
        var storageKey=InputStorageScope[..12];
        var shortPath=Regex.IsMatch(existing,"\\A"+Regex.Escape(root+"/inputs/")+"[a-z0-9_-]{1,36}-"+storageKey+"/[0-9a-f]{12}/"+Regex.Escape(name)+"\\z");
        var readable=input.StorageScope==InputStorageScope && ReadableStoredPath(existing,component,name,relative);
        if(!oldPath && !shortPath && !readable)throw new ArgumentException("Сохранённый вход не принадлежит этому серверу и CI-проекту.");
        return existing;
    }
    private bool ReadableStoredPath(string path,string component,string name,string expectedRelative)
    {
        var prefix=root+"/inputs/";
        if(!path.StartsWith(prefix,StringComparison.Ordinal))return false;
        var parts=path[prefix.Length..].Split('/');
        if(parts.Length<3 || !Regex.IsMatch(parts[0],@"\A[a-z0-9_-]{1,64}\z") ||
            parts.Skip(1).Any(part=>part is "" or "." or ".." || !Regex.IsMatch(part,@"\A[\p{L}\p{Nd}_.-]+\z")))return false;
        if(component=="ci-image-inputs")return parts[1]=="base" &&
            (name=="base.dt"?parts.Length==3 && parts[2].EndsWith(".dt",StringComparison.OrdinalIgnoreCase):parts.Length==4 && parts[3]=="1Cv8.1CD");
        return parts.Length==4 && parts[1]==component && parts[3]==name &&
            parts[2]==expectedRelative.Split('/')[1];
    }
    private string StoredInputCheck(RemoteImageInput input,string path)
    {
        var check=RegularFile(path);
        if(input.StorageScope is null)return check;
        var project=path[(root+"/inputs/").Length..].Split('/')[0];
        var marker=root+"/inputs/"+project+"/.v8-ci-owner";
        return check+" && "+RegularFile(marker)+" && test \"$(cat -- "+Quote(marker)+")\" = "+Quote(InputStorageScope);
    }
}
