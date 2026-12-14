using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Configuration;

public enum DocumentRole { Orchestrator, Runner, RunnerLocal, TestSettings, HostPolicy, Dockerfile, Environment, ProtectedEnvironment, PolicyPreferences, ImportPreferences, DockerBuildFile, DockerPreferences }
public sealed record DocumentDiagnostic(string Message, int? Line = null, int? Column = null)
{
    public string DisplayMessage => Line is { } line ? $"{Message} Строка {line}, позиция {Column ?? 1}." : Message;
}

public sealed class ConfigurationDocument : INotifyPropertyChanged
{
    private string draft;
    private Encoding encoding = new UTF8Encoding(false, true);
    private byte[] preamble = [];
    private bool rewriteNeedsApproval;
    private string? approvedHash;
    internal byte[]? OriginalBytes { get; private set; }
    public string Path { get; }
    public DocumentRole Role { get; }
    public bool IsEnvironment => Role is DocumentRole.Environment or DocumentRole.ProtectedEnvironment;
    internal bool HideReviewValues { get; set; }
    internal string DiffText(string text) => !HideReviewValues && !IsEnvironment &&
        System.IO.Path.GetExtension(Path).ToLowerInvariant() is ".yaml" or ".yml" ? text : ReviewText(text);
    internal string ReviewText(string text) => HideReviewValues ? "Неизвестные значения скрыты. Проверьте список документов и изменения путей." : IsEnvironment ? "Настройки окружения: значения скрыты." :
        SecretReviewText.Mask(text, System.IO.Path.GetExtension(Path).Equals(".json", StringComparison.OrdinalIgnoreCase));
    public string OriginalText { get; private set; }
    public string? OriginalHash => OriginalBytes is null ? null : Hash(OriginalBytes);
    public string DraftHash => Hash(Encoding.UTF8.GetBytes(Draft));
    public bool IsReadOnly { get; private set; }
    public bool HasExternalChange { get; internal set; }
    public IReadOnlyList<DocumentDiagnostic> Diagnostics { get; private set; } = [];
    public bool IsSyntaxValid => Diagnostics.Count == 0;
    public bool IsDirty => Draft != OriginalText || (OriginalBytes is null && Draft.Length != 0);
    public bool NeedsDiffApproval => rewriteNeedsApproval && approvedHash != DraftHash;
    public bool CanSave => !IsReadOnly && IsSyntaxValid && !NeedsDiffApproval && (Role != DocumentRole.Orchestrator || SchemaVersion is null or 2);
    internal YamlNode? YamlRoot { get; private set; }
    public int? SchemaVersion { get; private set; }
    public string Draft
    {
        get => draft;
        set
        {
            if (value == draft) return;
            if (IsReadOnly) throw new InvalidOperationException("Неподдерживаемая версия доступна только для просмотра.");
            draft = value;
            if (draft == OriginalText) { rewriteNeedsApproval = false; approvedHash = null; }
            Validate();
            Notify();
        }
    }

    internal ConfigurationDocument(string path, DocumentRole role, byte[]? bytes, string? protectionAlias = null)
    {
        Path = path; Role = role;
        ProtectionAlias = protectionAlias;
        OriginalText = Decode(bytes ?? []);
        OriginalBytes = bytes;
        draft = OriginalText;
        Validate();
        IsReadOnly = role == DocumentRole.Orchestrator && SchemaVersion is not null and not 2;
    }

    internal string? ProtectionAlias { get; }
    private string Decode(byte[] bytes)
    {
        if (Role == DocumentRole.ProtectedEnvironment)
        {
            if (bytes.Length == 0) return "";
            byte[] plaintext;
            try { plaintext = ProtectedData.Unprotect(bytes, ProtectedEntropy(), DataProtectionScope.CurrentUser); }
            catch (CryptographicException) when (ProtectionAlias is not null && !string.Equals(ProtectionAlias, Path, StringComparison.OrdinalIgnoreCase))
            {
                // MSIX can redirect LocalAppData between creating a file and reopening it.
                // Accept only the exact requested alias, still protected for this Windows user.
                plaintext = ProtectedData.Unprotect(bytes, SHA256.HashData(Encoding.UTF8.GetBytes(ProtectionAlias.ToUpperInvariant())), DataProtectionScope.CurrentUser);
            }
            try { return new UTF8Encoding(false, true).GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        encoding = new UTF8Encoding(false, true); preamble = [];
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, true, true); preamble = [0xff, 0xfe]; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, true, true); preamble = [0xfe, 0xff]; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) preamble = [0xef, 0xbb, 0xbf];
        return encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
    }

    private void Validate()
    {
        YamlRoot = null; SchemaVersion = null; Diagnostics = [];
        try
        {
            if (Role is DocumentRole.Dockerfile or DocumentRole.DockerBuildFile) return;
            if (Role == DocumentRole.Environment)
            {
                Diagnostics = Security.EnvDocument.Parse(Draft).Diagnostics.Select(d => new DocumentDiagnostic(d.Message, d.Line)).ToArray();
                return;
            }
            if (Role == DocumentRole.ProtectedEnvironment && Draft.Length == 0) return;
            if (Role == DocumentRole.PolicyPreferences && Draft.Length == 0) return;
            if (Role == DocumentRole.ImportPreferences && Draft.Length == 0) return;
            if (Role == DocumentRole.DockerPreferences && Draft.Length == 0) return;
            if (Role == DocumentRole.ProtectedEnvironment || System.IO.Path.GetExtension(Path).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var json = JsonDocument.Parse(Draft);
                if (HasDuplicateKeys(json.RootElement)) Diagnostics = [new("Повторяющиеся ключи JSON.")];
                return;
            }
            var stream = new YamlStream();
            stream.Load(new StringReader(Draft));
            if (stream.Documents.Count > 1) { Diagnostics = [new("Ожидается один YAML-документ.")]; return; }
            YamlRoot = stream.Documents.FirstOrDefault()?.RootNode;
            if (Role == DocumentRole.Orchestrator && YamlRoot is YamlMappingNode mapping &&
                mapping.Children.TryGetValue(new YamlScalarNode("version"), out var node) &&
                node is YamlScalarNode scalar && int.TryParse(scalar.Value, out var version)) SchemaVersion = version;
        }
        catch (YamlException error) { Diagnostics = [new("Некорректный YAML.", checked((int)error.Start.Line), checked((int)error.Start.Column))]; }
        catch (JsonException error) { Diagnostics = [new("Некорректный JSON.", (int?)error.LineNumber + 1, (int?)error.BytePositionInLine + 1)]; }
        catch (ArgumentException) { Diagnostics = [new("Неоднозначные ключи YAML.")]; }
    }

    private static bool HasDuplicateKeys(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
                if (!keys.Add(property.Name) || HasDuplicateKeys(property.Value)) return true;
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray()) if (HasDuplicateKeys(child)) return true;
        return false;
    }

    internal void ProposeRewrite(string text)
    {
        if (text == Draft && text == OriginalText) return;
        Draft = text; rewriteNeedsApproval = true; approvedHash = null; Notify();
    }
    internal void ApproveRewrite(string expectedHash)
    {
        if (DraftHash != expectedHash) throw new InvalidOperationException("Черновик изменился после просмотра различий.");
        approvedHash = expectedHash; Notify();
    }
    private byte[] ProtectedEntropy() => SHA256.HashData(Encoding.UTF8.GetBytes(Path.ToUpperInvariant()));
    internal byte[] EncodeDraft() => EncodeText(Draft);
    internal byte[] EncodeText(string text)
    {
        if (Role != DocumentRole.ProtectedEnvironment) return [.. preamble, .. encoding.GetBytes(text)];
        var plaintext = Encoding.UTF8.GetBytes(text);
        try { return ProtectedData.Protect(plaintext, ProtectedEntropy(), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    internal void MarkSaved(byte[] bytes)
    {
        OriginalBytes = bytes;
        OriginalText = Role == DocumentRole.ProtectedEnvironment ? Decode(bytes) : encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
        HasExternalChange = false;
        if (Draft == OriginalText) { rewriteNeedsApproval = false; approvedHash = null; }
        Notify();
    }
    internal void MarkConflict() { HasExternalChange = true; Notify(); }

    internal void Reload(byte[]? bytes)
    {
        if (IsDirty) throw new InvalidOperationException("Сначала сохраните или отбросьте несохранённые изменения.");
        var previousEncoding = encoding; var previousPreamble = preamble;
        string text;
        try { text = Decode(bytes ?? []); }
        catch { encoding = previousEncoding; preamble = previousPreamble; throw; }
        OriginalBytes = bytes;
        draft = OriginalText = text;
        HasExternalChange = false;
        rewriteNeedsApproval = false; approvedHash = null;
        Validate();
        IsReadOnly = Role == DocumentRole.Orchestrator && SchemaVersion is not null and not 2;
        Notify();
    }
    internal void SetRecoveredDraft(byte[] desired)
    {
        var originalEncoding = encoding;
        var originalPreamble = preamble;
        draft = Decode(desired);
        encoding = originalEncoding; preamble = originalPreamble;
        Validate(); Notify();
    }
    internal void MarkRestored(byte[]? before)
    {
        OriginalText = Decode(before ?? []);
        OriginalBytes = before;
        HasExternalChange = false;
        Validate(); Notify();
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public event PropertyChangedEventHandler? PropertyChanged;
    internal event EventHandler? Changed;
    private void Notify() { PropertyChanged?.Invoke(this, new(null)); Changed?.Invoke(this, EventArgs.Empty); }
}
