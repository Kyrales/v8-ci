using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Docker;

public sealed class ComponentImageRecipe
{
    internal static void ValidateReference(string reference)
    {
        if (reference.Length is 0 or > 1024 || reference.Contains("://", StringComparison.Ordinal) || !Regex.IsMatch(reference, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z"))
            throw new InvalidOperationException("Укажите полную ссылку на Docker-образ без переменных и управляющих символов.");
    }

    public IReadOnlyDictionary<string, string> Generate(DockerBuildSettings settings, string platformReference, string edtReference)
    {
        ValidateReference(platformReference); ValidateReference(edtReference);
        _ = new RecipeBuilder().Reference(settings);
        if (!Regex.IsMatch(settings.OnecVersion, @"\A8\.[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Regex.IsMatch(settings.EdtVersion, @"\A[0-9]+(?:\.[0-9]+){1,3}\z") || settings.SeedMode is not ("file" or "server"))
            throw new InvalidOperationException("Укажите версии компонентов и формат исходной базы.");
        ScriptAdapter.ValidateControlledBuildArguments(new Dictionary<string, string> { ["V8_RUNNER_REPOSITORY"] = settings.RunnerRepository, ["V8_RUNNER_REV"] = settings.RunnerRevision });
        var replacements = new Dictionary<string, string> { ["PLATFORM_IMAGE"] = platformReference, ["EDT_IMAGE"] = edtReference,
            ["ONEC_VERSION"] = settings.OnecVersion, ["EDT_VERSION"] = settings.EdtVersion, ["SEED_FILE"] = settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD" };
        string Template(string name)
        {
            using var stream = typeof(ComponentImageRecipe).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Docker." + name + ".template") ?? throw new IOException("Не найден встроенный рецепт образа.");
            using var reader = new StreamReader(stream); var text = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            foreach (var pair in replacements) text = text.Replace("{{" + pair.Key + "}}", pair.Value, StringComparison.Ordinal);
            return text;
        }
        return new Dictionary<string, string> { ["Dockerfile"] = Template("components.Dockerfile"), ["entrypoint.sh"] = Template("components.entrypoint.sh"),
            [".dockerignore"] = "*\n!Dockerfile\n!entrypoint.sh\n!base-ib.tar.gz\n!v8-ci\n" };
    }

    public static string CreateWorkspace(string? storageRoot = null)
    {
        var parent = Path.GetFullPath(storageRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci", "docker-operations"));
        // Validate the existing ancestry before creating anything, then the resulting path again.
        for (var current = parent; current is not null; current = Path.GetDirectoryName(current))
            if (File.Exists(current) || Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Каталог сборки проходит через ссылку или занят файлом.");
        Directory.CreateDirectory(parent);
        // Packaged Windows hosts may redirect LocalAppData writes into their private
        // package store without a filesystem reparse point. Freeze that actual path
        // for the OS-selected store; caller-selected roots must already be canonical.
        if (storageRoot is null) parent = V8Ci.Gui.Projects.ProjectCatalog.FinalPath(parent);
        SeedPreparation.RequireRegular(parent);
        var path = Path.Combine(parent, "v8-ci-docker-context-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var identity in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        if (storageRoot is null) path = V8Ci.Gui.Projects.ProjectCatalog.FinalPath(path);
        SeedPreparation.RequireRegular(path);
        return path;
    }

    public static IReadOnlyDictionary<string, string> BuildArguments(DockerBuildSettings settings)
    {
        var arguments = new Dictionary<string, string> { ["V8_RUNNER_REPOSITORY"] = settings.RunnerRepository, ["V8_RUNNER_REV"] = settings.RunnerRevision };
        ScriptAdapter.ValidateControlledBuildArguments(arguments);
        return arguments;
    }

    public async Task<string> PrepareContextAsync(DockerBuildSettings settings, string platformReference, string edtReference,
        PreparedSeed seed, string ownedDirectory, CancellationToken ct)
    {
        var recipe = Generate(settings, platformReference, edtReference);
        var root = Path.GetFullPath(ownedDirectory); SeedPreparation.RequireRegular(root);
        if (!Regex.IsMatch(Path.GetFileName(root), @"\Av8-ci-docker-context-[a-f0-9]{32}\z"))
            throw new IOException("Используйте отдельный каталог операции GUI.");
        var payload = Path.GetFullPath(seed.PayloadPath); SeedPreparation.RequireRegular(payload);
        var expectedName = settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD";
        if (!payload.Equals(Path.Combine(root, "payload", expectedName), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Используйте базу, подготовленную внутри этой операции.");
        var context = Path.Combine(root, "context");
        if (Directory.Exists(context) || File.Exists(context)) throw new IOException("Контекст этой операции уже подготовлен.");
        Directory.CreateDirectory(context); SeedPreparation.RequireRegular(context);
        await CiImageRuntime.StageAsync(context, ct);
        foreach (var pair in recipe) await File.WriteAllTextAsync(Path.Combine(context, pair.Key), pair.Value, new System.Text.UTF8Encoding(false), ct);
        await using (var source = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (source.Length is <= 0 or > SeedPreparation.MaximumBytes) throw new IOException("Подготовленная база должна быть непустой и не превышать 16 GiB.");
            await using var output = new FileStream(Path.Combine(context, "base-ib.tar.gz"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
            await using var gzip = new GZipStream(output, CompressionLevel.Fastest);
            await using var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, expectedName)
            {
                DataStream = source, Uid = 999, Gid = 999, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                ModificationTime = DateTimeOffset.UnixEpoch, UserName = "", GroupName = ""
            };
            await writer.WriteEntryAsync(entry, ct);
        }
        return context;
    }
}
