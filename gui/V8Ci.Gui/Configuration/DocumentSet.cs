using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Projects;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Configuration;

public sealed class ExternalComparison
{
    internal DocumentSet Owner { get; }
    internal byte[]? Bytes { get; }
    internal string DraftHash { get; }
    public string Path { get; }
    public string DiskText { get; }
    public string DraftText { get; }
    internal string DiskDiffText { get; }
    internal string DraftDiffText { get; }
    internal ExternalComparison(DocumentSet owner, ConfigurationDocument document, byte[]? bytes)
    {
        Owner = owner; Path = document.Path; Bytes = bytes;
        var disk = new ConfigurationDocument(document.Path, document.Role, bytes, document.ProtectionAlias).OriginalText;
        DiskText = document.ReviewText(disk);
        DraftText = document.ReviewText(document.Draft); DraftHash = document.DraftHash;
        DiskDiffText = document.ReviewText(disk);
        DraftDiffText = document.ReviewText(document.Draft);
    }
}

public sealed class DocumentSet
{
    private const int MaximumDocumentBytes = 10 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, ConfigurationDocument> documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> testSettingsFormats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> formatDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loadedFormatPreferences = new(StringComparer.OrdinalIgnoreCase);
    private readonly FormatPreferences formatPreferences;
    private readonly SynchronizationContext? notificationContext = SynchronizationContext.Current;
    private readonly int notificationThreadId = Environment.CurrentManagedThreadId;
    private readonly HashSet<string> referencedTestSettings = new(StringComparer.OrdinalIgnoreCase);
    public ProjectIdentity Project { get; }
    public string ConfigurationRoot { get; }
    public string ConfigurationPath { get; }
    public IReadOnlyCollection<ConfigurationDocument> Documents => new ReadOnlyCollection<ConfigurationDocument>(documents.Values.ToArray());
    public IReadOnlyCollection<ConfigurationDocument> SourceDocuments => Documents.Where(document => !document.IsEnvironment && document.Role is not (DocumentRole.HostPolicy or DocumentRole.PolicyPreferences or DocumentRole.ImportPreferences or DocumentRole.Dockerfile or DocumentRole.DockerBuildFile or DocumentRole.DockerPreferences)).ToArray();
    public Projects.ImportGuard? ImportGuard { get; internal set; }
    public Security.PolicyWorkspace? HostPolicy { get; internal set; }
    public bool HasUnresolvedWrites { get; internal set; }
    internal RecoveryPackage? Recovery { get; set; }
    internal string? RecoveryPath { get; set; }
    public string? RecoveryDiagnostic { get; internal set; }
    public bool CanRestore => Recovery is not null;
    public IReadOnlyList<string> ReferenceDiagnostics { get; private set; } = [];
    public bool IsDirty => HasUnresolvedWrites || documents.Values.Any(d => d.IsDirty);
    public bool CanExecute => !IsDirty && ImportGuard?.IsBlocked != true && ReferenceDiagnostics.Count == 0 &&
        documents.Values.All(d => d.CanSave && !d.HasExternalChange && (d.OriginalBytes is not null || d.Role is DocumentRole.Dockerfile or DocumentRole.ProtectedEnvironment or DocumentRole.HostPolicy or DocumentRole.PolicyPreferences or DocumentRole.ImportPreferences or DocumentRole.DockerPreferences)) &&
        Get(ConfigurationPath).SchemaVersion == 2;
    public bool CanSave => documents.Values.Any(d => d.IsDirty) && documents.Values.All(d => !d.IsDirty || d.CanSave);
    public event EventHandler? Changed;

    private DocumentSet(ProjectIdentity project, string configurationPath, string? preferencesRoot)
    {
        Project = project; ConfigurationPath = configurationPath;
        ConfigurationRoot = Path.GetDirectoryName(configurationPath)!;
        formatPreferences = new FormatPreferences(project.Id, preferencesRoot);
    }

    // Validate a modal edit against a detached copy, including environment changes.
    internal DocumentSet StageSettingsCopy()
    {
        var copy = new DocumentSet(Project, ConfigurationPath, null);
        foreach (var source in Documents.Where(d => d.IsEnvironment ||
            d.Role is DocumentRole.Orchestrator or DocumentRole.Runner or DocumentRole.RunnerLocal))
            copy.documents.Add(source.Path, new ConfigurationDocument(source.Path, source.Role, null) { Draft = source.Draft });
        return copy;
    }

    // A copy builds permissions from its exact prepared bytes before publishing anything.
    internal static DocumentSet ForPolicy(ProjectIdentity project,string configurationPath,byte[] bytes)
    {
        var set=new DocumentSet(project,configurationPath,null);
        set.documents.Add(configurationPath,new ConfigurationDocument(configurationPath,DocumentRole.Orchestrator,bytes));
        return set;
    }

    public static Task<DocumentSet> LoadAsync(ProjectIdentity project, CancellationToken ct) =>
        LoadAsync(project, Path.Combine(project.RepositoryPath, "v8ci.yaml"), ct);

    public static async Task<DocumentSet> LoadAsync(ProjectIdentity project, string configurationPath, CancellationToken ct, string? recoveryRoot = null, string? preferencesRoot = null)
    {
        var set = new DocumentSet(project, DocumentPaths.Canonical(configurationPath), preferencesRoot);
        await set.AddDocumentAsync(set.ConfigurationPath, DocumentRole.Orchestrator, ct).ConfigureAwait(false);
        await set.RefreshRunnerReferencesAsync(ct).ConfigureAwait(false);
        await RecoveryJournal.LoadAsync(set, recoveryRoot ?? RecoveryJournal.DefaultRoot, ct).ConfigureAwait(false);
        await Projects.ImportGuard.LoadExistingAsync(set, ct).ConfigureAwait(false);
        return set;
    }

    public async Task ReloadSourceDocumentsAsync(CancellationToken ct)
    {
        var changes = new List<(ConfigurationDocument Document, byte[]? Bytes)>();
        foreach (var document in SourceDocuments)
        {
            var bytes = await ReadBytesAsync(document.Path, ct);
            if (RecoveryJournal.Hash(bytes) != RecoveryJournal.Hash(document.OriginalBytes)) changes.Add((document, bytes));
        }
        var conflicts = changes.Where(change => change.Document.IsDirty).ToArray();
        if (conflicts.Length > 0)
        {
            foreach (var change in conflicts) change.Document.MarkConflict();
            throw new InvalidOperationException("Файл изменён вне GUI и содержит несохранённые правки. Сохраните или сравните изменения перед повторной проверкой.");
        }
        foreach (var change in changes) change.Document.Reload(change.Bytes);
        if (Get(ConfigurationPath).IsSyntaxValid)
            await RefreshRunnerReferencesAsync(ct);
    }

    public async Task<ConfigurationDocument> AddDocumentAsync(string path, DocumentRole role, CancellationToken ct)
    {
        var canonical = Resolve(path);
        if (documents.TryGetValue(canonical, out var existing)) return existing;
        var bytes = await ReadBytesAsync(canonical, ct).ConfigureAwait(false);
        var document = new ConfigurationDocument(canonical, role, bytes, role == DocumentRole.ProtectedEnvironment ? Path.GetFullPath(path, ConfigurationRoot) : null);
        documents.Add(canonical, document);
        document.Changed += (_, _) => Notify();
        Notify();
        return document;
    }

    public string? GetFormat(ConfigurationDocument document)
    {
        if (document.Role != DocumentRole.TestSettings)
            return document.Role switch { DocumentRole.Orchestrator => "orchestrator", DocumentRole.Runner => "runner", DocumentRole.RunnerLocal => "runner-local", _ => null };
        if (!document.IsSyntaxValid) return null;
        try
        {
            using var json = JsonDocument.Parse(document.Draft);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (json.RootElement.TryGetProperty("$schema", out var schema) && schema.ValueKind == JsonValueKind.String &&
                schema.GetString() is "https://raw.githubusercontent.com/silverbulleters/vanessa-runner/develop/behavior-schema.json" or
                    "https://raw.githubusercontent.com/silverbulleters/vanessa-runner/master/behavior-schema.json") return "vanessa-runner";
            if (json.RootElement.TryGetProperty("Version", out var version) && version.ValueKind == JsonValueKind.String && version.GetString() == "1.2.041.1") return "vanessa";
        }
        catch (JsonException) { return null; }
        if (loadedFormatPreferences.Add(document.Path))
        {
            var preference = formatPreferences.Read(document.Path);
            if (preference.Format is { } stored) testSettingsFormats[document.Path] = stored;
            if (preference.Diagnostic is { } diagnostic) formatDiagnostics[document.Path] = diagnostic;
        }
        if (formatDiagnostics.ContainsKey(document.Path)) return null;
        if (testSettingsFormats.TryGetValue(document.Path, out var selected)) return selected;
        return null;
    }

    public void SetTestSettingsFormat(string path, string? format)
    {
        if (format is not (null or "vanessa" or "vanessa-runner")) throw new ArgumentException("Неподдерживаемый формат параметров тестов.");
        var document = Get(path);
        if (document.Role != DocumentRole.TestSettings) throw new InvalidOperationException("Выбор формата доступен только для параметров тестов.");
        formatPreferences.Save(document.Path, format);
        SetTestSettingsFormatDraft(document.Path, format);
    }

    internal void SetTestSettingsFormatDraft(string path, string? format)
    {
        if (format is not (null or "vanessa" or "vanessa-runner")) throw new ArgumentException("Неподдерживаемый формат параметров тестов.");
        var document = Get(path);
        if (document.Role != DocumentRole.TestSettings) throw new InvalidOperationException("Выбор формата доступен только для параметров тестов.");
        loadedFormatPreferences.Add(document.Path); formatDiagnostics.Remove(document.Path);
        if (format is null) testSettingsFormats.Remove(document.Path);
        else testSettingsFormats[document.Path] = format;
        Notify();
    }

    public string? GetFormatDiagnostic(string path) => formatDiagnostics.GetValueOrDefault(Get(path).Path);

    public async Task<bool> RefreshRunnerReferencesAsync(CancellationToken ct, bool retainDetachedDrafts = false)
    {
        try { return await RefreshRunnerReferencesCoreAsync(ct, retainDetachedDrafts).ConfigureAwait(false); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { ReferenceDiagnostics = ["Некорректный путь к файлу настроек проекта."]; Notify(); return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ReferenceDiagnostics = ["Не удалось прочитать связанный файл настроек."]; Notify(); return false; }
    }

    private async Task<bool> RefreshRunnerReferencesCoreAsync(CancellationToken ct, bool retainDetachedDrafts)
    {
        var previousReferences = documents.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previousDiagnostics = ReferenceDiagnostics.ToArray();
        var main = Get(ConfigurationPath);
        if (!main.IsSyntaxValid) return false;
        var reference = ReadYamlScalar(ConfigurationPath, ["project"]) ?? "v8project.yaml";
        var required = new Dictionary<string, DocumentRole>(StringComparer.OrdinalIgnoreCase);
        if (!reference.Contains("${", StringComparison.Ordinal))
        {
            var runner = Resolve(Path.GetFullPath(reference, ConfigurationRoot));
            required.Add(runner, DocumentRole.Runner);
            var local = Resolve(Path.Combine(Path.GetDirectoryName(runner)!, "v8project.local.yaml"));
            if (File.Exists(local)) required.TryAdd(local, DocumentRole.RunnerLocal);
            ReferenceDiagnostics = [];
        }
        else ReferenceDiagnostics = ["Для пути к файлу настроек проекта выберите источник переменных окружения."];
        var diagnostics = ReferenceDiagnostics.ToList();
        if (required.Any(entry => documents.TryGetValue(entry.Key, out var existing) && existing.Role != entry.Value))
        {
            ReferenceDiagnostics = [.. diagnostics, "Ссылка runner совпадает с другим файлом настроек."];
            Notify(); return false;
        }
        foreach (var entry in required.ToArray())
        {
            var runnerDocument = documents.GetValueOrDefault(entry.Key) ?? new ConfigurationDocument(entry.Key, entry.Value, await ReadBytesAsync(entry.Key, ct).ConfigureAwait(false));
            if (!runnerDocument.IsSyntaxValid) continue;
            var parameters = FindYaml(runnerDocument.YamlRoot, ["tests", "va", "params_path"]) as YamlScalarNode;
            if (string.IsNullOrEmpty(parameters?.Value)) continue;
            if (parameters.Value.Contains("${", StringComparison.Ordinal))
            { diagnostics.Add("Путь параметров тестов требует выбранного источника переменных окружения."); continue; }
            var path = Resolve(Path.GetFullPath(parameters.Value, Path.GetDirectoryName(entry.Key)!));
            if (required.ContainsKey(path) || string.Equals(path, ConfigurationPath, StringComparison.OrdinalIgnoreCase) ||
                documents.TryGetValue(path, out var known) && known.Role != DocumentRole.TestSettings)
            {
                if (!required.TryGetValue(path, out var role) || role != DocumentRole.TestSettings)
                    diagnostics.Add("Файл параметров тестов совпадает с другим файлом настроек.");
                continue;
            }
            required.Add(path, DocumentRole.TestSettings);
        }
        ReferenceDiagnostics = diagnostics;
        var obsolete = documents.Values.Where(d => (d.Role is DocumentRole.Runner or DocumentRole.RunnerLocal || referencedTestSettings.Contains(d.Path)) && !required.ContainsKey(d.Path)).ToArray();
        var retained = obsolete.Where(d => d.IsDirty || Recovery?.Files.Any(f => string.Equals(f.Path, d.Path, StringComparison.OrdinalIgnoreCase)) == true).ToArray();
        if (retained.Length > 0 && !retainDetachedDrafts)
        {
            ReferenceDiagnostics = [.. diagnostics, "Ссылка на файл изменена. Сначала сохраните или отбросьте черновики прежнего файла."];
            Notify(); return false;
        }
        foreach (var document in obsolete.Except(retained))
        {
            documents.Remove(document.Path); testSettingsFormats.Remove(document.Path);
            loadedFormatPreferences.Remove(document.Path); formatDiagnostics.Remove(document.Path);
        }
        foreach (var entry in required) await AddDocumentAsync(entry.Key, entry.Value, ct).ConfigureAwait(false);
        referencedTestSettings.Clear();
        foreach (var entry in required.Where(e => e.Value == DocumentRole.TestSettings)) referencedTestSettings.Add(entry.Key);
        foreach (var document in retained.Where(d => d.Role == DocumentRole.TestSettings)) referencedTestSettings.Add(document.Path);
        if (!previousReferences.SetEquals(documents.Keys) || !previousDiagnostics.SequenceEqual(ReferenceDiagnostics)) Notify();
        return true;
    }

    public ConfigurationDocument Get(string documentPath)
    {
        var full = Path.GetFullPath(documentPath, ConfigurationRoot);
        return documents.TryGetValue(full, out var known) ? known : documents[Resolve(full)];
    }
    private string Resolve(string path) => DocumentPaths.Canonical(Path.GetFullPath(path, ConfigurationRoot));
    public void SetDraft(string documentPath, string draft) => Get(documentPath).Draft = draft;
    public async Task<ExternalComparison> ReadExternalComparisonAsync(string documentPath, CancellationToken ct)
    {
        var document = Get(documentPath);
        if (!string.Equals(DocumentPaths.Canonical(document.Path), document.Path, StringComparison.OrdinalIgnoreCase)) throw new IOException();
        return new(this, document, await ReadBytesAsync(document.Path, ct).ConfigureAwait(false));
    }

    public async Task<bool> AcceptExternalBaseAsync(ExternalComparison comparison, CancellationToken ct)
    {
        if (comparison.Owner != this || HasUnresolvedWrites) return false;
        var document = Get(comparison.Path);
        if (document.DraftHash != comparison.DraftHash || document.IsReadOnly ||
            !string.Equals(DocumentPaths.Canonical(document.Path), document.Path, StringComparison.OrdinalIgnoreCase)) return false;
        var bytes = await ReadBytesAsync(document.Path, ct).ConfigureAwait(false);
        if (RecoveryJournal.Hash(bytes) != RecoveryJournal.Hash(comparison.Bytes)) { document.MarkConflict(); return false; }
        if (new ConfigurationDocument(document.Path, document.Role, bytes).IsReadOnly) return false;
        document.MarkRestored(bytes);
        return true;
    }
    public void ApplyPatch(string documentPath, TextPatch patch)
    {
        var document = Get(documentPath);
        RequireEditableSyntax(document);
        document.Draft = patch.Apply(document.Draft);
    }
    public void ProposeRewrite(string documentPath, string draft) => Get(documentPath).ProposeRewrite(draft);
    public void ApproveRewrite(string documentPath, string expectedDraftHash) => Get(documentPath).ApproveRewrite(expectedDraftHash);

    public string? ReadYamlScalar(string documentPath, IReadOnlyList<string> keys) =>
        FindYaml(Get(documentPath).YamlRoot, keys) is YamlScalarNode scalar &&
        FieldValidation.ToJson(scalar) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal void PutSchemaVersionFirst()
    {
        var document = Get(ConfigurationPath);
        if (document.YamlRoot is not YamlMappingNode { Anchor.IsEmpty: true, Tag.IsEmpty: true } root ||
            root.Children.Count == 0) return;
        var entries = root.Children.ToArray();
        var index = Array.FindIndex(entries, entry => entry.Key is YamlScalarNode { Value: "version" });
        if (index < 0)
        {
            SetStageValue(document.Path, ["version"], JsonValue.Create(2));
            return;
        }
        if (index == 0 || entries[index].Value is not YamlScalarNode value) return;
        var key = entries[index].Key;
        var text = document.Draft;
        var first = entries[0].Key;
        if (root.Style == MappingStyle.Flow)
        {
            int start = (int)key.Start.Index, end = (int)value.End.Index;
            var comma = text.IndexOf(',', (int)entries[index - 1].Value.End.Index, start - (int)entries[index - 1].Value.End.Index);
            if (comma < 0 || !text.AsSpan(comma + 1, start - comma - 1).Trim().IsEmpty) return;
            document.Draft = text.Remove(comma, end - comma).Insert((int)first.Start.Index, text[start..end] + ", ");
            return;
        }
        if (key.Start.Line != value.End.Line || key.Start.Column != first.Start.Column) return;
        var lineStart = (int)key.Start.Index - (int)key.Start.Column + 1;
        var lineEnd = text.IndexOf('\n', (int)value.End.Index);
        var firstLineStart = (int)first.Start.Index - (int)first.Start.Column + 1;
        if (!text.AsSpan(lineStart, (int)key.Start.Index - lineStart).Trim().IsEmpty ||
            !text.AsSpan(firstLineStart, (int)first.Start.Index - firstLineStart).Trim().IsEmpty) return;
        if (lineEnd >= 0)
            document.Draft = text.Remove(lineStart, lineEnd + 1 - lineStart).Insert(firstLineStart, text[lineStart..(lineEnd + 1)]);
        else
        {
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            document.Draft = text[..lineStart].Insert(firstLineStart, text[lineStart..] + newline);
        }
    }

    internal void PrepareSchemaVersionForSave()
    {
        var config = Get(ConfigurationPath);
        if (Recovery is not null || !config.IsDirty || !config.IsSyntaxValid || config.IsReadOnly ||
            config.YamlRoot is not YamlMappingNode { Anchor.IsEmpty: true, Tag.IsEmpty: true } root) return;
        if (config.SchemaVersion == 2 || !root.Children.ContainsKey(new YamlScalarNode("version")) &&
            root.Children.TryGetValue(new YamlScalarNode("pipelines"), out var pipelines) && pipelines is YamlMappingNode)
            PutSchemaVersionFirst();
    }

    // Keep an unrelated pipeline and its comments intact when adding a common setting.
    internal void SetStageValue(string path, string[] keys, JsonNode? value)
    {
        var document = Get(path);
        RequireEditableSyntax(document);
        var text = document.Draft;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var parent = document.YamlRoot as YamlMappingNode;
        for (var i = 0; i < keys.Length && parent is not null; i++)
        {
            if (!parent.Anchor.IsEmpty || !parent.Tag.IsEmpty)
                throw new InvalidOperationException("Измените YAML с якорями в редакторе файлов.");
            var pair = parent.Children.FirstOrDefault(p => p.Key is YamlScalarNode key && key.Value == keys[i]);
            if (pair.Key is null)
            {
                if (value is null) return;
                var json = JsonSerializer.Serialize(value, JsonOptions);
                if (parent.Style == MappingStyle.Flow)
                {
                    for (int j = keys.Length - 1; j > i; j--) json = "{" + keys[j] + ": " + json + "}";
                    ApplyPatch(path, new TextPatch((int)parent.Start.Index + 1, 0,
                        keys[i] + ": " + json + (parent.Children.Count == 0 ? "" : ", ")));
                    return;
                }
                if (parent.Children.Count == 0) break;
                var first = parent.Children.Keys.First();
                var column = (int)first.Start.Column - 1;
                var start = (int)first.Start.Index - column;
                if (!text.AsSpan(start, column).Trim().IsEmpty) break;
                var entry = string.Join(newline, keys.Skip(i).Select((key, level) =>
                    new string(' ', column + 2 * level) + key + ":")) + " " + json + newline;
                ApplyPatch(path, new TextPatch(start, 0, entry));
                return;
            }
            if (!pair.Value.Anchor.IsEmpty || !pair.Value.Tag.IsEmpty)
                throw new InvalidOperationException("Измените YAML с якорями в редакторе файлов.");
            if (i == keys.Length - 1)
            {
                if (pair.Value is YamlSequenceNode { Style: SequenceStyle.Block } sequence &&
                    value is JsonArray list && sequence.Children.Count != 0 && list.Count != 0)
                {
                    // A YAML block end may include comments belonging to the next section.
                    // Only touch the actual lines of removed flags and append new ones.
                    var desired = list.Select(item => item!.GetValue<string>()).ToList();
                    var patches = new List<TextPatch>();
                    foreach (var item in sequence.Children)
                    {
                        if (item is not YamlScalarNode scalar || scalar.Value is null || !scalar.Anchor.IsEmpty ||
                            !scalar.Tag.IsEmpty || scalar.Start.Line != scalar.End.Line)
                            throw new InvalidOperationException("Проверьте список режимов в редакторе YAML.");
                        if (desired.Remove(scalar.Value)) continue;
                        var line = text.LastIndexOf('\n', (int)item.Start.Index) + 1;
                        var end = text.IndexOf('\n', (int)item.End.Index);
                        patches.Add(new TextPatch(line, (end < 0 ? text.Length : end + 1) - line, ""));
                    }
                    var updated = text;
                    if (desired.Count != 0)
                    {
                        var last = sequence.Children.Last();
                        var end = text.IndexOf('\n', (int)last.End.Index);
                        var indent = new string(' ', (int)sequence.Start.Column - 1);
                        var lines = string.Join(newline, desired.Select(mode => indent + "- " + mode));
                        if (end < 0)
                        {
                            updated += newline + lines;
                            if (patches.LastOrDefault() is { } removal && removal.Start + removal.Length == text.Length)
                                updated = text + lines;
                        }
                        else updated = updated.Insert(end + 1, lines + newline);
                    }
                    foreach (var change in patches.AsEnumerable().Reverse()) updated = change.Apply(updated);
                    document.Draft = updated;
                    return;
                }
                if (value is not null) break;
                if (parent.Children.Count == 1 && pair.Value is YamlScalarNode only && only.Start.Line == only.End.Line)
                {
                    var left = (int)pair.Key.Start.Index;
                    var right = (int)only.End.Index;
                    ApplyPatch(path, new TextPatch(left, right - left, parent.Style == MappingStyle.Flow ? "" : "{}"));
                    return;
                }
                if (parent.Style == MappingStyle.Block && parent.Children.Count > 1 &&
                    pair.Value is YamlScalarNode scalarValue && scalarValue.Start.Line == scalarValue.End.Line)
                {
                    var start = (int)pair.Key.Start.Index - (int)pair.Key.Start.Column + 1;
                    var end = text.IndexOf('\n', (int)pair.Value.End.Index);
                    ApplyPatch(path, new TextPatch(start, (end < 0 ? text.Length : end + 1) - start, ""));
                    return;
                }
                new ConfigurationForm(this, path, GetFormat(document)!).Remove(keys);
                return;
            }
            parent = pair.Value as YamlMappingNode;
        }
        SetYamlValue(path, keys, value);
    }

    public void SetYamlValue(string documentPath, IReadOnlyList<string> keys, object? value)
    {
        if (keys.Count == 0) throw new ArgumentException("Не указан путь поля.");
        var document = Get(documentPath);
        RequireEditableSyntax(document);
        var node = FindYaml(document.YamlRoot, keys);
        var pipeline = keys[0] == "pipelines";
        if (node is not null && node.Anchor.IsEmpty && node.Tag.IsEmpty)
        {
            if (pipeline && value is JsonNode next &&
                TryFindScalarEdit(FieldValidation.ToJson(node), next) is { } edit && edit.Path.Length != 0 &&
                FindYaml(node, edit.Path) is YamlScalarNode scalar && scalar.Anchor.IsEmpty && scalar.Tag.IsEmpty)
            {
                SetYamlValue(documentPath, [..keys, ..edit.Path], edit.Value);
                return;
            }
            var start = checked((int)node.Start.Index);
            var end = checked((int)node.End.Index);
            if (node is not YamlScalarNode) end = CollectionEnd(document.Draft, node);
            var replacement = JsonSerializer.Serialize(value, JsonOptions);
            var column = checked((int)node.Start.Column - 1);
            if (pipeline && value is JsonArray or JsonObject &&
                (node is YamlSequenceNode { Style: SequenceStyle.Block } or YamlMappingNode { Style: MappingStyle.Block } ||
                 node is not YamlScalarNode && document.Draft.AsSpan(start - column, column).Trim().IsEmpty &&
                 !Enumerable.Range(0, keys.Count).Any(length => FindYaml(document.YamlRoot, keys.Take(length).ToArray())
                     is YamlMappingNode { Style: MappingStyle.Flow } or YamlSequenceNode { Style: SequenceStyle.Flow })))
            {
                var newline = document.Draft.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var indent = new string(' ', column);
                var yaml = WriteYaml(ReadYamlFragment(replacement, true), newline, true).TrimEnd('\r', '\n');
                if (yaml.EndsWith(newline + "...", StringComparison.Ordinal)) yaml = yaml[..^(newline.Length + 3)];
                replacement = yaml.Replace(newline, newline + indent, StringComparison.Ordinal);
            }
            if (node is not YamlScalarNode)
                replacement += Regex.Match(document.Draft[start..end], @"\s*$", RegexOptions.CultureInvariant).Value;
            var patch = new TextPatch(start, end - start, replacement);
            if (node is YamlScalarNode) ApplyPatch(documentPath, patch);
            else document.ProposeRewrite(patch.Apply(document.Draft));
            return;
        }
        // Missing paths and aliases need a reviewed structural rewrite; no silent serialization.
        var root = document.YamlRoot as YamlMappingNode ?? new YamlMappingNode();
        var parent = root;
        if (keys.Count == 0) throw new ArgumentException("Не указан путь поля.");
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var key = new YamlScalarNode(keys[i]);
            if (!parent.Children.TryGetValue(key, out var child) || child is not YamlMappingNode mapping)
            { mapping = new YamlMappingNode(); parent.Children[key] = mapping; }
            parent = mapping;
        }
        var serialized = JsonSerializer.Serialize(value, JsonOptions);
        parent.Children[new YamlScalarNode(keys[^1])] = ReadYamlFragment(serialized, pipeline);
        document.ProposeRewrite(WriteYaml(root, document.Draft.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n", pipeline));
    }

    private static (string[] Path, JsonNode Value)? TryFindScalarEdit(JsonNode? before, JsonNode after)
    {
        var path = new List<string>();
        while (true)
        {
            IEnumerable<(string Key, JsonNode? Before, JsonNode? After)> children;
            if (before is JsonObject oldMap && after is JsonObject newMap &&
                oldMap.Select(pair => pair.Key).SequenceEqual(newMap.Select(pair => pair.Key), StringComparer.Ordinal))
                children = oldMap.Select(pair => (pair.Key, pair.Value, newMap[pair.Key]));
            else if (before is JsonArray oldList && after is JsonArray newList && oldList.Count == newList.Count)
                children = oldList.Select((item, index) => (index.ToString(CultureInfo.InvariantCulture), item, newList[index]));
            else return before is JsonValue && after is JsonValue ? (path.ToArray(), after) : null;
            var changes = children.Where(child => !JsonNode.DeepEquals(child.Before, child.After)).Take(2).ToArray();
            if (changes is not [{ } change] || change.After is null) return null;
            path.Add(change.Key);
            before = change.Before;
            after = change.After;
        }
    }

    private static YamlNode ReadYamlFragment(string json, bool block)
    {
        var fragment = new YamlStream();
        fragment.Load(new StringReader(json));
        var root = fragment.Documents[0].RootNode;
        if (block) UseBlockStyle(root);
        return root;

        static void UseBlockStyle(YamlNode node)
        {
            if (node is YamlMappingNode { Children.Count: > 0 } mapping)
            {
                mapping.Style = MappingStyle.Block;
                foreach (var pair in mapping.Children)
                {
                    if (pair.Key is YamlScalarNode key && Regex.IsMatch(key.Value ?? "", "^[A-Za-z_][A-Za-z0-9_.-]*$") &&
                        !string.Equals(key.Value, "null", StringComparison.OrdinalIgnoreCase))
                        key.Style = ScalarStyle.Plain;
                    UseBlockStyle(pair.Value);
                }
            }
            else if (node is YamlSequenceNode { Children.Count: > 0 } sequence)
            {
                sequence.Style = SequenceStyle.Block;
                foreach (var child in sequence.Children) UseBlockStyle(child);
            }
        }
    }

    private static string WriteYaml(YamlNode root, string newline, bool indentSequences)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = newline };
        var settings = indentSequences ? EmitterSettings.Default.WithIndentedSequences() : EmitterSettings.Default;
        new YamlStream(new YamlDocument(root)).Save(new Emitter(output, settings), false);
        return output.ToString().ReplaceLineEndings(newline);
    }

    private static int CollectionEnd(string text, YamlNode node)
    {
        var parser = new Parser(new StringReader(text));
        var depth = 0; var found = false;
        while (parser.MoveNext())
        {
            var current = parser.Current!;
            if (!found)
            {
                found = current.Start.Index == node.Start.Index &&
                    ((node is YamlMappingNode && current is MappingStart) || (node is YamlSequenceNode && current is SequenceStart));
                if (!found) continue;
            }
            if (current is MappingStart or SequenceStart) depth++;
            else if (current is MappingEnd or SequenceEnd && --depth == 0)
            {
                var end = checked((int)current.End.Index);
                if (end < text.Length && ((current is MappingEnd && text[end] == '}') || (current is SequenceEnd && text[end] == ']'))) end++;
                return end;
            }
        }
        throw new InvalidOperationException("Не удалось определить границы коллекции.");
    }

    public void SetJsonValue(string documentPath, IReadOnlyList<string> keys, JsonNode? value)
    {
        if (keys.Count == 0) throw new ArgumentException("Не указан путь поля.");
        var document = Get(documentPath);
        RequireEditableSyntax(document);
        var bytes = Encoding.UTF8.GetBytes(document.Draft);
        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        var span = FindJson(ref reader, keys, 0);
        if (span is { } found)
        {
            var start = Encoding.UTF8.GetCharCount(bytes.AsSpan(0, found.Start));
            var length = Encoding.UTF8.GetCharCount(bytes.AsSpan(found.Start, found.End - found.Start));
            var patch = new TextPatch(start, length, value?.ToJsonString(JsonOptions) ?? "null");
            if (value is JsonObject or JsonArray) document.ProposeRewrite(patch.Apply(document.Draft));
            else ApplyPatch(documentPath, patch);
            return;
        }
        var tree = JsonNode.Parse(document.Draft) ?? throw new InvalidOperationException("Не найден корень JSON.");
        var parent = tree;
        for (var i = 0; i < keys.Count - 1; i++) parent = parent[keys[i]] ??= new JsonObject();
        parent[keys[^1]] = value?.DeepClone();
        document.ProposeRewrite(tree.ToJsonString(new JsonSerializerOptions(JsonOptions) { WriteIndented = true }));
    }

    private static (int Start, int End)? FindJson(ref Utf8JsonReader reader, IReadOnlyList<string> keys, int depth)
    {
        if (depth == keys.Count)
        {
            var start = checked((int)reader.TokenStartIndex);
            reader.Skip();
            return (start, checked((int)reader.BytesConsumed));
        }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = reader.GetString(); reader.Read();
                if (key == keys[depth]) return FindJson(ref reader, keys, depth + 1);
                reader.Skip();
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            var index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (keys[depth] == index.ToString(CultureInfo.InvariantCulture)) return FindJson(ref reader, keys, depth + 1);
                reader.Skip(); index++;
            }
        }
        return null;
    }

    private static YamlNode? FindYaml(YamlNode? node, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            if (node is YamlMappingNode mapping && mapping.Children.TryGetValue(new YamlScalarNode(key), out var child)) node = child;
            else if (node is YamlSequenceNode sequence && int.TryParse(key, out var index) && index >= 0 && index < sequence.Children.Count) node = sequence.Children[index];
            else return null;
        }
        return node;
    }

    private static void RequireEditableSyntax(ConfigurationDocument document)
    {
        if (!document.IsSyntaxValid) throw new InvalidOperationException("Сначала исправьте исходный текст документа.");
        if (document.IsReadOnly) throw new InvalidOperationException("Неподдерживаемая версия доступна только для просмотра.");
    }

    internal static async Task<byte[]?> ReadBytesAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (stream.Length > MaximumDocumentBytes) throw new IOException("Документ превышает допустимый размер.");
            var bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    internal void Notify()
        => DispatchNotification(() => Changed?.Invoke(this, EventArgs.Empty));

    internal void DispatchNotification(Action notify)
    {
        if (notificationContext is null || Environment.CurrentManagedThreadId == notificationThreadId)
            notify();
        else notificationContext.Post(_ => notify(), null);
    }
}
