using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record DockerImage(string Reference, string Id, long SizeBytes, string Context, string Endpoint, string ContextFingerprint)
{
    public string ShortId => Id.StartsWith("sha256:", StringComparison.Ordinal) && Id.Length == 71 ? Id.Substring(7, 12) : Id;
    public string SizeLabel => SizeBytes >= 1024L * 1024 * 1024 ? $"{SizeBytes / (1024d * 1024 * 1024):0.##} GiB" : $"{SizeBytes / (1024d * 1024):0.##} MiB";
}
public sealed record DockerContextIdentity(string Context, string Endpoint, string Fingerprint);

public sealed class DockerClient(string executable, OperationSnapshot owner, IReadOnlyDictionary<string, string>? probeEnvironment = null)
{
    internal const string InspectFormat = "{\"Id\":{{json .Id}},\"Size\":{{json .Size}}}";
    private readonly DockerRuntime runtime = new(executable, probeEnvironment);
    public async Task<DockerContextIdentity> InspectContextAsync(string context, CancellationToken ct)
    {
        ValidateContext(context); var value = await runtime.InspectContextAsync(owner, context, ct).ConfigureAwait(false);
        return new(context, value.Endpoint, value.Fingerprint);
    }
    public async Task<IReadOnlyList<string>> ListContextsAsync(CancellationToken ct)
    {
        var text = await runtime.ProbeAsync(owner, ["context", "ls", "--format", "{{json .}}"], ct).ConfigureAwait(false);
        var values = new List<string>();
        foreach (var line in Lines(text))
        {
            using var parsed = Parse(line); var name = parsed.RootElement.GetProperty("Name").GetString() ?? throw new JsonException();
            ValidateContext(name); if (values.Contains(name, StringComparer.Ordinal)) throw new JsonException(); values.Add(name);
        }
        return values;
    }
    public async Task<string> CurrentContextAsync(CancellationToken ct)
    {
        var value = (await runtime.ProbeAsync(owner, ["context", "show"], ct).ConfigureAwait(false)).Trim();
        ValidateContext(value); return value;
    }
    public async Task<IReadOnlyList<DockerImage>> ListImagesAsync(string context, CancellationToken ct)
    {
        ValidateContext(context);
        var before = await runtime.InspectContextAsync(owner, context, ct).ConfigureAwait(false);
        var text = await runtime.ProbeAsync(owner, ["--context", context, "image", "ls", "--no-trunc", "--format", "{{json .}}"], ct).ConfigureAwait(false);
        var images = new List<DockerImage>(); var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in Lines(text))
        {
            using var parsed = Parse(line); var row = parsed.RootElement;
            var id = row.GetProperty("ID").GetString() ?? throw new JsonException(); ValidateId(id);
            var repository = row.GetProperty("Repository").GetString() ?? throw new JsonException();
            var tag = row.GetProperty("Tag").GetString() ?? throw new JsonException();
            var reference = repository == "<none>" || tag == "<none>" ? id : repository + ":" + tag;
            ValidateReference(reference);
            if (images.Any(image => image.Reference == reference)) throw new JsonException();
            if (!sizes.TryGetValue(id, out var size)) { size = await ReadSizeAsync(context, id, id, ct).ConfigureAwait(false); sizes.Add(id, size); }
            images.Add(new(reference, id, size, context, before.Endpoint, before.Fingerprint));
        }
        if (before != await runtime.InspectContextAsync(owner, context, ct).ConfigureAwait(false)) throw new IOException("Docker context изменился во время чтения списка.");
        return images.OrderBy(image => image.Reference, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public async Task<DockerImage> InspectAsync(string context, string reference, CancellationToken ct)
    {
        ValidateContext(context); ValidateReference(reference);
        var identity = await runtime.InspectAsync(owner, context, reference, ct).ConfigureAwait(false);
        var size = await ReadSizeAsync(context, identity.ImageId, identity.ImageId, ct).ConfigureAwait(false);
        if (!await runtime.IsCurrentAsync(owner, identity, ct).ConfigureAwait(false)) throw new IOException("Docker context или tag изменился во время проверки образа.");
        return new(reference, identity.ImageId, size, context, identity.Endpoint, identity.ContextFingerprint);
    }
    private async Task<long> ReadSizeAsync(string context, string reference, string expectedId, CancellationToken ct)
    {
        var text = await runtime.ProbeAsync(owner, ["--context", context, "image", "inspect", reference, "--format", InspectFormat], ct).ConfigureAwait(false);
        using var parsed = Parse(text); var result = parsed.RootElement;
        if (result.GetProperty("Id").GetString() != expectedId || !result.GetProperty("Size").TryGetInt64(out var size) || size < 0)
            throw new IOException("Docker не подтвердил ID и размер образа.");
        return size;
    }
    internal void ValidateReference(string reference)
    {
        if (reference.Length > 1024 || !Regex.IsMatch(reference, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z", RegexOptions.CultureInvariant) ||
            owner.SensitiveValues.Any(secret => secret.Length != 0 && reference.Contains(secret, StringComparison.Ordinal)))
            throw new ArgumentException("Укажите полное имя образа Docker без секретных значений.");
    }
    private static void ValidateContext(string context)
    { if (string.IsNullOrWhiteSpace(context) || context.Length > 256 || context.Any(char.IsControl)) throw new ArgumentException("Укажите Docker context."); }
    private static void ValidateId(string id)
    { if (!Regex.IsMatch(id, @"\Asha256:[a-f0-9]{64}\z", RegexOptions.CultureInvariant)) throw new IOException("Docker не вернул полный ID образа."); }
    private static string[] Lines(string text)
    {
        var rows = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length > 4096) throw new IOException("Docker вернул слишком большой список."); return rows;
    }
    private static JsonDocument Parse(string text)
    {
        var parsed = JsonDocument.Parse(text);
        try { StrictJson.RequireUniqueKeys(parsed.RootElement); return parsed; } catch { parsed.Dispose(); throw; }
    }
}
