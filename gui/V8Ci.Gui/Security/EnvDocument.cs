using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Security;

public enum EnvValueKind { Unset, Empty, Value, SecretReference }
public sealed record EnvDiagnostic(int Line, string Message)
{
    public override string ToString() => $"Строка {Line}: {Message}";
}
public sealed class EnvEntry
{
    public string Name { get; }
    public EnvValueKind Kind { get; }
    [System.Text.Json.Serialization.JsonIgnore] internal string? Value { get; }
    internal EnvEntry(string name, EnvValueKind kind, string? value) { Name = name; Kind = kind; Value = value; }
    public override string ToString() => Name + ": " + Kind;
}

public sealed class EnvDocument
{
    private sealed class Line(string raw, string ending)
    {
        public string Raw = raw;
        public string Ending = ending;
        public string? Name;
        public string Prefix = "";
        public string Suffix = "";
    }
    private readonly List<Line> lines = [];
    private readonly Dictionary<string, EnvEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EnvDiagnostic> diagnostics = [];
    public IReadOnlyList<EnvDiagnostic> Diagnostics => diagnostics.AsReadOnly();
    public IReadOnlyCollection<EnvEntry> Entries => entries.Values.ToArray();
    public bool IsValid => diagnostics.Count == 0;
    public string Text => string.Concat(lines.Select(line => line.Raw + line.Ending));
    public string? this[string name] => entries.TryGetValue(name, out var entry) && entry.Kind is EnvValueKind.Value or EnvValueKind.Empty ? entry.Value : null;
    internal static bool ValidName(string name) => Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    public static EnvDocument Parse(string text)
    {
        var document = new EnvDocument();
        var offset = 0;
        while (offset < text.Length)
        {
            var end = text.IndexOf('\n', offset);
            var rawEnd = end < 0 ? text.Length : end > offset && text[end - 1] == '\r' ? end - 1 : end;
            var line = new Line(text[offset..rawEnd], end < 0 ? "" : rawEnd < end ? "\r\n" : "\n");
            document.lines.Add(line);
            document.ReadLine(line, document.lines.Count);
            offset = end < 0 ? text.Length : end + 1;
        }
        return document;
    }

    private void ReadLine(Line line, int number)
    {
        var text = line.Raw;
        var trimmed = text.TrimStart();
        if (trimmed.Length == 0 || trimmed.StartsWith('#')) return;
        var equals = text.IndexOf('=');
        var name = equals < 0 ? "" : text[..equals].Trim();
        if (!ValidName(name)) { diagnostics.Add(new(number, "ожидается NAME=VALUE.")); return; }
        if (entries.ContainsKey(name)) { diagnostics.Add(new(number, "имя переменной повторяется.")); return; }
        var start = equals + 1;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        string value; int consumed;
        if (start < text.Length && text[start] is '\'' or '"')
        {
            var quote = text[start]; var builder = new System.Text.StringBuilder(); var cursor = start + 1; var closed = false;
            while (cursor < text.Length)
            {
                var ch = text[cursor++];
                if (ch == quote) { closed = true; break; }
                if (quote == '"' && ch == '\\')
                {
                    if (cursor == text.Length) break;
                    var escape = text[cursor++];
                    if (escape is not ('"' or '\\' or 'n' or 'r' or 't')) { diagnostics.Add(new(number, "неподдерживаемое экранирование.")); return; }
                    ch = escape switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escape };
                }
                builder.Append(ch);
            }
            if (!closed || text[cursor..].TrimStart() is { Length: > 0 } tail && !tail.StartsWith('#'))
            { diagnostics.Add(new(number, "проверьте кавычки и комментарий.")); return; }
            value = builder.ToString(); consumed = cursor;
        }
        else
        {
            var cursor = start;
            while (cursor < text.Length && !(text[cursor] == '#' && (cursor == start || char.IsWhiteSpace(text[cursor - 1])))) cursor++;
            consumed = cursor;
            while (consumed > start && char.IsWhiteSpace(text[consumed - 1])) consumed--;
            value = text[start..consumed];
        }
        if (value.Contains('\0')) { diagnostics.Add(new(number, "недопустимый символ.")); return; }
        line.Name = name; line.Prefix = text[..start]; line.Suffix = text[consumed..];
        entries.Add(name, new(name, value.Length == 0 ? EnvValueKind.Empty : EnvValueKind.Value, value));
    }

    public void Set(string name, EnvValueKind kind, string? value)
    {
        if (!IsValid) throw new InvalidOperationException("Исправьте исходный env-файл.");
        if (!ValidName(name) || !Enum.IsDefined(kind)) throw new ArgumentException("Некорректное имя или состояние переменной.");
        if (kind is EnvValueKind.Value or EnvValueKind.SecretReference && value is null) throw new ArgumentException("Не задано значение.");
        if (kind == EnvValueKind.SecretReference && !ValidName(value!)) throw new ArgumentException("Некорректная ссылка на секрет.");
        if (value?.Contains('\0') == true) throw new ArgumentException("Недопустимый символ.");
        if (kind == EnvValueKind.Empty) value = "";
        if (kind == EnvValueKind.Unset) value = null;
        var line = lines.FirstOrDefault(line => string.Equals(line.Name, name, StringComparison.OrdinalIgnoreCase));
        if (line is null)
        {
            var ending = lines.FirstOrDefault(line => line.Ending.Length > 0)?.Ending ?? Environment.NewLine;
            if (lines.LastOrDefault() is { Ending.Length: 0 } last) last.Ending = ending;
            line = new("", ending) { Name = name, Prefix = name + "=" }; lines.Add(line);
        }
        line.Raw = kind is EnvValueKind.Unset or EnvValueKind.SecretReference ? line.Suffix.TrimStart() : line.Prefix + Quote(value!) + line.Suffix;
        entries[name] = new(name, kind, value);
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal) + "\"";
    public string ExportMetadata() => JsonSerializer.Serialize(entries.Values.Select(entry => new { entry.Name, entry.Kind }));
    public string WithoutLine(int number)
    {
        if (number < 1 || number > lines.Count) throw new ArgumentOutOfRangeException(nameof(number));
        return string.Concat(lines.Where((_, index) => index != number - 1).Select(line => line.Raw + line.Ending));
    }
    public override string ToString() => $"EnvDocument: {entries.Count} переменных; {diagnostics.Count} ошибок";
}
