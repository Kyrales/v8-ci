using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Servers;

// Only validated run metadata, stage logs and declared results enter this private cache.
internal sealed class RemoteRunSnapshot(IServerSsh ssh, string? cacheRoot = null)
{
    private readonly string root = cacheRoot ?? Path.Combine(V8Ci.Gui.Storage.UserStorage.TemporaryRoot,"v8-ci-remote-view",Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string,RemoteRun> runs = new(StringComparer.OrdinalIgnoreCase);
    private int nextLog;
    private readonly Dictionary<string,long> completeLogs = new(StringComparer.OrdinalIgnoreCase);
    internal bool LogsReset { get; private set; }

    internal async Task<string> RefreshAsync(RemoteRun run,string? selectedStage,CancellationToken ct)
    {
        LogsReset=false;
        if (!Guid.TryParseExact(run.Id,"D",out _) || run.StateJson.Length == 0 || run.PlanJson.Length == 0)
            throw new IOException("Снимок удалённого запуска не подтверждён.");
        var local = Path.Combine(root,run.PipelineId,run.Id);
        if (!ManagedHistoryIdentity.SafeComponent(run.PipelineId)) throw new IOException("Некорректный pipeline.");
        Directory.CreateDirectory(local);
        if (!ResultLinks.UnchangedPhysicalPath(local)) throw new IOException("Каталог просмотра изменился.");
        runs[local] = run;
        await WriteAsync(local,"plan.json",Encoding.UTF8.GetBytes(run.PlanJson),ct);
        using var state = JsonDocument.Parse(run.StateJson);
        if (state.RootElement.TryGetProperty("artifacts",out var artifacts))
            foreach(var entry in artifacts.EnumerateObject())
            {
                var file = ParseArtifact(entry.Value);
                if (file is null) continue;
                if (file.RelativePath is "results/publications/report.publish/result.json" or "results/sonar/sonar.scan/result.json" ||
                    file.RelativePath.StartsWith("results/diagnostics/syntax/attempt-",StringComparison.Ordinal) && file.RelativePath.EndsWith("/summary.json",StringComparison.Ordinal))
                {
                    if(file.Size > 1024 * 1024) continue;
                    try { await DownloadAsync(run,local,file,ct); }
                    catch(IOException) { /* The result card reports missing or unverified publication evidence. */ }
                }
            }
        var logs = run.Plan.Where(stage=>run.Logs.ContainsKey(stage.Id)).Select(stage=>stage.Id).ToArray();
        var selected=selectedStage is not null && run.Logs.ContainsKey(selectedStage)?selectedStage:null;
        var background=logs.Where(id=>id!=selected).ToArray();
        var count=Math.Min(selected is null?4:3,background.Length);
        var batch=background.Length==0?[]:Enumerable.Range(0,count).Select(i=>background[(nextLog+i)%background.Length]).ToArray();
        if(background.Length>0) nextLog=(nextLog+count)%background.Length;
        if(selected is not null) batch=[selected,..batch];
        foreach(var stage in batch)
        {
            var name = run.Logs[stage];
            var destination = LocalPath(local,name);
            if(File.Exists(destination) && !ResultLinks.UnchangedPhysicalPath(destination)) throw new IOException("Путь журнала изменился.");
            var offset = File.Exists(destination) ? new FileInfo(destination).Length : 0;
            var remote = ServerSsh.Quote(run.Root+"/"+name);
            var result = await ssh.RunAsync($"[ -f {remote} ] && [ \"$(realpath -e -- {remote})\" = {remote} ] || exit 44; stat -c %s -- {remote}; head -c {offset} -- {remote} | sha256sum | cut -d ' ' -f1; dd if={remote} bs=131072 skip={offset} count=131072 iflag=skip_bytes,count_bytes status=none | base64 -w0",ct);
            if(result.ExitCode!=0) continue;
            var parts=result.Output.Split('\n',3);
            if(parts.Length!=3 || !long.TryParse(parts[0],out var size) || size<0 || parts[1].Length!=64 || !parts[1].All(char.IsAsciiHexDigit)) throw new IOException("Некорректный журнал сервера.");
            string localHash;
            if(File.Exists(destination)) { await using var input=File.OpenRead(destination); localHash=Convert.ToHexStringLower(await SHA256.HashDataAsync(input,ct)); }
            else localHash=Convert.ToHexStringLower(SHA256.HashData([]));
            if(size<offset || !localHash.Equals(parts[1],StringComparison.OrdinalIgnoreCase))
            { File.Delete(destination); completeLogs[destination]=-1; LogsReset=true; continue; }
            byte[] bytes;
            try { bytes=Convert.FromBase64String(parts[2].Trim()); }
            catch(FormatException error) { throw new IOException("Сервер вернул некорректный журнал.",error); }
            if(bytes.Length>131072 || offset+bytes.Length>size) throw new IOException("Журнал изменился во время чтения.");
            await using var output=new FileStream(destination,FileMode.Append,FileAccess.Write,FileShare.Read);
            await output.WriteAsync(bytes,ct);
            completeLogs[destination]=offset+bytes.Length == size ? size : -1;
        }
        // A local EOF is final only after the complete remote log has arrived.
        var cached=JsonNode.Parse(run.StateJson)!.AsObject();
        if(cached["stage_logs"] is JsonObject metadata)
            foreach(var log in metadata)
                if(log.Value is JsonObject entry && run.Logs.TryGetValue(log.Key,out var file) &&
                    (!completeLogs.TryGetValue(LocalPath(local,file),out var length) || length<0)) entry["lifecycle"]="active";
        await WriteAsync(local,"run.json",Encoding.UTF8.GetBytes(cached.ToJsonString()),ct);
        return local;
    }

    internal async Task<string> DownloadFolderAsync(RunObservation observation,ResultArtifact selected,CancellationToken ct)
    {
        if (!runs.TryGetValue(observation.Root,out var run) || observation.RunId!=run.Id ||
            !RunReader.SafeRelative(selected.RelativePath) || selected.RelativePath!="results" && !selected.RelativePath.StartsWith("results/",StringComparison.Ordinal))
            throw new IOException("Каталог результатов не подтверждён.");
        var files=observation.Artifacts.Where(file=>RunViewModel.ArtifactFolder(observation,file.RelativePath)
            .Equals(selected.RelativePath,StringComparison.Ordinal)).ToArray();
        if(files.Length==0 || files.Sum(file=>file.Size)>256L*1024*1024) throw new IOException("Набор результатов отсутствует или превышает 256 МБ.");
        // Separate exports prevent files from an earlier manifest leaking into this result set.
        var export=Path.Combine(root,"exports",Guid.NewGuid().ToString("N"),run.Id);
        Directory.CreateDirectory(export);
        foreach(var file in files) await DownloadAsync(run,export,file,ct);
        return LocalPath(export,selected.RelativePath);
    }

    internal async Task DownloadDetailAsync(RunObservation observation, ObservedArtifact file, CancellationToken ct)
    {
        if (!runs.TryGetValue(observation.Root, out var run) || observation.RunId != run.Id ||
            file.Size is < 0 or > 2 * 1024 * 1024 || !observation.Artifacts.Contains(file))
            throw new IOException("Отчёт не подтверждён.");
        await DownloadAsync(run, observation.Root, file, ct);
    }

    private static ObservedArtifact? ParseArtifact(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object || !value.TryGetProperty("relative_path",out var path) || path.ValueKind!=JsonValueKind.String ||
            !value.TryGetProperty("size",out var count) || !count.TryGetInt64(out var size)) throw new IOException("Некорректный manifest результатов.");
        var relative=path.GetString();
        var hash=value.TryGetProperty("sha256",out var sha) ? sha.GetString() : null;
        return relative is not null && RunReader.SafeRelative(relative) && relative.StartsWith("results/",StringComparison.Ordinal) &&
            size>=0 && hash?.Length==64 && hash.All(char.IsAsciiHexDigit) ? new(relative,relative,size,hash) : null;
    }

    private async Task DownloadAsync(RemoteRun run,string local,ObservedArtifact artifact,CancellationToken ct)
    {
        if(!RunReader.SafeRelative(artifact.RelativePath) || !artifact.RelativePath.StartsWith("results/",StringComparison.Ordinal) ||
            artifact.Size is <0 or >64L*1024*1024 || artifact.Sha256.Length!=64 || !artifact.Sha256.All(char.IsAsciiHexDigit))
            throw new IOException("Файл результата недоступен для загрузки.");
        var destination=LocalPath(local,artifact.RelativePath);
        if(File.Exists(destination))
        {
            if (!ResultLinks.UnchangedPhysicalPath(destination)) throw new IOException("Путь локального снимка изменился.");
            await using var old=File.OpenRead(destination);
            if(old.Length==artifact.Size && Convert.ToHexString(await SHA256.HashDataAsync(old,ct)).Equals(artifact.Sha256,StringComparison.OrdinalIgnoreCase)) return;
        }
        var path=run.Root+"/"+artifact.RelativePath;
        var quoted=ServerSsh.Quote(path);
        var check=await ssh.RunAsync($"[ -f {quoted} ] && [ \"$(realpath -e -- {quoted})\" = {quoted} ] && [ \"$(stat -c %s -- {quoted})\" = {artifact.Size} ]",ct);
        if(check.ExitCode!=0) throw new IOException("Файл результата отсутствует или изменился.");
        using var buffer=new BoundedBuffer(artifact.Size);
        await ssh.DownloadAsync(path,buffer,ct);
        var bytes=buffer.ToArray();
        if(bytes.LongLength!=artifact.Size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(artifact.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Контрольная сумма результата не совпадает.");
        await WriteAsync(local,artifact.RelativePath,bytes,ct);
    }

    private static string LocalPath(string local,string relative)
    {
        if(!RunReader.SafeRelative(relative)) throw new IOException("Некорректный путь результата.");
        var full=Path.GetFullPath(relative.Replace('/',Path.DirectorySeparatorChar),local);
        if(!full.StartsWith(Path.GetFullPath(local)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new IOException("Некорректный путь результата.");
        return full;
    }
    private static async Task WriteAsync(string local,string relative,byte[] bytes,CancellationToken ct)
    {
        var path=LocalPath(local,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if(!ResultLinks.UnchangedPhysicalPath(Path.GetDirectoryName(path)!) || File.Exists(path) && !ResultLinks.UnchangedPhysicalPath(path))
            throw new IOException("Путь локального снимка изменился.");
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { await File.WriteAllBytesAsync(temporary,bytes,ct); File.Move(temporary,path,true); }
        finally { File.Delete(temporary); }
    }
    private sealed class BoundedBuffer(long limit) : MemoryStream
    {
        private void Check(int count) { if(Position+count>limit) throw new IOException("Размер результата превышен."); }
        public override void Write(byte[] buffer,int offset,int count) { Check(count); base.Write(buffer,offset,count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken ct=default) { Check(buffer.Length); return base.WriteAsync(buffer,ct); }
        public override Task WriteAsync(byte[] buffer,int offset,int count,CancellationToken ct) { Check(count); return base.WriteAsync(buffer,offset,count,ct); }
    }
}
