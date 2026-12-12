using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record DockerImage(string Reference, string Id, long SizeBytes, string Context, string Endpoint, string ContextFingerprint)
{
    public long? ListedSizeBytes { get; init; }
    public string ShortId => Id.StartsWith("sha256:", StringComparison.Ordinal) && Id.Length == 71 ? Id.Substring(7, 12) : Id;
    public string SizeLabel => SizeBytes >= 1024L * 1024 * 1024 ? $"{SizeBytes / (1024d * 1024 * 1024):0.##} GiB" : $"{SizeBytes / (1024d * 1024):0.##} MiB";
}
public sealed record DockerContextIdentity(string Context, string Endpoint, string Fingerprint);

public sealed class DockerClient(string executable, OperationSnapshot owner, IReadOnlyDictionary<string, string>? probeEnvironment = null)
{
    internal const string InspectFormat = "{\"Id\":{{json .Id}},\"Size\":{{json .Size}}}";
    internal const string ComponentFormat = "{\"Id\":{{json .Id}},\"Os\":{{json .Os}},\"Architecture\":{{json .Architecture}},\"Labels\":{{if .Config}}{{json (index .Config \"Labels\")}}{{else}}null{{end}}}";
    private readonly DockerRuntime runtime = new(executable, probeEnvironment);

    internal DockerClient(string executable, OperationSnapshot owner, IReadOnlyDictionary<string, string> probeEnvironment, TimeSpan probeTimeout)
        : this(executable, owner, probeEnvironment)
    {
        runtime = new(executable, probeEnvironment) { ProbeTimeout = probeTimeout };
    }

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
    public Task<IReadOnlyList<DockerImage>> ListImagesAsync(string context, CancellationToken ct) => ListImagesCoreAsync(context, true, ct);
    internal Task<IReadOnlyList<DockerImage>> ListImageReferencesAsync(string context, CancellationToken ct) => ListImagesCoreAsync(context, false, ct);
    private async Task<IReadOnlyList<DockerImage>> ListImagesCoreAsync(string context, bool includeSize, CancellationToken ct)
    {
        ValidateContext(context);
        var before = await runtime.InspectContextAsync(owner, context, ct).ConfigureAwait(false);
        var text = await runtime.ProbeAsync(owner, ["--context", context, "image", "ls", "--no-trunc", "--format", "{{json .}}"], ct).ConfigureAwait(false);
        var images = new List<DockerImage>(); var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var listedSizes = new Dictionary<string, long?>(StringComparer.Ordinal);
        var references = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var line in Lines(text))
        {
            using var parsed = Parse(line); var row = parsed.RootElement;
            var id = row.GetProperty("ID").GetString() ?? throw new JsonException(); ValidateId(id);
            listedSizes[id] = row.TryGetProperty("Size", out var listedSize) && listedSize.ValueKind == JsonValueKind.String ? DockerImageSize.Parse(listedSize.GetString()) : null;
            var repository = row.GetProperty("Repository").GetString() ?? throw new JsonException();
            var tag = row.GetProperty("Tag").GetString() ?? throw new JsonException();
            var reference = repository == "<none>" || tag == "<none>" ? id : repository + ":" + tag;
            ValidateReference(reference);
            if (!references.TryGetValue(reference, out var ids)) references[reference] = ids = new(StringComparer.Ordinal);
            ids.Add(id);
        }
        foreach (var (reference, ids) in references)
        {
            // Docker's containerd store may list an old manifest and its current index under one tag.
            var id = ids.Count == 1 ? ids.Single() : (await runtime.InspectAsync(owner, context, reference, ct).ConfigureAwait(false)).ImageId;
            if (!ids.Contains(id)) throw new IOException("Тег образа изменился во время чтения списка. Обновите список.");
            var size = 0L;
            if (includeSize && !sizes.TryGetValue(id, out size)) { size = await ReadSizeAsync(context, id, id, ct).ConfigureAwait(false); sizes.Add(id, size); }
            images.Add(new(reference, id, size, context, before.Endpoint, before.Fingerprint) { ListedSizeBytes = includeSize ? null : listedSizes.GetValueOrDefault(id) });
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
    public async Task<DockerImage> InspectComponentAsync(string context, string reference, string expectedVersion, bool edt, CancellationToken ct)
    {
        ComponentImageRecipe.ValidateReference(reference);
        if (!Regex.IsMatch(expectedVersion, edt ? @"\A[0-9]+(?:\.[0-9]+){1,3}\z" : @"\A8\.[0-9]+\.[0-9]+\.[0-9]+\z"))
            throw new ArgumentException("Укажите полную версию компонента.");
        var image = await InspectAsync(context, reference, ct).ConfigureAwait(false);
        using var metadata = Parse(await runtime.ProbeAsync(owner, ["--context", context, "image", "inspect", image.Id, "--format", ComponentFormat], ct).ConfigureAwait(false));
        ValidateComponentMetadata(metadata.RootElement, image.Id, expectedVersion, edt);
        if (image != await InspectAsync(context, reference, ct).ConfigureAwait(false)) throw new IOException("Компонент или Docker context изменился во время проверки.");
        return image;
    }
    internal static void ValidateComponentMetadata(JsonElement row, string imageId, string expectedVersion, bool edt)
    {
        if (row.GetProperty("Id").GetString() != imageId || row.GetProperty("Os").GetString() != "linux" || row.GetProperty("Architecture").GetString() != "amd64")
            throw new IOException("Компонент должен быть подтверждённым Linux-образом amd64.");
        string? version = null;
        if (row.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
        {
            if (labels.TryGetProperty(edt ? "edt.version" : "onec.version", out var specific)) version = specific.GetString();
            else if (!edt && labels.TryGetProperty("org.opencontainers.image.version", out var platform)) version = platform.GetString();
        }
        if (version != expectedVersion) throw new IOException((edt ? "Образ EDT" : "Образ платформы 1С") + ": версия не подтверждена или отличается от указанной.");
    }
    public async Task<DockerImage?> FindTagAsync(string context, string reference, CancellationToken ct)
    {
        ValidateContext(context); ValidateReference(reference); ComponentImageRecipe.ValidateReference(reference);
        if (reference.Contains('@') || reference.StartsWith("sha256:", StringComparison.Ordinal)) throw new ArgumentException("Укажите имя и тег образа.");
        var before = await InspectContextAsync(context, ct).ConfigureAwait(false);
        var rows = Lines(await runtime.ProbeAsync(owner, ["--context", context, "image", "ls", "--no-trunc", "--format", "{{json .}}", "--filter", "reference=" + reference], ct).ConfigureAwait(false));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in rows)
        {
            using var parsed = Parse(line); var row = parsed.RootElement;
            var found = row.GetProperty("Repository").GetString() + ":" + row.GetProperty("Tag").GetString(); ValidateReference(found);
            if (DockerResourceIdentity.Key(before.Endpoint, reference) != DockerResourceIdentity.Key(before.Endpoint, found)) throw new IOException("Docker вернул другой тег.");
            var candidate = row.GetProperty("ID").GetString() ?? throw new JsonException(); ValidateId(candidate);
            ids.Add(candidate);
        }
        if (before != await InspectContextAsync(context, ct).ConfigureAwait(false)) throw new IOException("Docker context изменился во время поиска тега.");
        if (ids.Count == 0) return null;
        var image = await InspectAsync(context, reference, ct).ConfigureAwait(false);
        if (!ids.Contains(image.Id) || image.Endpoint != before.Endpoint || image.ContextFingerprint != before.Fingerprint) throw new IOException("Docker tag изменился во время поиска.");
        return image;
    }
    public async Task<DockerImage?> FindDigestAsync(string context, string reference, CancellationToken ct)
    {
        ValidateContext(context); ValidateReference(reference); ComponentImageRecipe.ValidateReference(reference);
        if (!reference.Contains("@sha256:", StringComparison.Ordinal)) throw new ArgumentException("Укажите именованный digest образа.");
        var before = await InspectContextAsync(context, ct).ConfigureAwait(false);
        var rows = Lines(await runtime.ProbeAsync(owner, ["--context", context, "image", "ls", "--no-trunc", "--digests", "--format", "{{json .}}"], ct).ConfigureAwait(false));
        string? id = null;
        foreach (var line in rows)
        {
            using var parsed = Parse(line); var row = parsed.RootElement;
            var repository = row.GetProperty("Repository").GetString(); var digest = row.GetProperty("Digest").GetString();
            if (repository is null or "<none>" || digest is null or "<none>") continue;
            var found = repository + "@" + digest; ValidateReference(found);
            if (DockerResourceIdentity.Key(before.Endpoint, reference) != DockerResourceIdentity.Key(before.Endpoint, found)) continue;
            var candidate = row.GetProperty("ID").GetString() ?? throw new JsonException(); ValidateId(candidate);
            if (id is not null && id != candidate) throw new IOException("Docker вернул неоднозначный digest.");
            id = candidate;
        }
        if (before != await InspectContextAsync(context, ct).ConfigureAwait(false)) throw new IOException("Docker context изменился во время поиска digest.");
        if (id is null) return null;
        var image = await InspectAsync(context, reference, ct).ConfigureAwait(false);
        if (image.Id != id || image.Endpoint != before.Endpoint || image.ContextFingerprint != before.Fingerprint) throw new IOException("Docker digest изменился во время поиска.");
        return image;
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
