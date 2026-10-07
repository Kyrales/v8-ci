using System.IO;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Docker;

public sealed record LegacyBuildEnvDraft(IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, string> Credentials, IReadOnlyDictionary<string, bool> Flags, IReadOnlyList<string> Notices);

public static class LegacyBuildEnvImport
{
    public const int MaximumCharacters = 64 * 1024;
    public static LegacyBuildEnvDraft Parse(string text, string workingDirectory, string? existingTag = null)
    {
        if (text.Length > MaximumCharacters || !Path.IsPathFullyQualified(workingDirectory))
            throw new IOException("Укажите абсолютный рабочий каталог; файл параметров не должен превышать 64 KiB.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim(); if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.Any(char.IsControl)) throw new IOException("В файле параметров есть управляющие символы.");
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var match = Regex.Match(line, @"\A([A-Za-z_][A-Za-z_0-9]*)\s*=\s*(.*)\z");
            if (!match.Success) throw new IOException("Файл должен содержать только строки ИМЯ=значение и комментарии.");
            var name = match.Groups[1].Value; var value = match.Groups[2].Value;
            var literal = value.StartsWith('\'');
            if (value.StartsWith('\'') || value.StartsWith('"'))
            {
                var end = value.IndexOf(value[0], 1);
                if (end < 0 || (value[(end + 1)..].Trim() is { Length: > 0 } tail && !tail.StartsWith('#')))
                    throw new IOException("Проверьте кавычки в параметре " + name + ".");
                value = value[1..end];
            }
            else
            {
                var comment = Regex.Match(value, @"\s+#");
                if (comment.Success) value = value[..comment.Index].TrimEnd();
                if (value.Any(char.IsWhiteSpace) || value.IndexOfAny(['\'', '"', ';', '&', '|', '<', '>']) >= 0)
                    throw new IOException("Заключите значение параметра " + name + " в кавычки.");
            }
            if ((!literal && value.IndexOfAny(['$', '`']) >= 0) || value.Length > 4096 || !values.TryAdd(name, value) || values.Count > 256)
                throw new IOException("Параметр " + name + " повторяется, слишком длинный или содержит shell-выражение.");
        }
        string Required(string name) => values.GetValueOrDefault(name) is { Length: > 0 } value ? value : throw new IOException("В файле не задан " + name + ".");
        string Absolute(string path) => Path.GetFullPath(path, workingDirectory);
        bool Flag(string name, bool fallback = false)
        {
            if (!values.TryGetValue(name, out var value) || value.Length == 0) return fallback;
            if (!bool.TryParse(value, out var flag)) throw new IOException("Параметр " + name + " должен быть true или false.");
            return flag;
        }
        var registry = Required("DOCKER_REGISTRY_URL").TrimEnd('/'); var repository = Required("CI_IMAGE_NAME");
        var platform = Required("ONEC_VERSION"); var edt = Required("EDT_VERSION"); var server = Flag("ServerMode1C");
        var generatedTag = platform + "_" + edt + values.GetValueOrDefault("CI_SUFFIX", "") + (server ? "_dt" : "");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = "components", ["buildMethod"] = "components", ["registry"] = registry, ["repository"] = repository,
            ["tag"] = existingTag ?? generatedTag, ["components.onecVersion"] = platform, ["components.edtVersion"] = edt,
            ["components.platformImage"] = registry + "/onec-platform:" + platform, ["components.edtImage"] = registry + "/edt:" + edt,
            ["distributions.seed"] = Absolute(Required("BASE_IB_PATH")), ["seed"] = server ? "server" : "file",
            ["script.runnerRepository"] = values.GetValueOrDefault("V8_RUNNER_REPOSITORY", "https://github.com/Kyrales/v8-runner-rust.git"),
            ["script.runnerRevision"] = values.GetValueOrDefault("V8_RUNNER_REV", "develop")
        };
        fields["components.designerPath"] = values.GetValueOrDefault("ONEC_DESIGNER_PATH") is { Length: > 0 } designer ? Absolute(designer) : "";
        _ = new ComponentImageRecipe().Generate(new DockerBuildSettings { Registry = registry, Repository = repository, Tag = fields["tag"],
            OnecVersion = platform, EdtVersion = edt, SeedMode = fields["seed"], RunnerRepository = fields["script.runnerRepository"], RunnerRevision = fields["script.runnerRevision"] }, fields["components.platformImage"], fields["components.edtImage"]);
        var credentials = values.Where(pair => ScriptAdapter.IsLegacyCredential(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var notices = new List<string>();
        var supported = new HashSet<string>(["DOCKER_REGISTRY_URL", "CI_IMAGE_NAME", "ONEC_VERSION", "EDT_VERSION", "BASE_IB_PATH", "ServerMode1C", "ONEC_DESIGNER_PATH",
            "V8_RUNNER_REPOSITORY", "V8_RUNNER_REV", "CI_SUFFIX", "NO_CACHE", "REBUILD_ONEC_PLATFORM", "REBUILD_EDT", "PUSH_IMAGE", "DOCKER_SYSTEM_PRUNE"], StringComparer.Ordinal);
        foreach (var name in values.Keys.Where(name => !supported.Contains(name) && !credentials.ContainsKey(name))) notices.Add("Не перенесён параметр: " + name + ".");
        foreach (var name in new[] { "REBUILD_ONEC_PLATFORM", "REBUILD_EDT", "PUSH_IMAGE", "DOCKER_SYSTEM_PRUNE" })
            if (Flag(name)) notices.Add(name + ": встроенная сборка не пересобирает компоненты, не публикует образ и не очищает Docker.");
        if (credentials.Keys.Any(name => name.StartsWith("DOCKER_", StringComparison.Ordinal))) notices.Add("Доступ к registry использует текущий вход Docker; импортированные пароли доступны в защищённых параметрах.");
        if (existingTag is not null && existingTag != generatedTag) notices.Add("Сохранён ранее заданный тег итогового образа.");
        return new(fields, credentials, new Dictionary<string, bool> { ["noCache"] = Flag("NO_CACHE") }, notices);
    }
}
