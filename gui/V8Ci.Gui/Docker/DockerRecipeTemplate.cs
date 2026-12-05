using System.IO;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Docker;

internal static class DockerRecipeTemplate
{
    public static string Render(string name, IReadOnlyDictionary<string, string> replacements, bool requiresEdt)
    {
        using var stream = typeof(DockerRecipeTemplate).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Docker." + name + ".template")
            ?? throw new IOException("Не найден встроенный рецепт образа.");
        using var reader = new StreamReader(stream);
        var text = Regex.Replace(reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal),
            @"\{\{#EDT\}\}(.*?)\{\{/EDT\}\}", match => requiresEdt ? match.Groups[1].Value : "", RegexOptions.Singleline);
        foreach (var (key, value) in replacements) text = text.Replace("{{" + key + "}}", value, StringComparison.Ordinal);
        if (text.Contains("# {{STORAGE_PERMISSIONS}}", StringComparison.Ordinal))
            text = text.Replace("# {{STORAGE_PERMISSIONS}}", Render("storage-permissions.py", replacements, requiresEdt), StringComparison.Ordinal);
        return text.Replace("{{REQUIRES_EDT}}", requiresEdt ? "true" : "false", StringComparison.Ordinal);
    }
}
