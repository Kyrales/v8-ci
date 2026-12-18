using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Win32;

namespace V8Ci.Gui.Configuration;

public static class PathEditor
{
    internal static IReadOnlyList<string> StandardPaths(string key) => key switch
    {
        "project" => ["v8project.yaml"],
        "workPath" => ["build"],
        "tests.va.params_path" => ["tools/VAParams.json"],
        "tools.va.epf_path" => ["tools/vanessa-automation-single.epf"],
        "tests.va.profiles.*.feature_path" => ["features"],
        "syntax.exception_file" => ["tools/syntax-check-exception-file.txt"],
        "sonar.properties_file" => ["sonar-project.properties"],
        "prepare.migration.close_epf" => ["tools/ЗакрытьПредприятие.epf", "tools/epf/ЗакрытьПредприятие.epf"],
        _ => []
    };

    internal static string? ExistingStandardFile(string key, string documentPath) => StandardPaths(key)
        .FirstOrDefault(path => File.Exists(FieldValidation.ResolvePath(documentPath, path)));

    public static void ApplySelection(ConfigurationForm form, string[] keys, string selectedPath)
    {
        var current = form.ReadValue(keys) is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";
        form.SetValue(keys, JsonValue.Create(SelectedValue(form.Document.Path, current, selectedPath)));
    }

    internal static string SelectedValue(string documentPath, string current, string selectedPath)
    {
        if (!Path.IsPathFullyQualified(selectedPath)) throw new ArgumentException("Выберите абсолютный путь.");
        var owner = Path.GetDirectoryName(documentPath)!;
        var selected = Path.GetFullPath(selectedPath);
        return Path.IsPathFullyQualified(current) ? selected : Path.GetRelativePath(owner, selected);
    }

    public static string? Pick(Window? window, string documentPath, string? currentValue, bool folder)
    {
        var directory = Path.GetDirectoryName(documentPath)!;
        if (!string.IsNullOrEmpty(currentValue) && !currentValue.Contains("${", StringComparison.Ordinal))
        {
            try
            {
                var resolved = FieldValidation.ResolvePath(documentPath, currentValue);
                var candidate = Directory.Exists(resolved) ? resolved : Path.GetDirectoryName(resolved);
                if (Directory.Exists(candidate)) directory = candidate!;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        if (folder)
        {
            var dialog = new OpenFolderDialog { Title = "Выберите каталог", InitialDirectory = directory, Multiselect = false };
            return (window is null ? dialog.ShowDialog() : dialog.ShowDialog(window)) == true ? dialog.FolderName : null;
        }
        else
        {
            var dialog = new OpenFileDialog { Title = "Выберите файл", InitialDirectory = directory, CheckFileExists = true, Multiselect = false };
            return (window is null ? dialog.ShowDialog() : dialog.ShowDialog(window)) == true ? dialog.FileName : null;
        }
    }
}
