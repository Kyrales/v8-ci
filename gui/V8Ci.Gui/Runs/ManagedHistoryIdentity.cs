using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public static class ManagedHistoryIdentity
{
    private static readonly string[] ContextFields = ["provider", "project", "pipeline_id", "pipeline_number", "logical_job_name", "commit_sha", "ref_name", "ref_kind", "source", "actor", "pipeline_url"];
    public static bool ValidProject(string value)
    {
        if (value.Length > 1024 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        var parts = uri.AbsolutePath.Split('/').Skip(1).ToArray();
        return parts.Length >= 2 && parts.All(part => SafeComponent(part) && part == part.ToLowerInvariant()) &&
            value == uri.GetLeftPart(UriPartial.Authority) + "/" + string.Join('/', parts);
    }
    public static bool SafeComponent(string value) => value.Length is > 0 and <= 256 && value is not ("." or "..") &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
    public static bool Matches(ManagedHistoryBinding binding, string runRoot)
    {
        try
        {
            if (!SafeComponent(binding.RootId) || !ValidProject(binding.CiProjectIdentity)) return false;
            using var identity = Read(runRoot, "identity.json"); using var context = Read(runRoot, "ci-context.json");
            var i = identity.RootElement; var c = context.RootElement;
            if (i.EnumerateObject().Count() != 9 || !Hash(i.GetProperty("config_fingerprint").GetString()) ||
                !Hash(i.GetProperty("plan_sha256").GetString()) || !Hash(i.GetProperty("ci_context_sha256").GetString()) ||
                i.GetProperty("runner_instance_id").GetString() is not { Length: > 0 and <= 4096 }) return false;
            var binary = i.GetProperty("binary");
            if (binary.EnumerateObject().Count() != 4 || binary.GetProperty("product").GetString() != "v8-ci" ||
                binary.GetProperty("version").GetString() is not { Length: > 0 and <= 256 } || !Hash(binary.GetProperty("sha256").GetString()) ||
                binary.GetProperty("canonical_path").GetString() is not { } binaryPath || !Path.IsPathFullyQualified(binaryPath)) return false;
            if (i.GetProperty("project").GetString() != binding.CiProjectIdentity || c.GetProperty("project").GetString() != binding.CiProjectIdentity ||
                i.GetProperty("run_id").GetString() != Path.GetFileName(runRoot) || i.GetProperty("pipeline_id").GetString() != c.GetProperty("pipeline_id").GetString() ||
                i.GetProperty("commit_sha").GetString() != c.GetProperty("commit_sha").GetString()) return false;
            var pipeline = c.GetProperty("pipeline_id").GetString()!;
            if (!SafeComponent(pipeline) || c.GetProperty("provider").GetString() is not ("gitflic" or "gitlab") || c.GetProperty("ref_kind").GetString() is not ("branch" or "tag")) return false;
            var commit = c.GetProperty("commit_sha").GetString(); var reference = c.GetProperty("ref_name").GetString();
            if (commit is null || commit.Length is < 7 or > 64 || commit.Any(character => !Uri.IsHexDigit(character)) ||
                reference is null || reference.Length is 0 or > 1024 || reference.Any(char.IsControl)) return false;
            var projectKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding.CiProjectIdentity))).ToLowerInvariant();
            var expected = Path.GetFullPath(Path.Combine(binding.RootPath, projectKey, pipeline, i.GetProperty("run_id").GetString()!));
            if (!runRoot.Equals(expected, StringComparison.OrdinalIgnoreCase)) return false;
            return MatchesContextHash(c,i.GetProperty("ci_context_sha256").GetString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { return false; }
    }

    internal static bool MatchesContextHash(JsonElement context,string? expected)
    {
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (var field in ContextFields)
                {
                    var value = context.GetProperty(field); writer.WritePropertyName(field);
                    if (value.ValueKind == JsonValueKind.Null) writer.WriteNullValue();
                    else if (value.ValueKind == JsonValueKind.String) writer.WriteStringValue(value.GetString());
                    else throw new JsonException();
                }
                writer.WriteEndObject();
            }
            return Convert.ToHexString(SHA256.HashData(output.ToArray())).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
    private static bool Hash(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
    private static JsonDocument Read(string root, string relative)
    {
        var path = new ResultLinks().ResolveArtifact(root, relative) ?? throw new IOException();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int limit = 1024 * 1024;
        if (stream.Length > limit) throw new IOException();
        using var output = new MemoryStream(); var buffer = new byte[8192]; int count;
        while ((count = stream.Read(buffer)) != 0)
        { if (output.Length + count > limit) throw new IOException(); output.Write(buffer, 0, count); }
        var parsed = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(output.ToArray()));
        try { StrictJson.RequireUniqueKeys(parsed.RootElement); return parsed; } catch { parsed.Dispose(); throw; }
    }
}
