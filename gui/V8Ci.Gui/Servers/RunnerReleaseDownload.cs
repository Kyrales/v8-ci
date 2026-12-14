using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal sealed class RunnerDownload(string localPath,string commit,string version,string sha256,IDisposable? lease=null):IDisposable
{
    internal string LocalPath=>localPath;
    internal string Commit=>commit;
    internal string Version=>version;
    internal string Sha256=>sha256;
    public void Dispose()=>lease?.Dispose();
}

// HTTP and archive extraction run on the workstation; no Docker/Rust process is needed.
internal static class RunnerReleaseDownload
{
    private const long MaximumArchive=64L*1024*1024,MaximumBinary=128L*1024*1024;
    internal static async Task<RunnerDownload> PrepareAsync(RemoteImageInputs inputs,CancellationToken ct,IProgress<OfflinePreparationProgress>? progress=null)
    {
        if (inputs.RunnerFilePath is { } file)
        {
            var prepared = await PrepareLocalAsync(file, ct);
            if ((inputs.RunnerSha256 is { } expectedHash && prepared.Sha256 != expectedHash) ||
                (inputs.RunnerVersion is { } expectedVersion && prepared.Version != expectedVersion))
            {
                prepared.Dispose();
                throw new IOException("Выбранный файл v8-runner изменился. Выберите его заново.");
            }
            return prepared;
        }
        if (inputs.RunnerLocalPath is { } local && inputs.RunnerSha256 is { } hash && inputs.RunnerVersion is { } version && File.Exists(local))
        {
            if (!Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.-]+)*\z") ||
                inputs.RunnerCommit is { } savedCommit && !Regex.IsMatch(savedCommit, @"\A[0-9a-f]{40}\z"))
                throw new IOException("Некорректные метаданные сохранённого v8-runner.");
            SeedPreparation.RequireRegular(local);
            await using var stream = File.OpenRead(local);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) == hash)
            {
                if (RequiresModernContract(version))
                {
                    if (stream.Length > MaximumBinary) throw new IOException("Слишком большой бинарник v8-runner.");
                    stream.Position = 0;
                    var binary = new byte[(int)stream.Length];
                    await stream.ReadExactlyAsync(binary, ct);
                    RequireModernContract(binary);
                }
                return new RunnerDownload(local, inputs.RunnerCommit ?? "", version, hash);
            }
            throw new IOException("Сохранённый локальный v8-runner изменился. Выберите версию заново.");
        }
        var selected = inputs.RunnerCommit is {Length: >0} commit ? inputs with { RunnerRevision = commit } : inputs;
        var directory=inputs.ServerWithoutInternet?inputs.ImageFilesDirectory:
            V8Ci.Gui.Storage.UserStorage.PathFor("cache/downloads");
        using var http=new HttpClient(new GitHubApiAuthorizationHandler()){Timeout=TimeSpan.FromMinutes(10)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("v8-ci-GUI");
        var result = await PrepareAsync(selected,directory,http,ct,progress);
        if (inputs.RunnerSha256 is { } expected && (result.Sha256 != expected || inputs.RunnerVersion != result.Version))
        { result.Dispose(); throw new IOException("Скачанный v8-runner не соответствует сохранённому составу."); }
        return result;
    }

    internal static async Task<RunnerDownload> PrepareLocalAsync(string file, CancellationToken ct)
    {
        SeedPreparation.RequireRegular(file);
        var directory = Directory.CreateTempSubdirectory("v8-ci-runner-");
        var lease = new LocalRunnerLease(directory);
        try
        {
            var destination = Path.Combine(directory.FullName, "v8-runner");
            await using var source = File.OpenRead(file);
            if (file.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                if (source.Length > MaximumArchive) throw new IOException("Слишком большой архив v8-runner.");
                try { await ExtractLocalAsync(source, destination, ct); }
                catch (InvalidDataException error) { throw new IOException("Повреждён архив v8-runner.", error); }
            }
            else
            {
                if (source.Length < 64 || source.Length > MaximumBinary)
                    throw new IOException("Неверный размер бинарника v8-runner.");
                await using var target = File.Create(destination);
                await source.CopyToAsync(target, ct);
            }

            var binary = await File.ReadAllBytesAsync(destination, ct);
            if (!binary.AsSpan(0, Math.Min(binary.Length, 7)).SequenceEqual(new byte[] { 127, 69, 76, 70, 2, 1, 1 }) ||
                binary.Length < 64 || binary[18] != 62 || binary[19] != 0)
                throw new IOException("Выберите Linux x64 бинарник v8-runner или архив релиза.");
            // The Linux executable cannot run on the Windows workstation. The build
            // also compares the version reported by the binary on the Linux target.
            var version = ReadLocalVersion(binary);
            if (RequiresModernContract(version)) RequireModernContract(binary);
            return new RunnerDownload(destination, "", version,
                Convert.ToHexStringLower(SHA256.HashData(binary)), lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static bool RequiresModernContract(string version)
    {
        var core = version.Split('+', 2)[0];
        if (core is "0.11.2" or "0.11.3") return false;
        if (Version.TryParse(core, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0 &&
            parsed.ToString(3) == core && parsed >= new Version(0, 19, 14)) return true;
        throw new IOException($"Версия v8-runner {version} не поддерживается. Выберите 0.11.2, 0.11.3 или стабильную версию от 0.19.14.");
    }

    private static void RequireModernContract(ReadOnlySpan<byte> binary)
    {
        if (binary.IndexOf("V8TR_MAINTENANCE_CODE"u8) < 0 || binary.IndexOf("restore-pending"u8) < 0 ||
            binary.IndexOf("retain-junit"u8) < 0)
            throw new IOException("Эта сборка v8-runner несовместима с v8-ci. Выберите сборку с поддержкой обслуживания базы и сохранения JUnit.");
    }

    private static string ReadLocalVersion(ReadOnlySpan<byte> binary)
    {
        string? found = null;
        ReadOnlySpan<byte> marker = "v8-runner"u8;
        while (binary.IndexOf(marker) is var index && index >= 0)
        {
            binary = binary[(index + marker.Length)..];
            var length = 0;
            while (length < binary.Length && (binary[length] is >= (byte)'0' and <= (byte)'9' or (byte)'.'))
                length++;
            if (length == 0 || length > 32 || length < binary.Length && binary[length] == (byte)'-') continue;
            var core = System.Text.Encoding.ASCII.GetString(binary[..length]);
            if (!Version.TryParse(core, out var version) || version.Build < 0 || version.Revision >= 0 ||
                version.ToString(3) != core) continue;
            if (length < binary.Length && binary[length] == (byte)'+')
            {
                var start = ++length;
                while (length < binary.Length && length - start < 128 &&
                    (char.IsAsciiLetterOrDigit((char)binary[length]) || binary[length] is (byte)'.' or (byte)'-'))
                    length++;
                var build = System.Text.Encoding.ASCII.GetString(binary[start..length]);
                if (!Regex.IsMatch(build, @"\A[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\z")) continue;
            }
            var value = System.Text.Encoding.ASCII.GetString(binary[..length]);
            if (found is not null && found != value)
                throw new IOException("В выбранном бинарнике найдено несколько версий v8-runner.");
            found = value;
        }
        if (found is not null)
        {
            _ = RequiresModernContract(found);
            return found;
        }
        throw new IOException("Не удалось определить поддерживаемую версию в выбранном бинарнике v8-runner.");
    }

    private static async Task ExtractLocalAsync(Stream source, string destination, CancellationToken ct)
    {
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var archive = new TarReader(gzip);
        long total = 0;
        var found = false;
        while (await archive.GetNextEntryAsync(cancellationToken: ct) is { } entry)
        {
            total += entry.Length;
            if (total > MaximumBinary) throw new IOException("Распакованный архив v8-runner слишком большой.");
            if (entry.Name.Split('/')[^1] != "v8-runner") continue;
            if (found || entry.Length < 64 || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                throw new IOException("В архиве должен быть один обычный файл v8-runner.");
            found = true;
            await using var output = File.Create(destination);
            await entry.DataStream.CopyToAsync(output, ct);
        }
        if (!found) throw new IOException("В архиве отсутствует v8-runner.");
    }

    private sealed class LocalRunnerLease(DirectoryInfo directory) : IDisposable
    {
        public void Dispose()
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<RunnerDownload> PrepareAsync(RemoteImageInputs inputs,string directory,HttpClient http,CancellationToken ct,
        IProgress<OfflinePreparationProgress>? progress=null)
    {
        try{return await PrepareCoreAsync(inputs,directory,http,ct,progress);}
        catch(Exception error) when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {throw new IOException("Некорректные метаданные артефакта v8-runner.",error);}
    }

    private static async Task<RunnerDownload> PrepareCoreAsync(RemoteImageInputs inputs,string directory,HttpClient http,CancellationToken ct,
        IProgress<OfflinePreparationProgress>? progress)
    {
        ct.ThrowIfCancellationRequested();
        if(!Uri.TryCreate(inputs.RunnerRepository.TrimEnd('/'),UriKind.Absolute,out var repository) || repository.Scheme!="https" ||
            repository.Host!="github.com" || repository.UserInfo.Length!=0 || repository.Query.Length!=0 || repository.Fragment.Length!=0 || repository.Segments.Length!=3)
            throw new IOException("Укажите репозиторий GitHub с готовым Linux x64 musl v8-runner.");
        var slug=repository.AbsolutePath.Trim('/');if(slug.EndsWith(".git",StringComparison.OrdinalIgnoreCase))slug=slug[..^4];
        if(!Regex.IsMatch(slug,@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))throw new IOException("Неверный адрес репозитория v8-runner.");
        var revision=inputs.RunnerRevision;
        if(string.IsNullOrWhiteSpace(revision)||revision.Length>200)throw new IOException("Укажите версию или ветку v8-runner.");
        var isVersion=Regex.IsMatch(revision,@"\Av?\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)*\z");
        var reference=isVersion&&!revision.StartsWith('v')?"v"+revision:revision;
        progress?.Report(new("05_v8-runner",revision,"Проверка версии"));
        using var commitJson=await JsonAsync(http,$"https://api.github.com/repos/{slug}/commits/{Uri.EscapeDataString(reference)}",ct);
        var commit=commitJson.RootElement.GetProperty("sha").GetString()!;
        if(!Regex.IsMatch(commit,@"\A[0-9a-f]{40}\z"))throw new IOException("GitHub вернул неверный коммит v8-runner.");
        using var releases=await JsonAsync(http,"https://api.github.com/repos/"+slug+(isVersion?"/releases/tags/"+Uri.EscapeDataString(reference):"/releases?per_page=100"),ct);
        var candidates=isVersion?new[]{releases.RootElement}:releases.RootElement.EnumerateArray().ToArray();
        foreach(var release in candidates)
        {
            if(release.TryGetProperty("draft",out var draft)&&draft.GetBoolean())continue;
            var tag=release.GetProperty("tag_name").GetString()!;
            var prefix=$"https://github.com/{slug}/releases/download/{Uri.EscapeDataString(tag)}/";
            JsonDocument manifest;
            try{manifest=await JsonAsync(http,prefix+"v8-runner-assets.json",ct);}
            catch(HttpRequestException error) when(error.StatusCode==HttpStatusCode.NotFound){continue;}
            using(manifest)
            {
                var root=manifest.RootElement;
                if(root.GetProperty("schemaVersion").GetInt32()!=2)throw new IOException("Неподдерживаемый manifest v8-runner.");
                var provenance=root.GetProperty("release");
                if(provenance.GetProperty("sourceCommit").GetString()!=commit)continue;
                if(provenance.GetProperty("repository").GetString()?.TrimEnd('/')!="https://github.com/"+slug || provenance.GetProperty("sourceTag").GetString()!=tag)
                    throw new IOException("Происхождение v8-runner не соответствует репозиторию/релизу.");
                var assets=root.GetProperty("assets").EnumerateArray().Where(item=>item.TryGetProperty("targetTriple",out var target)&&target.GetString()=="x86_64-unknown-linux-musl").ToArray();
                if(assets.Length!=1)throw new IOException("В релизе отсутствует однозначный Linux x64 musl v8-runner.");
                var asset=assets[0];var name=asset.GetProperty("name").GetString()!;
                var bytes=asset.GetProperty("size").GetInt64();var sha=asset.GetProperty("sha256").GetString()!;
                var executable=asset.GetProperty("binary");var binaryPath=executable.GetProperty("path").GetString()!;
                var binaryBytes=executable.GetProperty("size").GetInt64();var binaryHash=executable.GetProperty("sha256").GetString()!;
                if(!Regex.IsMatch(name,@"\Av8-runner[-A-Za-z0-9._]+\.tar\.gz\z")||asset.GetProperty("format").GetString()!="tar.gz" ||
                    bytes<=0||bytes>MaximumArchive||binaryBytes<64||binaryBytes>MaximumBinary||!Regex.IsMatch(binaryHash,@"\A[0-9a-f]{64}\z"))
                    throw new IOException("Неверный размер или формат артефакта v8-runner.");
                var version=tag.StartsWith('v')?tag[1..]:tag;
                // Branch artifacts carry the actual package version independently of their immutable tag.
                if(provenance.TryGetProperty("version",out var packageVersion))version=packageVersion.GetString()!;
                if(!Regex.IsMatch(version,@"\A\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)*\z"))throw new IOException("В manifest отсутствует версия v8-runner.");
                var cache=new OfflineComponentCache(new OfflineHttpSource(http).OpenAsync);
                var lease=await cache.PrepareAsync(directory,"05_v8-runner",version+"-"+commit[..12],[new(name,prefix+name,sha,bytes)],ct,progress,
                    async(paths,token)=>
                    {
                        var check=Path.Combine(Path.GetDirectoryName(paths[0])!,".validate-"+Guid.NewGuid().ToString("N"));
                        try{await ExtractAsync(paths[0],binaryPath,binaryBytes,binaryHash,check,token);}
                        finally{if(File.Exists(check))File.Delete(check);}
                    });
                try
                {
                    var path=await lease.FindDerivedAsync("v8-runner",ct);
                    if(path is null)
                    {
                        path=Path.Combine(lease.DirectoryPath,"v8-runner");
                        await ExtractAsync(lease.Files.Single(),binaryPath,binaryBytes,binaryHash,path,ct);
                        await lease.RegisterDerivedAsync(path,ct);
                    }
                    await using(var source=File.OpenRead(path))
                        if(source.Length!=binaryBytes||Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct))!=binaryHash)
                            throw new IOException("Бинарник v8-runner не соответствует manifest.");
                    if (RequiresModernContract(version)) RequireModernContract(await File.ReadAllBytesAsync(path, ct));
                    var provenancePath=Path.Combine(lease.DirectoryPath,"provenance.json");
                    var provenanceJson=JsonSerializer.Serialize(new{Repository="https://github.com/"+slug,Revision=revision,
                        Commit=commit,Version=version,BinarySha256=binaryHash,ArchiveSha256=sha},V8Ci.Gui.Storage.SettingsJson.Options);
                    if(File.Exists(provenancePath))SeedPreparation.RequireRegular(provenancePath);
                    if(!File.Exists(provenancePath)||await File.ReadAllTextAsync(provenancePath,ct)!=provenanceJson)
                        await File.WriteAllTextAsync(provenancePath,provenanceJson,ct);
                    await lease.RegisterDerivedAsync(provenancePath,ct);
                    return new(path,commit,version,binaryHash,lease);
                }
                catch{lease.Dispose();throw;}
            }
        }
        throw new IOException($"Для {revision} ({commit[..12]}) нет готового Linux musl артефакта. Старый релиз вместо него не используется.");
    }

    private static async Task<JsonDocument> JsonAsync(HttpClient http,string url,CancellationToken ct)
    {
        using var response=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,ct);
        if(response.StatusCode==HttpStatusCode.TooManyRequests ||
            response.StatusCode==HttpStatusCode.Forbidden && response.Headers.TryGetValues("X-RateLimit-Remaining",out var remaining) && remaining.Contains("0"))
            throw new IOException("Исчерпан лимит запросов GitHub при подготовке v8-runner. Войдите в GitHub на этом ПК командой gh auth login или дождитесь восстановления лимита и повторите сборку.");
        response.EnsureSuccessStatusCode();
        await using var source=await response.Content.ReadAsStreamAsync(ct);using var output=new MemoryStream();
        var buffer=new byte[16384];int count;
        while((count=await source.ReadAsync(buffer,ct))!=0)
        {if(output.Length+count>2*1024*1024)throw new IOException("Слишком большой manifest v8-runner.");await output.WriteAsync(buffer.AsMemory(0,count),ct);}
        try{return JsonDocument.Parse(output.ToArray());}catch(JsonException error){throw new IOException("Повреждён manifest v8-runner.",error);}
    }

    private static async Task ExtractAsync(string archive,string expectedPath,long expectedBytes,string expectedHash,string destination,CancellationToken ct)
    {
        var temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        try
        {
            await using var source=File.OpenRead(archive);using var gzip=new GZipStream(source,CompressionMode.Decompress);
            using var reader=new TarReader(gzip);long total=0;var found=false;
            while(await reader.GetNextEntryAsync(cancellationToken:ct) is {} entry)
            {
                total=checked(total+entry.Length);if(total>MaximumBinary)throw new IOException("Распакованный архив v8-runner слишком большой.");
                if(entry.Name!=expectedPath)continue;
                if(found||entry.Length!=expectedBytes||entry.EntryType is not(TarEntryType.RegularFile or TarEntryType.V7RegularFile)||entry.DataStream is null)
                    throw new IOException("Неверный бинарник в архиве v8-runner.");
                found=true;
                await using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))await entry.DataStream.CopyToAsync(output,ct);
                await using var check=File.OpenRead(temporary);var header=new byte[24];await check.ReadExactlyAsync(header,ct);
                if(!header.AsSpan(0,7).SequenceEqual(new byte[]{127,69,76,70,2,1,1})||header[18]!=62||header[19]!=0)
                    throw new IOException("В архиве должен быть Linux x64 v8-runner.");
                check.Position=0;if(Convert.ToHexStringLower(await SHA256.HashDataAsync(check,ct))!=expectedHash)throw new IOException("Контрольная сумма v8-runner не совпала.");
            }
            if(!found)throw new IOException("В архиве отсутствует v8-runner.");
            File.Move(temporary,destination,true);
        }
        catch(InvalidDataException error){throw new IOException("Повреждён архив v8-runner.",error);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
