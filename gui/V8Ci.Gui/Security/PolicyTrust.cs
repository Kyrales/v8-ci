using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V8Ci.Gui.Security;

/// <summary>Explicit approval belongs to one project and exact policy content.
/// Repository files and inherited environment variables are never consulted.</summary>
public sealed class PolicyTrust(string? trustRoot = null)
{
    private sealed record Approval(int Version, string ProjectId, string ContentHash, string? PolicyPath = null);
    private string PathFor(string projectId) => Path.Combine(trustRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "policy-trust"),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId))) + ".json");

    public bool IsTrusted(string projectId, string contentHash, string? policyPath = null)
    {
        try
        {
            var path = PathFor(projectId);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return false;
            var approval = JsonSerializer.Deserialize<Approval>(File.ReadAllText(path));
            return approval is { Version: 1 } && approval.ProjectId == projectId && approval.ContentHash == contentHash &&
                string.Equals(approval.PolicyPath, policyPath is null ? null : Path.GetFullPath(policyPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public void Accept(string projectId, string contentHash, string? policyPath = null)
    {
        if (string.IsNullOrWhiteSpace(projectId) || contentHash.Length != 64 || contentHash.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Некорректный проект или hash политики.");
        var path = PathFor(projectId); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Approval(1, projectId, contentHash, policyPath is null ? null : Path.GetFullPath(policyPath)));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
