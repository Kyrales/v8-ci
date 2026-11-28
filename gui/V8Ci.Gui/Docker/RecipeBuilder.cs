using System.IO;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public sealed class RecipeBuilder
{
    internal static bool MatchesSourceRequirements(string dockerfile, bool requiresEdt)
    {
        var marker = Regex.Match(dockerfile, "(?m)^LABEL v8-ci\\.requires-edt=\"(true|false)\"\\s*$");
        if (marker.Success) return marker.Groups[1].Value == (requiresEdt ? "true" : "false");
        // Older built-in recipes always included EDT. Unknown/custom recipes need regeneration.
        return requiresEdt && dockerfile.Contains("COPY scripts/prune-edt-natives.sh /tmp/prune-edt-natives.sh", StringComparison.Ordinal)
            && dockerfile.Contains("/opt/1C/1CE/components/1cedt", StringComparison.Ordinal);
    }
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
    public IReadOnlyDictionary<string, string> Generate(ProjectIdentity project, DockerBuildSettings settings) => Generate(settings, remote: false);

    internal IReadOnlyDictionary<string, string> GenerateRemote(DockerBuildSettings settings) => Generate(settings, remote: true);

    internal IReadOnlyDictionary<string,string> GenerateRemoteOffline(DockerBuildSettings settings)
    {
        var files=new Dictionary<string,string>(Generate(settings,remote:true),StringComparer.Ordinal);
        const string key=".v8-ci/docker/Dockerfile";
        var recipe=files[key];
        var start=recipe.IndexOf("COPY scripts/install.sh",StringComparison.Ordinal);
        if(start<0)throw new IOException("Не найден этап установки локальных дистрибутивов в рецепте.");
        files[key]="ARG V8_CI_SYSTEM_IMAGE\nFROM ${V8_CI_SYSTEM_IMAGE}\n"+
            "SHELL [\"/bin/bash\", \"-o\", \"pipefail\", \"-c\"]\nENV DEBIAN_FRONTEND=noninteractive\n"+recipe[start..];
        return files;
    }

    internal const string RuntimeRunnerVersion = "__V8_CI_REMOTE_RUNNER_VERSION__";

    private IReadOnlyDictionary<string, string> Generate(DockerBuildSettings settings, bool remote)
    {
        var reference = Reference(settings);
        if (settings.BaseImage != DockerBuildSettings.DefaultBaseImage && settings.BaseImage != "ubuntu:22.04" ||
            !Regex.IsMatch(settings.OnecVersion, @"\A8\.[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z") ||
            settings.RequiresEdt && !Regex.IsMatch(settings.EdtVersion, @"\A[0-9]+(?:\.[0-9]+){1,3}\z") ||
            !(remote && settings.RunnerVersion == RuntimeRunnerVersion || Regex.IsMatch(settings.RunnerVersion, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][a-zA-Z0-9.-]+)*\z")) || settings.SeedMode is not ("file" or "server"))
            throw new InvalidOperationException("Для шаблона нужны закреплённый образ Astra UBI18, версия платформы 1С в формате 8.x.x.x, числовая версия EDT и версия v8-runner в формате x.y.z для Linux x64. Для другой базы выберите собственный Dockerfile.");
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
        string Template(string name) => DockerRecipeTemplate.Render(name, replacements, settings.RequiresEdt);
        var result = new Dictionary<string, string> {
            [".v8-ci/docker/Dockerfile"] = Template("Dockerfile"), [".v8-ci/docker/.dockerignore"] = Template("dockerignore"),
            [".v8-ci/docker/scripts/install.sh"] = Template("install.sh"), [".v8-ci/docker/scripts/entrypoint.sh"] = Template("entrypoint.sh"),
            [".v8-ci/docker/build.env"] = $"CI_IMAGE={reference}\nONEC_VERSION={settings.OnecVersion}\n" +
                (settings.RequiresEdt ? $"EDT_VERSION={settings.EdtVersion}\n" : "") + $"V8_RUNNER_VERSION={settings.RunnerVersion}\nSEED_MODE={settings.SeedMode}\nPUSH_IMAGE=false\nDOCKER_SYSTEM_PRUNE=false\n" };
        if (settings.RequiresEdt) result[".v8-ci/docker/scripts/prune-edt-natives.sh"] = Template("prune-edt-natives.sh");
        return result;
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
