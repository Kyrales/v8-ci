using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Storage;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Projects;

// Full-copy preparation is read-only. Publishing belongs to ProjectCopyTransaction.
internal sealed partial class ProjectCopy(string? storageRoot = null)
{
    private string UserRoot => storageRoot ?? UserStorage.Root;
    private ProjectIdentity source = null!;
    private ProjectCopyRequest request = null!;
    private readonly Dictionary<string,ProjectCopyFile> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string?> hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,byte[]?> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> destinations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ProjectCopyIssue> issues = [];
    private readonly List<ProjectCopyAdaptation> adaptations = [];
    private readonly HashSet<string> variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
    private bool sharedAllure;
    private string? allureLockVariableName;
    private readonly HashSet<string> directories=new(StringComparer.OrdinalIgnoreCase);
    private string? preservedAllureRoot;

    internal async Task<ProjectCopyPlan> PrepareAsync(ProjectCopyRequest value,CancellationToken ct)
    {
        StorageMigration.RequirePhysicalPath(value.SourceRepository);
        request=value;source=ProjectCatalog.Resolve(value.SourceRepository);
        if(source.Id==value.Target.Id || Inside(source.RepositoryPath,value.Target.RepositoryPath) || Inside(value.Target.RepositoryPath,source.RepositoryPath))
            throw new IOException("Источник и назначение должны быть разными независимыми каталогами.");
        if(ProjectCatalog.Resolve(value.Target.RepositoryPath)!=value.Target)throw new IOException("Каталог назначения изменился.");
        var sourceConfig=new ProjectConfigurationPaths(Path.Combine(UserRoot,"preferences")).Get(source);
        sourceConfig=SafeFile(sourceConfig);
        destinations[sourceConfig]=SafeFile(value.TargetConfigurationPath);
        var raw=Read(sourceConfig) ?? throw new IOException("Не найден файл конфигурации источника.");
        var original=Parse(raw) as JsonObject;
        sharedAllure=((original?["report"] as JsonObject)?["publish"] as JsonObject)?["allure"] is JsonObject allure && (allure["locks"] as JsonObject)?["mode"]?.ToString()=="shared";
        var allureExpression=(((original?["report"] as JsonObject)?["publish"] as JsonObject)?["allure"] as JsonObject)?["locks"] is JsonObject lockSettings?lockSettings["root"]?.ToString():null;
        var lockReference=Regex.Match(allureExpression??"",@"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z");
        allureLockVariableName=lockReference.Success && allureExpression!="${ALLURE_LOCK_ROOT}"?lockReference.Groups[1].Value:null;
        await CopyConfigurationAsync(sourceConfig,"orchestrator",ct);
        if(original is not null && original["project"] is null)
        {
            var implicitRunner=Path.Combine(Path.GetDirectoryName(sourceConfig)!,"v8project.yaml");
            var implicitTarget=Inside(value.Target.RepositoryPath,value.TargetConfigurationPath)
                ?Path.Combine(Path.GetDirectoryName(value.TargetConfigurationPath)!,"v8project.yaml")
                :Path.Combine(value.Target.RepositoryPath,".v8-ci","copied-settings",Hash(implicitRunner.ToUpperInvariant())[..20],"v8project.yaml");
            destinations[SafeFile(implicitRunner)]=implicitTarget;
            if(!Inside(value.Target.RepositoryPath,value.TargetConfigurationPath)&&original["version"]?.ToString()=="2")
            {
                var initial=files[SafeFile(value.TargetConfigurationPath)];
                var text=Decode(initial.Desired!);
                var relative=Path.GetRelativePath(Path.GetDirectoryName(value.TargetConfigurationPath)!,implicitTarget);
                byte[] adapted;
                if(IsJson(text))
                {var json=JsonNode.Parse(text)!.AsObject();json["project"]=relative;adapted=Encoding.UTF8.GetBytes(json.ToJsonString(SettingsJson.Options));}
                else if(original.ContainsKey("project"))adapted=Patch(initial.Desired!,new Dictionary<string,string>{{FieldKey(["project"]),relative}});
                else
                {
                    var yaml=new YamlStream();yaml.Load(new StringReader(text));var map=(YamlMappingNode)yaml.Documents[0].RootNode;
                    if(map.Style==YamlDotNet.Core.Events.MappingStyle.Flow)
                    {
                        var parser=new YamlDotNet.Core.Parser(new StringReader(text));var depth=0;var close=-1;
                        while(parser.MoveNext())
                        {
                            if(parser.Current is YamlDotNet.Core.Events.MappingStart or YamlDotNet.Core.Events.SequenceStart)depth++;
                            else if(parser.Current is YamlDotNet.Core.Events.MappingEnd or YamlDotNet.Core.Events.SequenceEnd)
                            {
                                if(--depth!=0)continue;
                                close=Math.Min((int)parser.Current.End.Index,text.Length-1);
                                while(close>=0&&text[close]!='}')close--;
                                break;
                            }
                        }
                        if(close<0)throw new IOException("Не удалось определить границы конфигурации.");
                        var scanner=new YamlDotNet.Core.Scanner(new StringReader(text));
                        YamlDotNet.Core.Tokens.Token? previous=null;
                        while(scanner.MoveNext())
                        {
                            if(scanner.Current is YamlDotNet.Core.Tokens.FlowMappingEnd && scanner.Current.Start.Index==close)break;
                            previous=scanner.Current;
                        }
                        var separator=previous is YamlDotNet.Core.Tokens.FlowEntry?" ":", ";
                        adapted=Encoding.UTF8.GetBytes(text.Insert(close,separator+"project: "+JsonSerializer.Serialize(relative,SettingsJson.Options)));
                    }
                    else
                    {
                        var parser=new YamlDotNet.Core.Parser(new StringReader(text));var end=text.Length;
                        while(parser.MoveNext())if(parser.Current is YamlDotNet.Core.Events.DocumentEnd marker){end=(int)marker.Start.Index;break;}
                        adapted=Encoding.UTF8.GetBytes(text.Insert(end,"\nproject: "+JsonSerializer.Serialize(relative,SettingsJson.Options)+"\n"));
                    }
                }
                Add(sourceConfig,value.TargetConfigurationPath,adapted);
            }
            await CopyConfigurationAsync(implicitRunner,"runner",ct);
            var local=Path.Combine(Path.GetDirectoryName(implicitRunner)!,"v8project.local.yaml");
            if(File.Exists(local))
            {
                destinations[SafeFile(local)]=Path.Combine(Path.GetDirectoryName(implicitTarget)!,"v8project.local.yaml");
                await CopyConfigurationAsync(local,"runner-local",ct);
            }
        }
        foreach(var name in new[]{"v8project.yaml","v8project.yml","v8project.local.yaml","v8project.local.yml"})
            if(File.Exists(Path.Combine(source.RepositoryPath,name)))await CopyConfigurationAsync(Path.Combine(source.RepositoryPath,name),name.Contains(".local.")?"runner-local":"runner",ct);
        var legacy=Path.Combine(source.RepositoryPath,".v8-ci","gui","docker.json");
        if(File.Exists(legacy))await CopyConfigurationAsync(legacy,"docker-settings",ct);
        var recipe=Path.Combine(source.RepositoryPath,".v8-ci","docker");
        if(Directory.Exists(recipe))
            foreach(var path in EnumerateRegular(recipe))
            {
                var relative=Path.GetRelativePath(recipe,path);
                if(relative.Split(Path.DirectorySeparatorChar).Any(p=>p is "context" or "inputs"))continue;
                if(Path.GetFileName(path) is "Dockerfile" or ".dockerignore" or "build.env" || Path.GetExtension(path) is ".sh" or ".ps1" or ".cmd" or ".bat" or ".py")
                    {
                    CopyRaw(path,Destination(path));
                    if(Path.GetExtension(path) is ".sh" or ".ps1" or ".cmd" or ".bat" or ".py")
                        Issue("script",Destination(path),null,"Скрипт скопирован без выполнения; проверить встроенные пути и команды.");
                }
            }
        var sourceKey=new LocalProjectKey(source.Id,sourceConfig);
        var targetKey=new LocalProjectKey(value.Target.Id,SafeFile(value.TargetConfigurationPath));
        await CopyBindingsAsync(sourceKey,targetKey,ct);
        // Clear only the destination's obsolete wizard restrictions; other projects remain intact.
        Add(null,Path.Combine(UserRoot,"service","imports",Hash(value.Target.Id),"import-state.json"),
            JsonSerializer.SerializeToUtf8Bytes(new{Version=1,Restrictions=Array.Empty<object>()},SettingsJson.Options));
        return new(value,sourceKey,targetKey,files.Values.ToArray(),new Dictionary<string,string?>(hashes,StringComparer.OrdinalIgnoreCase),issues.ToArray(),adaptations.ToArray()){Directories=directories.ToArray()};
    }
    private async Task CopyConfigurationAsync(string path,string format,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();path=SafeFile(path);
        if(!visited.Add(path))return;
        var destination=Destination(path);byte[]? bytes;
        try{bytes=Read(path);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException)
        {
            // File availability is a transfer note; reparse rejection is handled before this read.
            StorageMigration.RequirePhysicalPath(path);
            Issue("unavailable",destination,null,"Доперенести недоступный связанный файл настроек.");return;
        }
        if(bytes is null){Issue("missing",destination,null,"Доперенести связанный файл настроек.");return;}
        var node=Parse(bytes);
        if(node is null){Add(path,destination,bytes);Issue("syntax",destination,null,"Проверить синтаксис: файл скопирован исходными байтами.");return;}
        if(format=="orchestrator"&&node is JsonObject versioned&&versioned["version"]?.ToString()!="2" ||
            format=="docker-settings"&&node is JsonObject dockerVersion&&dockerVersion["version"]?.ToString()!="1")
        {Add(path,destination,bytes);Issue("schema",destination,null,"Неподдерживаемая версия: файл сохранён исходными байтами.");return;}
        if(format=="docker-settings"&&node is JsonObject docker&&docker.Remove("pendingBuildTarget"))
        {
            Issue("pending-state",destination,"pendingBuildTarget","Незавершённая сборка остаётся у исходного проекта.");
            bytes=Encoding.UTF8.GetBytes(docker.ToJsonString(SettingsJson.Options));
        }
        var patches=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var (keys,text) in Leaves(node,[]))
        {
            foreach(Match match in Regex.Matches(text,@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}"))variables.Add(match.Groups[1].Value);
            var field=string.Join('.',keys);
            var classifiedFormat=format=="va"?(node is JsonObject va&&va["Version"]?.ToString()=="1.2.041.1"?"vanessa":"vanessa-runner"):format;
            var descriptor=FieldCatalog.All.FirstOrDefault(d=>d.Document==classifiedFormat && PathMatches(d.JsonPath,keys));
            if(descriptor?.SecretReference==true || ImportFieldRules.Login(classifiedFormat,keys) || ImportFieldRules.Connection(classifiedFormat,keys) || ImportFieldRules.LaunchArguments(classifiedFormat,keys))continue;
            var link=format=="orchestrator" && PathMatches("project",keys) || format is "runner" or "runner-local" && PathMatches("tests.va.params_path",keys);
            if(format=="orchestrator" && (PathMatches("syntax.exception_file",keys)||PathMatches("sonar.properties_file",keys)) && text.Length!=0 && !text.Contains("${"))
            {
                var dependency=Path.GetFullPath(text,Path.GetDirectoryName(path)!);var mapped=Destination(dependency);
                CopyRaw(dependency,mapped);patches[FieldKey(keys)]=Path.GetRelativePath(Path.GetDirectoryName(destination)!,mapped);continue;
            }
            if(format=="docker-settings"&&new[]{"dockerfilePath","dockerignorePath","buildEnvPath","script.path"}.Any(pattern=>PathMatches(pattern,keys))&&text.Length!=0&&!text.Contains("${"))
            {
                var dependency=Path.GetFullPath(text,source.RepositoryPath);var mapped=Destination(dependency);
                CopyRaw(dependency,mapped);patches[FieldKey(keys)]=Path.GetRelativePath(request.Target.RepositoryPath,mapped);
                if(field=="script.path")Issue("script",mapped,null,"Проверить встроенные пути скопированного скрипта перед запуском.");continue;
            }
            if(link && text.Length!=0 && !text.Contains("${"))
            {
                var dependency=Path.GetFullPath(text,Path.GetDirectoryName(path)!);
                var mapped=Destination(dependency);
                patches[FieldKey(keys)]=Path.GetRelativePath(Path.GetDirectoryName(destination)!,mapped);
                await CopyConfigurationAsync(dependency,format=="orchestrator"?"runner":"va",ct);
                if(format=="orchestrator")
                {
                    var local=Path.Combine(Path.GetDirectoryName(dependency)!,"v8project.local.yaml");
                    if(File.Exists(local))
                    {
                        destinations[SafeFile(local)]=Path.Combine(Path.GetDirectoryName(mapped)!,"v8project.local.yaml");
                        await CopyConfigurationAsync(local,"runner-local",ct);
                    }
                }
                continue;
            }
            var isLock=sharedAllure && text!="${ALLURE_LOCK_ROOT}" && PathMatches("report.publish.allure.locks.root",keys);
            if(isLock)
            {
                if(!text.Contains("${"))
                {
                    preservedAllureRoot=SharedLockPath(text,path);
                    if(preservedAllureRoot!=text)patches[FieldKey(keys)]=preservedAllureRoot;
                }
                adaptations.Add(new(Path.GetRelativePath(request.Target.RepositoryPath,destination),field,"Общий каталог блокировок Allure назначен автоматически."));continue;
            }
            if(text.Length==0 || text.StartsWith("image:") || text.Contains("${") || text.StartsWith('$'))continue;
            var absolute=Path.IsPathFullyQualified(text);
            var knownPath=descriptor?.Editor=="Path" || format=="va" && (ImportFieldRules.VaPath("vanessa",keys)||ImportFieldRules.VaPath("vanessa-runner",keys)) || format=="docker-settings" && DockerSettingsFields.IsPath(field) && !keys.Any(k=>k.Contains('.'));
            if(absolute)
            {
                var mapped=Rebase(text);
                if(mapped!=text)
                {
                    patches[FieldKey(keys)]=mapped;
                    if(knownPath&&!File.Exists(mapped)&&!Directory.Exists(mapped))Issue("target-path",destination,field,"Проверить наличие файла или каталога в новом проекте; данные проекта не дублируются.");
                }
                else if(knownPath && !File.Exists(text)&&!Directory.Exists(text))Issue("missing-path",destination,field,"Проверить доступность сохранённого внешнего пути.");
            }
            else if(knownPath)
            {
                if(format=="va")Issue("relative-va",destination,field,"Проверить относительный путь при запуске VA; исходное значение сохранено.");
                else
                {
                    var resolved=Path.GetFullPath(text,format=="docker-settings"?source.RepositoryPath:Path.GetDirectoryName(path)!);
                    var mapped=Rebase(resolved);
                    var next=Path.GetRelativePath(format=="docker-settings"?request.Target.RepositoryPath:Path.GetDirectoryName(destination)!,mapped);
                    if(next!=text)patches[FieldKey(keys)]=next;
                }
            }
            else if(descriptor is null && text.Contains(source.RepositoryPath,StringComparison.OrdinalIgnoreCase))
                Issue("embedded-path",destination,field,"Проверить путь внутри неизвестного поля; значение сохранено.");
        }
        foreach(var field in patches.Keys)adaptations.Add(new(Relative(destination),string.Join('.',JsonSerializer.Deserialize<string[]>(field)!),"Локальный путь адаптирован к назначению."));
        Add(path,destination,Patch(bytes,patches));
        await Task.CompletedTask;
    }
    private static string FieldKey(string[] keys)=>JsonSerializer.Serialize(keys);
    private static bool PathMatches(string pattern,string[] keys)
    {var parts=pattern.Split('.');return parts.Length==keys.Length&&parts.Select((part,i)=>part=="*"||part==keys[i]).All(v=>v);}
    private static string SafeFile(string path)
    {
        StorageMigration.RequirePhysicalPath(Path.GetFullPath(path));
        return DocumentPaths.Canonical(path);
    }
    private string Destination(string path)
    {
        path=SafeFile(path);
        if(destinations.TryGetValue(path,out var known))return known;
        var result=Inside(source.RepositoryPath,path)?Path.Combine(request.Target.RepositoryPath,Path.GetRelativePath(source.RepositoryPath,path)):
            Path.Combine(request.Target.RepositoryPath,".v8-ci","copied-settings",Hash(path.ToUpperInvariant())[..20],Path.GetFileName(path));
        destinations.Add(path,result);return result;
    }
    private string Rebase(string text)
    {
        if(text=="gui-"+Hash(source.Id)[..24].ToLowerInvariant())return "gui-"+Hash(request.Target.Id)[..24].ToLowerInvariant();
        if(preservedAllureRoot is not null && text.Replace('\\','/').TrimEnd('/').Equals(preservedAllureRoot.Replace('\\','/').TrimEnd('/'),StringComparison.OrdinalIgnoreCase))return text;
        var normalized=text.Replace('/',Path.DirectorySeparatorChar);
        if(Path.IsPathFullyQualified(normalized)&&destinations.TryGetValue(Path.GetFullPath(normalized),out var destination))
            return text.Contains('/')&&!text.Contains('\\')?destination.Replace('\\','/'):destination;
        if(Path.IsPathFullyQualified(normalized))foreach(var prefix in new[]{"service/continuation","service/imports"})
        {
            var owned=Path.Combine(UserRoot,prefix.Replace('/',Path.DirectorySeparatorChar),Hash(source.Id));
            if(!Inside(owned,normalized))continue;
            var next=Path.GetFullPath(Path.Combine(UserRoot,prefix.Replace('/',Path.DirectorySeparatorChar),Hash(request.Target.Id),Path.GetRelativePath(owned,normalized)));
            if(Directory.Exists(normalized))directories.Add(next);
            return text.Contains('/')&&!text.Contains('\\')?next.Replace('\\','/'):next;
        }
        if(!Path.IsPathFullyQualified(normalized)||!Inside(source.RepositoryPath,normalized))return text;
        var result=Path.Combine(request.Target.RepositoryPath,Path.GetRelativePath(source.RepositoryPath,normalized));
        return text.Contains('/')&&!text.Contains('\\')?result.Replace('\\','/'):result;
    }
    private void CopyRaw(string sourcePath,string targetPath)
    {var bytes=ReadOptional(sourcePath);if(bytes is not null)Add(sourcePath,targetPath,bytes);else Issue("missing",targetPath,null,"Доперенести недоступный файл.");}
    private byte[]? ReadOptional(string path)
    {
        StorageMigration.RequirePhysicalPath(Path.GetFullPath(path));
        try{return Read(path);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException)
        {Issue("unavailable",path,null,"Доперенести недоступный файл; исходная ссылка сохранена.");return null;}
    }
    private byte[]? Read(string path)
    {
        StorageMigration.RequirePhysicalPath(path);
        if(snapshots.TryGetValue(path,out var saved))return saved;
        var bytes=File.Exists(path)?File.ReadAllBytes(path):null;
        snapshots[path]=bytes;
        hashes[path]=bytes is null?null:Hash(bytes);return bytes;
    }
    private void Add(string? sourcePath,string targetPath,byte[]? desired)
    {
        targetPath=SafeFile(targetPath);StorageMigration.RequirePhysicalPath(targetPath);
        var sharedStore=targetPath.Equals(Path.Combine(UserRoot,"servers.json"),StringComparison.OrdinalIgnoreCase)||targetPath.Equals(Path.Combine(UserRoot,"local-images.json"),StringComparison.OrdinalIgnoreCase);
        if(Inside(source.RepositoryPath,targetPath)||
            targetPath.Equals(sourcePath,StringComparison.OrdinalIgnoreCase)&&!sharedStore||
            hashes.ContainsKey(targetPath)&&!targetPath.Equals(sourcePath,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Назначение пересекается с исходными настройками.");
        var before=File.Exists(targetPath)?File.ReadAllBytes(targetPath):null;
        if(files.TryGetValue(targetPath,out var previous))
        {
            if(sourcePath!=previous.SourcePath)throw new IOException("Несколько исходных файлов имеют одно назначение.");
            before=previous.Before;
        }
        files[targetPath]=new(sourcePath,targetPath,before,desired);
    }
    private void Issue(string code,string? file,string? field,string action)=>issues.Add(new(code,file is null?null:Relative(file),field,action));
    private string Relative(string path)=>Inside(request.Target.RepositoryPath,path)?Path.GetRelativePath(request.Target.RepositoryPath,path):"Пользовательские настройки";
    internal static string Hash(string text)=>Hash(Encoding.UTF8.GetBytes(text));
    internal static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    internal static bool Inside(string root,string path)=>Path.GetFullPath(path).Equals(Path.GetFullPath(root),StringComparison.OrdinalIgnoreCase)||StorageMigration.Within(path,root);
    private static IEnumerable<string> EnumerateRegular(string root)
    {
        StorageMigration.RequirePhysicalPath(root);
        foreach(var item in Directory.EnumerateFileSystemEntries(root))
        {
            if(Path.GetFileName(item) is "context" or "inputs")continue;
            StorageMigration.RequirePhysicalPath(item);
            if(Directory.Exists(item)){foreach(var child in EnumerateRegular(item))yield return child;}
            else yield return item;
        }
    }
    private static bool IsJson(string text)
    {
        if(!text.TrimStart().StartsWith('{')&&!text.TrimStart().StartsWith('['))return false;
        try{using var parsed=JsonDocument.Parse(text);return true;}catch(JsonException){return false;}
    }
    private static JsonNode? Parse(byte[] bytes)
    {
        try
        {
            var text=Decode(bytes);
            if(IsJson(text))
            {
                using var json=JsonDocument.Parse(text);V8Ci.Gui.Execution.StrictJson.RequireUniqueKeys(json.RootElement);
                return JsonNode.Parse(text);
            }
            var yaml=new YamlStream();yaml.Load(new StringReader(text));
            if(yaml.Documents.Count!=1)return null;
            var seen=new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
            bool Simple(YamlNode node,int depth)
            {
                if(depth>100||!seen.Add(node)||!node.Anchor.IsEmpty||!node.Tag.IsEmpty)return false;
                if(node is YamlMappingNode map)return map.Children.All(p=>p.Key is YamlScalarNode&&Simple(p.Value,depth+1));
                return node is not YamlSequenceNode array||array.Children.All(child=>Simple(child,depth+1));
            }
            return Simple(yaml.Documents[0].RootNode,0)?FieldValidation.ToJson(yaml.Documents[0].RootNode):null;
        }
        catch(Exception e)when(e is JsonException or YamlDotNet.Core.YamlException or ArgumentException or DecoderFallbackException or InvalidOperationException or InvalidCastException){return null;}
    }
    private static string Decode(byte[] bytes)
    {
        using var reader=new StreamReader(new MemoryStream(bytes),new UTF8Encoding(false,true),true);return reader.ReadToEnd();
    }
    private static IEnumerable<(string[] Keys,string Text)> Leaves(JsonNode? node,string[] keys)
    {
        if(node is JsonObject obj)foreach(var pair in obj)foreach(var leaf in Leaves(pair.Value,[..keys,pair.Key]))yield return leaf;
        else if(node is JsonArray array)for(var i=0;i<array.Count;i++)foreach(var leaf in Leaves(array[i],[..keys,i.ToString()]))yield return leaf;
        else if(node is JsonValue value&&value.TryGetValue<string>(out var text))yield return(keys,text);
    }
    private static byte[] Patch(byte[] bytes,IReadOnlyDictionary<string,string> values)
    {
        if(values.Count==0)return bytes;
        var text=Decode(bytes);
        if(IsJson(text))
        {
            var node=JsonNode.Parse(text)!;
            void Visit(JsonNode? current,string[] keys)
            {
                if(current is JsonObject obj)foreach(var (key,child) in obj.ToArray())
                {string[] next=[..keys,key];if(values.TryGetValue(FieldKey(next),out var value))obj[key]=value;else Visit(child,next);}
                else if(current is JsonArray array)for(var i=0;i<array.Count;i++)
                {string[] next=[..keys,i.ToString()];if(values.TryGetValue(FieldKey(next),out var value))array[i]=value;else Visit(array[i],next);}
            }
            Visit(node,[]);return Encoding.UTF8.GetBytes(node.ToJsonString(SettingsJson.Options));
        }
        var yaml=new YamlStream();yaml.Load(new StringReader(text));var patches=new List<(int Start,int Length,string Value)>();
        void Walk(YamlNode node,string[] keys)
        {
            if(node is YamlMappingNode obj)foreach(var entry in obj.Children)Walk(entry.Value,[..keys,((YamlScalarNode)entry.Key).Value??""]);
            else if(node is YamlSequenceNode array)for(var i=0;i<array.Children.Count;i++)Walk(array.Children[i],[..keys,i.ToString()]);
            else if(node is YamlScalarNode scalar&&values.TryGetValue(FieldKey(keys),out var value))
                patches.Add(((int)scalar.Start.Index,(int)(scalar.End.Index-scalar.Start.Index),JsonSerializer.Serialize(value,SettingsJson.Options)));
        }
        Walk(yaml.Documents[0].RootNode,[]);
        foreach(var patch in patches.OrderByDescending(p=>p.Start))text=text.Remove(patch.Start,patch.Length).Insert(patch.Start,patch.Value);
        return Encoding.UTF8.GetBytes(text);
    }
}
