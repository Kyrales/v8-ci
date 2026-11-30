using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Security;

/// <summary>Execution trust belongs to exact bytes; accepted permissions are remembered per project.
/// Repository files and inherited environment variables are never consulted.</summary>
public sealed class PolicyTrust(string? trustRoot = null)
{
    private sealed record Approval(int Version, string ProjectId, string ContentHash, string? PolicyPath = null, PolicyGrant[]? Grants = null);
    private string PathFor(string projectId) => Path.Combine(trustRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "policy-trust"),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId))) + ".json");

    public bool IsTrusted(string projectId, string contentHash, string? policyPath = null)
    {
        try
        {
            var path = PathFor(projectId);
            if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return false;
            var approval = JsonSerializer.Deserialize<Approval>(File.ReadAllText(path));
            return approval is { Version: 1 or 2 } && approval.ProjectId == projectId && approval.ContentHash == contentHash &&
                string.Equals(approval.PolicyPath, policyPath is null ? null : Path.GetFullPath(policyPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public void Accept(string projectId, string contentHash, string? policyPath = null)
        => Write(new(1,projectId,contentHash,policyPath is null ? null : Path.GetFullPath(policyPath)));

    internal IReadOnlyList<PolicyGrant> ApprovedGrants(string projectId)
    {
        try
        {
            var path=PathFor(projectId);
            if(!File.Exists(path)||new FileInfo(path).Length>1024*1024)return [];
            var approval=JsonSerializer.Deserialize<Approval>(File.ReadAllText(path));
            if(approval is not {Version:1 or 2}||approval.ProjectId!=projectId)return [];
            if(approval.Grants is {} grants)return grants.Where(grant=>grant is not null&&grant.Key is not null&&grant.Value is not null).ToArray();
            // Migrate only bytes previously approved, never arbitrary repository permissions.
            if(approval.PolicyPath is not {} policy||!File.Exists(policy)||new FileInfo(policy).Length>10*1024*1024)return [];
            var bytes=File.ReadAllBytes(policy);
            if(ConfigurationDocument.Hash(bytes)!=approval.ContentHash)return [];
            var document=new ConfigurationDocument(policy,DocumentRole.HostPolicy,bytes);
            return PolicyGrant.Read(document.OriginalText,policy);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or YamlDotNet.Core.YamlException){return [];}
    }

    internal void AcceptPermissions(string projectId,string contentHash,string policyPath,IReadOnlyList<PolicyGrant> grants)
        => Write(new(2,projectId,contentHash,Path.GetFullPath(policyPath),ApprovedGrants(projectId).Concat(grants).Distinct().ToArray()));

    private void Write(Approval approval)
    {
        if (string.IsNullOrWhiteSpace(approval.ProjectId) || approval.ContentHash.Length != 64 || approval.ContentHash.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Некорректный проект или hash политики.");
        var path = PathFor(approval.ProjectId); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(approval);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
