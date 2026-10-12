using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Docker;

public sealed partial class ScriptAdapter
{
    public async Task<ScriptPreparation> PrepareCustomAsync(ProjectIdentity project,string scriptPath,DockerBuildSettings settings,CancellationToken ct)
    {
        var arguments=settings.ScriptArguments.ToArray();
        var parameters=settings.BuildParameters?.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal) ?? new Dictionary<string,string>(StringComparer.Ordinal);
        var secrets=settings.BuildSensitiveValues.ToList();
        if(arguments.Length>256 || arguments.Any(value=>value is null || value.Contains('\0')) || arguments.Sum(value=>(long)value.Length)>32768)
            throw new InvalidOperationException("Проверьте аргументы скрипта.");
        if(ProjectCatalog.Resolve(project.RepositoryPath).Id!=project.Id)throw new IOException("Выбранный проект изменился.");
        var script=RegularFile(project,scriptPath);var bytes=await ReadSmallAsync(script,ct);var hash=Convert.ToHexString(SHA256.HashData(bytes));
        if(settings.ScriptTrustHash!=hash)throw new InvalidOperationException("Подтвердите доверие к текущей версии скрипта.");
        var hashes=new Dictionary<string,string?> {[script]=hash};
        if(settings.BuildEnvironmentPath.Length!=0)
        {
            var path=RegularFile(project,settings.BuildEnvironmentPath);var envBytes=await ReadSmallAsync(path,ct);
            var parsed=EnvDocument.Parse(new UTF8Encoding(false,true).GetString(envBytes).TrimStart('\uFEFF'));
            if(!parsed.IsValid)throw new InvalidOperationException("Исправьте файл параметров сборки.");
            foreach(var entry in parsed.Entries)
            {
                var value=parsed[entry.Name]??"";
                secrets.Add(value);
                parameters.TryAdd(entry.Name,value);
            }
            hashes[path]=Convert.ToHexString(SHA256.HashData(envBytes));
        }
        if(parameters.Count>256 || parameters.Any(pair=>!EnvDocument.ValidName(pair.Key) || pair.Value is null || pair.Value.Contains('\0') || pair.Value.Length>4096))
            throw new InvalidOperationException("Проверьте параметры скрипта.");
        secrets.AddRange(parameters.Where(pair=>IsLegacyCredential(pair.Key)).Select(pair=>pair.Value));
        var sensitive=secrets.Where(value=>value.Length!=0).Distinct(StringComparer.Ordinal).ToArray();
        if(arguments.Any(argument=>sensitive.Any(secret=>argument.Contains(secret,StringComparison.Ordinal))))
            throw new InvalidOperationException("Передавайте пароли через защищённые параметры, без аргументов командной строки.");
        var executable=settings.ScriptExecutable is "" or "pwsh" or "pwsh.exe" ? FindPowerShell() :
            settings.ScriptExecutable is "bash" or "bash.exe" ? FindGitBash() : RegularFile(project,settings.ScriptExecutable);
        if(Path.GetFileName(executable).Equals("pwsh.exe",StringComparison.OrdinalIgnoreCase))RequirePowerShellSeven(executable);
        if(Path.GetFileName(executable).Equals("cmd.exe",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Выберите PowerShell, Bash или интерпретатор с отдельными аргументами.");
        await using(var stream=new FileStream(executable,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous))
        {
            if(stream.Length>64*1024*1024)throw new IOException("Исполняемый файл слишком большой.");
            hashes[executable]=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
        }
        var cwd=Path.GetFullPath(settings.ScriptWorkingDirectory.Length==0 ? Path.GetDirectoryName(script)! : settings.ScriptWorkingDirectory,project.RepositoryPath);
        if(!Directory.Exists(cwd) || !ProjectCatalog.FinalPath(cwd).Equals(cwd,StringComparison.OrdinalIgnoreCase))throw new IOException("Проверьте рабочий каталог.");
        for(var path=cwd;path is not null;path=Path.GetDirectoryName(path))
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Рабочий каталог проходит через ссылку.");
        if(settings.Context.Length is 0 or >256 || settings.Context.Any(char.IsControl))throw new InvalidOperationException("Выберите Docker context.");
        var reference=new RecipeBuilder().Reference(settings);
        var root=CreatePrivateDirectory();var operationEnv=Path.Combine(root,"operation.env");var output=Path.Combine(root,"image-tag.txt");
        try
        {
            parameters["DOCKER_CONTEXT"]=settings.Context;parameters["PUSH_IMAGE"]="false";parameters["DOCKER_SYSTEM_PRUNE"]="false";
            parameters["CI_IMAGE_TAG_OUTPUT_FILE"]=output;
            await File.WriteAllTextAsync(operationEnv,string.Concat(parameters.Select(pair=>pair.Key+"="+BashLiteral(pair.Value)+"\n")),new UTF8Encoding(false),ct);
            hashes[operationEnv]=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(operationEnv,ct)));
            var inherited=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!,StringComparer.OrdinalIgnoreCase);
            var environment=DockerRuntime.CreateHostEnvironment(inherited);
            foreach(var pair in parameters)environment[pair.Key]=pair.Value;
            var prefix=Path.GetFileName(executable).Equals("pwsh.exe",StringComparison.OrdinalIgnoreCase) ? new[]{"-NoProfile","-NonInteractive","-File",script} : new[]{script};
            var snapshot=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.DockerBuild,executable,[..prefix,..arguments],cwd,environment,hashes.Keys.ToArray(),sensitive,hashes,dockerContext:settings.Context);
            return new(snapshot,root,operationEnv,output,reference);
        }
        catch {if(File.Exists(operationEnv))File.Delete(operationEnv);Directory.Delete(root);throw;}
    }
    private static string FindGitBash()
    {
        var candidates=new[]{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Git","bin","bash.exe")};
        return candidates.FirstOrDefault(File.Exists)??throw new ScriptPrerequisiteException("Установите Git for Windows с Git Bash.");
    }
}
