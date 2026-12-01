using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Collections.ObjectModel;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public sealed record PreparedOnecImagesRecipe(string ContextDirectory, string SourceRevision,
    IReadOnlyDictionary<string,string> SourceHashes, IReadOnlyDictionary<string,string> BuildArguments);

public sealed class OnecImagesRecipe
{
    public const string SupportedRevision = "9f60e6f2040a9fb5b68416bd8b9e4961c358ccc7";
    private static readonly IReadOnlyDictionary<string,string> SupportedHashes = new ReadOnlyDictionary<string,string>(new Dictionary<string,string>
    {
        ["build-ci.ps1"] = "1993C6BAAD796A77D54078465E5FA3CD63EFE4DEBB566ECB02CB18A318EA83CC",
        ["src/build-ci.sh"] = "D448A356CE3755CBE60CB51C998ECAD4B6A8899DF0A53410378A54E8B0A60DA1",
        ["src/ci/Dockerfile"] = "91E84EB7258C2A0C66C78CA10901B06DF0532C2B03BB35A74B028BC3CB003ECD",
        ["src/ci/entrypoint.sh"] = "1A3D52060EAA1780DB480A78B2228137D438A6730A99F809D2C7DEAF5F060B8F"
    });

    public async Task<PreparedOnecImagesRecipe> PrepareAsync(ProjectIdentity project, DockerBuildSettings settings, CancellationToken ct)
    {
        var arguments = new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["DOCKER_REGISTRY_URL"] = settings.Registry, ["CI_IMAGE_NAME"] = settings.Repository,
            ["CI_PROJECT_NAME"] = settings.ProjectName.Length == 0 ? Path.GetFileName(project.RepositoryPath) : settings.ProjectName,
            ["ONEC_VERSION"] = settings.OnecVersion, ["EDT_VERSION"] = settings.EdtVersion,
            ["V8_RUNNER_REPOSITORY"] = settings.RunnerRepository, ["V8_RUNNER_REV"] = settings.RunnerRevision,
            ["SERVER_MODE_1C"] = settings.SeedMode == "server" ? "true" : "false",
            ["BUILD_DATE"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
        };
        ScriptAdapter.ValidateControlledBuildArguments(arguments);
        _ = new RecipeBuilder().Reference(settings);
        if (settings.SeedMode is not ("file" or "server")) throw new InvalidOperationException("Выберите seed file или server.");
        var root = Path.GetFullPath(settings.OnecImagesDirectory, project.RepositoryPath);
        if (settings.OnecImagesDirectory.Length == 0 || !Directory.Exists(root)) throw new IOException("Выберите каталог onec-images.");
        var hashes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        string? dockerfile = null;
        foreach (var (relative, expected) in SupportedHashes)
        {
            var path = RegularFile(project, Path.Combine(root, relative));
            using var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.Asynchronous);
            if (stream.Length > 1024 * 1024) throw new IOException("Файл рецепта слишком большой.");
            var bytes = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(bytes,ct);
            var actual = Convert.ToHexString(SHA256.HashData(bytes));
            if (actual != expected) throw new InvalidOperationException("Версия onec-images отличается от поддерживаемого рецепта: " + relative);
            hashes[path] = actual;
            if (relative == "src/ci/Dockerfile") dockerfile = new UTF8Encoding(false,true).GetString(bytes).Replace("\r\n","\n",StringComparison.Ordinal);
        }
        var seed = RegularFile(project, settings.SeedPath);
        if (Path.GetFileName(seed).StartsWith(".env",StringComparison.OrdinalIgnoreCase) || seed.EndsWith(".lic",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Выберите файл seed-базы.");
        var temporary = V8Ci.Gui.Storage.UserStorage.CreateTemporaryDirectory("v8-ci-seed-archive-");
        var archive = Path.Combine(temporary,"base-ib.tar.gz");
        try
        {
            await using (var source = new FileStream(seed,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,FileOptions.Asynchronous))
            {
                if (source.Length is 0 or > 16L*1024*1024*1024) throw new IOException("Проверьте размер seed-базы.");
                await using var output = new FileStream(archive,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,FileOptions.Asynchronous);
                await using var gzip = new GZipStream(output,CompressionLevel.Fastest);
                await using var writer = new TarWriter(gzip,TarEntryFormat.Pax,leaveOpen:true);
                var entry = new PaxTarEntry(TarEntryType.RegularFile,settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD")
                    { DataStream = source, Uid = 999, Gid = 999, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
                await writer.WriteEntryAsync(entry,ct);
            }
            var contextSettings = settings with { Method = "dockerfile", ContextInputs =
                [new(Path.Combine(root,"src/ci/entrypoint.sh"),"src/ci/entrypoint.sh"), new(archive,"build/docker-context/" + arguments["CI_PROJECT_NAME"] + "/base-ib.tar.gz")] };
            var context = await BuildContext.PrepareExistingAsync(project,contextSettings,new Dictionary<string,string>
                { ["Dockerfile"] = dockerfile!, [".dockerignore"] = "**\n!Dockerfile\n!src/\n!src/ci/\n!src/ci/entrypoint.sh\n!build/\n!build/docker-context/\n!build/docker-context/**\n" },ct);
            var copied = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(context,"src/ci/entrypoint.sh"),ct)));
            if (copied != SupportedHashes["src/ci/entrypoint.sh"]) throw new IOException("Исходный entrypoint изменился при подготовке контекста.");
            return new(context,SupportedRevision,new ReadOnlyDictionary<string,string>(hashes),new ReadOnlyDictionary<string,string>(arguments));
        }
        finally { if (File.Exists(archive)) File.Delete(archive); Directory.Delete(temporary); }
    }

    private static string RegularFile(ProjectIdentity project, string value)
    {
        if (value.Length == 0 || value.Any(char.IsControl)) throw new IOException("Выберите файл рецепта или seed-базы.");
        var path = Path.GetFullPath(value,project.RepositoryPath);
        if (!File.Exists(path)) throw new IOException("Файл не найден.");
        for (var current=path;current is not null;current=Path.GetDirectoryName(current))
            if ((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0) throw new IOException("Путь проходит через ссылку или junction.");
        if (!ProjectCatalog.FinalPath(path).Equals(path,StringComparison.OrdinalIgnoreCase)) throw new IOException("Файл изменился.");
        return path;
    }
}
