using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace V8Ci.Gui.Projects;

public sealed class ProjectCatalog
{
    private readonly string catalogPath;
    public ObservableCollection<ProjectIdentity> Projects { get; } = [];
    public string? LoadDiagnostic { get; private set; }

    public ProjectCatalog(string? catalogPath = null)
    {
        this.catalogPath = catalogPath ?? V8Ci.Gui.Storage.UserStorage.PathFor("projects.json");
        if (!File.Exists(this.catalogPath)) return;
        // Resolve aliases when reloading; unavailable directories are skipped.
        string[] stored;
        try { stored = JsonSerializer.Deserialize<string[]>(File.ReadAllText(this.catalogPath)) ?? []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadDiagnostic = "Не удалось прочитать список недавних проектов.";
            return;
        }
        foreach (var path in stored.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { Add(Resolve(path)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
    }

    public ProjectIdentity Open(string repositoryPath)
    {
        var project = Resolve(repositoryPath);
        var existing = Projects.FirstOrDefault(p => p.Id == project.Id);
        if (existing is not null) return existing;
        Add(project);
        try { Persist(); }
        catch { Projects.Remove(project); throw; }
        return project;
    }

    public bool Forget(ProjectIdentity project)
    {
        var index = Projects.IndexOf(project);
        if (index < 0) return false;
        Projects.RemoveAt(index);
        try { Persist(); }
        catch
        {
            Projects.Insert(index, project);
            throw;
        }
        return true;
    }

    internal void RememberSelection(ProjectIdentity project)
    {
        var index = Projects.IndexOf(project);
        if (index <= 0) return;
        Projects.Move(index, 0);
        try { Persist(); }
        catch
        {
            Projects.Move(0, index);
            throw;
        }
    }

    private void Add(ProjectIdentity project)
    {
        if (!Projects.Any(p => p.Id == project.Id)) Projects.Add(project);
    }

    private void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        var temp = catalogPath + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(Projects.Select(p => p.RepositoryPath), V8Ci.Gui.Storage.SettingsJson.Options), Encoding.UTF8);
            File.Move(temp, catalogPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static ProjectIdentity Resolve(string repositoryPath)
    {
        var full = Path.GetFullPath(repositoryPath);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Каталог проекта не найден.");
        var canonical = FinalPath(full);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToUpperInvariant()))).ToLowerInvariant();
        return new ProjectIdentity(id, canonical);
    }

    internal static string FinalPath(string full)
    {
        using var handle = CreateFileW(full, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Не удалось открыть каталог проекта.", new Win32Exception(Marshal.GetLastWin32Error()));
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("Не удалось определить путь проекта.", new Win32Exception(Marshal.GetLastWin32Error()));
        var canonical = buffer.ToString();
        if (canonical.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) canonical = @"\\" + canonical[8..];
        else if (canonical.StartsWith(@"\\?\", StringComparison.Ordinal)) canonical = canonical[4..];
        canonical = Path.TrimEndingDirectorySeparator(canonical);
        return canonical;
    }

    internal static string NormalizeAbsolutePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\') path = path[4..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new IOException("Недопустимый путь устройства.");
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Требуется абсолютный путь.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
