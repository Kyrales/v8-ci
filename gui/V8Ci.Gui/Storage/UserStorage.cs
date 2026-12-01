using System.IO;

namespace V8Ci.Gui.Storage;

internal static class UserStorage
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".v8-ci");
    internal static string PathFor(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
    internal static string TemporaryRoot
    {
        get { var path = PathFor("cache/temporary"); Directory.CreateDirectory(path); return path; }
    }
    internal static string CreateTemporaryDirectory(string prefix)
        => Directory.CreateDirectory(Path.Combine(TemporaryRoot, prefix + Guid.NewGuid().ToString("N"))).FullName;
}
