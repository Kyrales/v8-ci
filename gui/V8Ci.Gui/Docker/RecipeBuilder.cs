using System.IO;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public sealed class RecipeBuilder
{
    public string Reference(DockerBuildSettings settings)
    {
        if (!Regex.IsMatch(settings.Registry, @"\A(?:[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*)?\z") ||
            !Regex.IsMatch(settings.Repository, @"\A[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*\z") ||
            !Regex.IsMatch(settings.Tag, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z"))
            throw new InvalidOperationException("Проверьте registry, repository и tag образа.");
        var reference = (settings.Registry.Length == 0 ? "" : settings.Registry + "/") + settings.Repository + ":" + settings.Tag;
        if (reference.Length > 1024) throw new InvalidOperationException("Имя образа слишком длинное.");
        return reference;
    }
    public IReadOnlyDictionary<string, string> Generate(ProjectIdentity project, DockerBuildSettings settings)
    {
        var reference = Reference(settings);
        if (settings.BaseImage != DockerBuildSettings.DefaultBaseImage && settings.BaseImage != "ubuntu:22.04" ||
            !Regex.IsMatch(settings.OnecVersion, @"\A8\.[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z") ||
            !Regex.IsMatch(settings.EdtVersion, @"\A2026\.1\.[0-9]+\z") ||
            !Regex.IsMatch(settings.RunnerVersion, @"\A0\.11\.[0-9]+\z") || settings.SeedMode is not ("file" or "server"))
            throw new InvalidOperationException("Для шаблона нужны закреплённый образ Astra UBI18, версия платформы 1С в формате 8.x.x.x, EDT 2026.1 и v8-runner 0.11 для Linux x64. Для другой базы выберите собственный Dockerfile.");
        var extra = new HashSet<string>(["curl", "git", "postgresql-client", "unzip"], StringComparer.Ordinal);
        if (settings.Packages.Count > 16 || settings.Packages.Any(package => !extra.Contains(package)))
            throw new InvalidOperationException("Выберите пакеты из поддерживаемого списка.");
        var gtk = "libgtk-3-0";
        var glib = "libglib2.0-0";
        var webkit = "libwebkit2gtk-4.0-37";
        var packages = "locales ca-certificates " + gtk + " " + glib + " " + webkit + " fonts-liberation fontconfig libfontconfig1 libodbc2 libgsf-1-114 libsm6 libglu1-mesa libxtst6 dbus-x11 iproute2 xvfb xkb-data libimlib2 libxcomposite1 libxfixes3 libxinerama1";
        if (settings.Packages.Count != 0) packages += " " + string.Join(' ', settings.Packages.Distinct(StringComparer.Ordinal));
        var replacements = new Dictionary<string, string> { ["BASE_IMAGE"] = DockerBuildSettings.DefaultBaseImage, ["PACKAGES"] = packages,
            ["ONEC_VERSION"] = settings.OnecVersion, ["ONEC_BRANCH"] = string.Join('.', settings.OnecVersion.Split('.').Take(3)),
            ["EDT_VERSION"] = settings.EdtVersion, ["RUNNER_VERSION"] = settings.RunnerVersion,
            ["SEED_FILE"] = settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD" };
        string Template(string name)
        {
            using var stream = typeof(RecipeBuilder).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Docker." + name + ".template")
                ?? throw new IOException("Не найден шаблон сборки.");
            using var reader = new StreamReader(stream); var text = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            foreach (var pair in replacements) text = text.Replace("{{" + pair.Key + "}}", pair.Value, StringComparison.Ordinal);
            return text;
        }
        return new Dictionary<string, string> {
            [".v8-ci/docker/Dockerfile"] = Template("Dockerfile"), [".v8-ci/docker/.dockerignore"] = Template("dockerignore"),
            [".v8-ci/docker/scripts/install.sh"] = Template("install.sh"), [".v8-ci/docker/scripts/entrypoint.sh"] = Template("entrypoint.sh"),
            [".v8-ci/docker/scripts/prune-edt-natives.sh"] = Template("prune-edt-natives.sh"),
            [".v8-ci/docker/build.env"] = $"CI_IMAGE={reference}\nONEC_VERSION={settings.OnecVersion}\nEDT_VERSION={settings.EdtVersion}\nV8_RUNNER_VERSION={settings.RunnerVersion}\nSEED_MODE={settings.SeedMode}\nPUSH_IMAGE=false\nDOCKER_SYSTEM_PRUNE=false\n" };
    }
    public async Task PrepareDraftsAsync(DocumentSet documents, DockerBuildSettings settings, CancellationToken ct)
    {
        var generated = Generate(documents.Project, settings);
        var files = new List<(ConfigurationDocument Document, string Text)>();
        foreach (var pair in generated)
        {
            var path = Path.Combine(documents.Project.RepositoryPath, pair.Key);
            var role = pair.Key.EndsWith("/Dockerfile", StringComparison.Ordinal) ? DocumentRole.Dockerfile : DocumentRole.DockerBuildFile;
            var document = await documents.AddDocumentAsync(path, role, ct);
            if (document.Role != role || document.IsReadOnly || document.HasExternalChange) throw new IOException("Файл рецепта занят или изменён извне.");
            files.Add((document, pair.Value));
        }
        ct.ThrowIfCancellationRequested();
        foreach (var file in files) documents.ProposeRewrite(file.Document.Path, file.Text);
    }
}
