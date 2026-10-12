using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Configuration;

// Paths in .v8-ci/gui/docker.json are based on the selected repository,
// independent of the location of the preferences document.
internal static class DockerSettingsFields
{
    internal static bool IsPath(string path) => path is "dockerfilePath" or "dockerignorePath" or "buildEnvPath" or "contextPath" or
        "script.path" or "script.cwd" or "script.repository" or "script.executable" or "components.designerPath" || path.StartsWith("distributions.", StringComparison.Ordinal) || Regex.IsMatch(path, @"\AcontextInputs\.[0-9]+\.source\z");
    internal static bool IsExecutableAlias(string text) => text is "pwsh" or "pwsh.exe" or "bash" or "bash.exe";
    internal static bool IsRecipe(string path) => path is "dockerfilePath" or "dockerignorePath" or "buildEnvPath" or "script.path";
    internal static bool Known(string path, JsonNode? value)
    {
        if (path == "version") return value is JsonValue version && version.TryGetValue<int>(out var number) && number == 1;
        if (path is "noCache" or "pullBase" or "applyAfterPull" or "applyAfterBuild" or "script.rebuildPlatform" or "script.rebuildEdt") return value is JsonValue boolean && boolean.TryGetValue<bool>(out _);
        if (path == "packages") return value is JsonValue packages && packages.TryGetValue<string>(out var packageText) && packageText.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(package => package is "curl" or "git" or "postgresql-client" or "unzip");
        if (path == "profile" && value is null) return true;
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text)) return false;
        if (IsPath(path)) return !text.Contains('\0') && !text.Contains('\r') && !text.Contains('\n');
        if (Regex.IsMatch(path, @"\AcontextInputs\.[0-9]+\.target\z")) return text.Length is > 0 and <= 4096 && !text.Any(char.IsControl) && !text.Contains(':') && !text.Split(['/', '\\']).Any(part => part is "" or "." or "..");
        if (path is "mode" or "buildMethod") return text is "ready" or "generated" or "dockerfile" or "script" or "components";
        if (path == "envVariable") return Security.EnvDocument.ValidName(text);
        if (path == "profile") return text.Length is > 0 and <= 256 && !text.Any(char.IsControl);
        if (path == "seed") return text is "file" or "server";
        if (path == "script.adapter") return text is "controlled" or "legacy" or "custom";
        if (path == "script.projectName") return Regex.IsMatch(text,@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z");
        if (path == "script.runnerRevision") return Regex.IsMatch(text,@"\A[A-Za-z0-9][A-Za-z0-9._/-]*\z") && !text.Contains("..",StringComparison.Ordinal);
        if (path == "script.runnerRepository") return Uri.TryCreate(text,UriKind.Absolute,out var repository) && repository.Scheme=="https" && repository.UserInfo.Length==0 && repository.Query.Length==0 && repository.Fragment.Length==0;
        if (path is "onecVersion" or "edtVersion" or "components.onecVersion" or "components.edtVersion") return Regex.IsMatch(text, @"\A[0-9]+(?:\.[0-9]+)*\z", RegexOptions.CultureInvariant);
        if (path is "registry" or "repository" or "tag" or "baseImage" or "imageReference" or "runnerVersion" or "dockerContext" or "components.platformImage" or "components.edtImage" || path.StartsWith("packages.", StringComparison.Ordinal))
        {
            var literal = Regex.Replace(text, @"\$\{[A-Za-z_][A-Za-z0-9_]*\}", "variable", RegexOptions.CultureInvariant);
            return Regex.IsMatch(literal, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:@+-]*\z", RegexOptions.CultureInvariant) && !literal.Contains("://", StringComparison.Ordinal);
        }
        return false;
    }
    internal static string? ImageReference(JsonNode? settings)
    {
        static string? Read(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (Read(settings?["imageReference"]) is { Length: > 0 } reference) return reference;
        if (Read(settings?["repository"]) is not { Length: > 0 } repository) return null;
        var registry = Read(settings?["registry"]);
        return (string.IsNullOrEmpty(registry) ? "" : registry.TrimEnd('/') + "/") + repository + ":" + (Read(settings?["tag"]) ?? "latest");
    }
}
