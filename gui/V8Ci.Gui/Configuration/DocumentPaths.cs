using System.IO;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Configuration;

internal static class DocumentPaths
{
    public static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full)) return ProjectCatalog.FinalPath(full);
        if (Directory.Exists(full)) throw new IOException("Вместо файла указан каталог.");
        var parts = new Stack<string>();
        var parent = full;
        while (!Directory.Exists(parent))
        {
            parts.Push(Path.GetFileName(parent));
            parent = Path.GetDirectoryName(parent) ?? throw new IOException("Не найден корень пути.");
        }
        parent = ProjectCatalog.FinalPath(parent);
        while (parts.TryPop(out var part)) parent = Path.Combine(parent, part);
        return parent;
    }
}
