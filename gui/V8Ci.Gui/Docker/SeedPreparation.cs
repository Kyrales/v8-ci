using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public sealed record PreparedSeed(string PayloadPath, IReadOnlyDictionary<string, string?> SourceHashes);

public sealed class SeedPreparation(OperationRegistry registry, Action<CliOutput>? output = null,
    Func<string, string, string>? designerLocator = null, TimeSpan? timeout = null)
{
    public const long MaximumBytes = 16L * 1024 * 1024 * 1024;

    public static string FindDesigner(string version, string explicitPath)
    {
        if (!Regex.IsMatch(version, @"\A8\.[0-9]+\.[0-9]+\.[0-9]+\z")) throw new IOException("Укажите полную версию платформы для выгрузки базы.");
        var candidates = new List<string>();
        if (explicitPath.Length != 0) candidates.Add(Path.GetFullPath(explicitPath));
        else
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                if (root.Length != 0) candidates.Add(Path.Combine(root, "1cv8", version, "bin", "1cv8.exe"));
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                candidates.Add(Path.Combine(directory.Trim('"'), "1cv8.exe"));
        }
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate) || !Path.GetFileName(candidate).Equals("1cv8.exe", StringComparison.OrdinalIgnoreCase)) continue;
            RequireRegular(candidate);
            var metadata = FileVersionInfo.GetVersionInfo(candidate);
            var actual = $"{metadata.FileMajorPart}.{metadata.FileMinorPart}.{metadata.FileBuildPart}.{metadata.FilePrivatePart}";
            if (actual == version) return candidate;
        }
        throw new IOException("Не найдена Windows-платформа 1С версии " + version + ". Укажите её 1cv8.exe.");
    }

    internal static void RequireRegular(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь исходной базы или контекста изменился: " + path + " → " + ProjectCatalog.FinalPath(path));
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Путь проходит через ссылку или junction.");
    }

    public async Task<PreparedSeed> PrepareAsync(OperationSnapshot owner, DockerBuildSettings settings, string ownedDirectory, CancellationToken ct, Guid? reservationId = null)
    {
        if (settings.SeedMode is not ("file" or "server")) throw new IOException("Выберите формат базы в образе.");
        var root = Path.GetFullPath(ownedDirectory); RequireRegular(root);
        var source = Path.GetFullPath(settings.SeedPath, owner.Project.RepositoryPath);
        if (Directory.Exists(source)) source = Path.Combine(source, "1Cv8.1CD");
        RequireRegular(source);
        var isDt = source.EndsWith(".dt", StringComparison.OrdinalIgnoreCase);
        if (!isDt && !Path.GetFileName(source).Equals("1Cv8.1CD", StringComparison.OrdinalIgnoreCase) || isDt && settings.SeedMode != "server")
            throw new IOException("Выберите 1Cv8.1CD, каталог файловой ИБ или готовую выгрузку .dt для серверного режима.");
        var length = new FileInfo(source).Length;
        if (length is <= 0 or > MaximumBytes) throw new IOException("Исходная база должна быть непустой и не превышать 16 GiB.");
        // Resolve the platform before copying a potentially large database.
        var designer = settings.SeedMode == "server" && !isDt ? (designerLocator ?? FindDesigner)(settings.OnecVersion, settings.DesignerPath) : null;
        var payloadDirectory = Path.Combine(root, "payload"); Directory.CreateDirectory(payloadDirectory); RequireRegular(payloadDirectory);
        var payload = Path.Combine(payloadDirectory, settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD");
        var copy = designer is null ? payload : Path.Combine(root, "source", "1Cv8.1CD");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!); RequireRegular(Path.GetDirectoryName(copy)!);
        string hash;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (var destination = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
        {
            if (input.Length is <= 0 or > MaximumBytes) throw new IOException("Исходная база изменилась или превышает 16 GiB.");
            output?.Invoke(new(CliOutputStream.StandardOutput, "Копирование исходной базы"));
            await input.CopyToAsync(destination, ct); await destination.FlushAsync(ct); destination.Position = 0;
            hash = Convert.ToHexString(await SHA256.HashDataAsync(destination, ct));
        }
        var hashes = new Dictionary<string, string?> { [source] = hash };
        if (designer is null) return new(payload, hashes);
        var parameters = settings.BuildParameters ?? new Dictionary<string, string>();
        var user = parameters.GetValueOrDefault("ServerUser1C", ""); var password = parameters.GetValueOrDefault("ServerPassword1C", "");
        if (user.Any(char.IsControl) || password.Contains('\0')) throw new IOException("Проверьте параметры доступа к исходной базе.");
        var log = Path.Combine(root, "designer.log");
        var args = new List<string> { "DESIGNER", "/F", Path.GetDirectoryName(copy)!, "/DisableStartupMessages", "/DisableStartupDialogs", "/DumpIB", payload, "/Out", log };
        if (user.Length != 0) args.AddRange(["/N", user]);
        if (password.Length != 0) args.AddRange(["/P", password]);
        var secrets = owner.SensitiveValues.Concat(settings.BuildSensitiveValues).Concat(new[] { password }).Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        var id = reservationId ?? Guid.NewGuid();
        var snapshot = new OperationSnapshot(id, owner.Project, OperationKind.SeedPreparation, designer, args, root,
            DockerRuntime.CreateHostEnvironment(owner.Environment), [source], secrets, hashes, cancelProcessTree: true);
        CliInvocation? child = null; int? exit = null; var finished = false; var succeeded = false; var componentAttached = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(30));
        try
        {
            if (reservationId is null) await registry.ReserveAsync(snapshot, deadline.Token);
            child = await new CliClient().StartAsync(snapshot, deadline.Token);
            if (reservationId is null) registry.AttachProcess(id, child.Identity);
            else { registry.AttachComponentProcess(id, snapshot, child.Identity); componentAttached = true; }
            output?.Invoke(new(CliOutputStream.StandardOutput, "Выгрузка исходной базы в .dt"));
            await foreach (var line in child.Output.ReadAllAsync(deadline.Token)) output?.Invoke(line);
            exit = await child.Completion.WaitAsync(deadline.Token); finished = true;
            if (File.Exists(log) && new FileInfo(log).Length <= 4 * 1024 * 1024)
            {
                RequireRegular(log);
                foreach (var line in await File.ReadAllLinesAsync(log, ct))
                {
                    var masked = line;
                    foreach (var secret in secrets.SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).OrderByDescending(value => value.Length)) masked = masked.Replace(secret, "[скрыто]", StringComparison.Ordinal);
                    output?.Invoke(new(CliOutputStream.StandardOutput, masked));
                }
            }
            if (exit != 0) throw new IOException("Выгрузка базы завершилась с кодом " + exit + ". Проверьте журнал платформы.");
            RequireRegular(payload);
            if (new FileInfo(payload).Length is <= 0 or > MaximumBytes) throw new IOException("Платформа не создала непустую .dt в пределах 16 GiB.");
            succeeded = true;
            return new(payload, hashes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Выгрузка базы превысила 30 минут."); }
        finally
        {
            try
            {
                if (child is not null && !child.Completion.IsCompleted)
                { await child.SendCancelAsync(); exit = await child.Completion.WaitAsync(TimeSpan.FromSeconds(10)); finished = true; }
                if (componentAttached && child?.Completion.IsCompletedSuccessfully == true) registry.ObserveComponentProcessExit(id, child);
                if (reservationId is null && registry.Records.FirstOrDefault(record => record.Id == id) is { } record)
                {
                    if (child is null || finished) registry.Release(id, succeeded ? 0 : exit == 0 ? 1 : exit);
                    else registry.SetRecovered(record with { State = OperationState.Unknown });
                }
            }
            finally
            {
                // Never remove files until the process using the copy has demonstrably exited.
                if (child is null || finished)
                {
                    if (File.Exists(copy) && copy != payload) { RequireRegular(copy); File.Delete(copy); }
                    if (File.Exists(log)) { RequireRegular(log); File.Delete(log); }
                }
            }
        }
    }
}
