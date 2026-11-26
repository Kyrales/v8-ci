using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

public enum CiProvider { GitLab, GitFlic }

public sealed class CiProjectLink
{
    private readonly byte[]? tokenHash;

    private CiProjectLink(CiProvider provider, Uri instanceUrl, Uri webUrl, string projectPath,
        string? projectId = null, string? defaultBranch = null, byte[]? tokenHash = null)
    {
        Provider = provider;
        InstanceUrl = instanceUrl;
        WebUrl = webUrl;
        ProjectPath = projectPath;
        ProjectId = projectId;
        DefaultBranch = defaultBranch;
        this.tokenHash = tokenHash;
    }

    public CiProvider Provider { get; }
    public Uri InstanceUrl { get; }
    public Uri WebUrl { get; }
    public string ProjectPath { get; }
    public string? ProjectId { get; }
    public string? DefaultBranch { get; }
    public bool IsVerified => tokenHash is not null;
    public string CredentialKey => $"{Provider}|{InstanceUrl.AbsoluteUri}|{WebUrl.AbsoluteUri}";

    internal Uri ApiBase => Provider switch
    {
        CiProvider.GitLab => new Uri(InstanceUrl, "api/v4/"),
        CiProvider.GitFlic when InstanceUrl.AbsoluteUri == "https://gitflic.ru/" => new Uri("https://api.gitflic.ru/"),
        _ => new Uri(InstanceUrl, "rest-api/")
    };

    public static CiProjectLink Resolve(string remote, CiProvider provider, Uri? instanceUrl = null)
    {
        var source = remote.Trim();
        if (!source.Contains("://", StringComparison.Ordinal))
        {
            var scp = Regex.Match(source, @"^(?:[^@/:]+@)?(\[[^\]]+\]|[^:/]+):/?(.+)$");
            if (!scp.Success)
                throw InvalidRemote();
            source = $"ssh://{scp.Groups[1].Value}/{scp.Groups[2].Value}";
        }

        if (source.Contains('\\') || !Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "ssh") || uri.Host.Length == 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw InvalidRemote();

        var instance = instanceUrl ?? new UriBuilder("https", uri.Host, uri.Scheme == "https" ? uri.Port : -1).Uri;
        if (!instance.IsAbsoluteUri || instance.Scheme != "https" || instance.UserInfo.Length != 0 ||
            instance.Query.Length != 0 || instance.Fragment.Length != 0 ||
            (uri.Scheme == "https" && !SameOrigin(instance, uri)))
            throw InvalidRemote();
        instance = new Uri(instance.AbsoluteUri.TrimEnd('/') + "/");

        var path = uri.AbsolutePath.TrimEnd('/');
        var prefix = instance.AbsolutePath.TrimEnd('/');
        if (prefix.Length != 0)
        {
            if (path.StartsWith(prefix + "/", StringComparison.Ordinal))
                path = path[prefix.Length..];
            else if (uri.Scheme == "https")
                throw InvalidRemote();
        }
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        if (provider == CiProvider.GitFlic && path.StartsWith("/project/", StringComparison.Ordinal))
            path = path[8..];

        var segments = path.TrimStart('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (segments.Length < 2 || (provider == CiProvider.GitFlic && segments.Length != 2) ||
            segments.Any(segment => segment is "." or ".." || !Regex.IsMatch(segment, @"^[\p{L}\p{N}_.-]+$")))
            throw InvalidRemote();

        var escaped = string.Join('/', segments.Select(Uri.EscapeDataString));
        var webUrl = new Uri(instance, provider == CiProvider.GitFlic ? $"project/{escaped}" : escaped);
        return new CiProjectLink(provider, instance, webUrl, string.Join('/', segments));
    }

    internal static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme &&
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    internal CiProjectLink Verify(string id, string? branch, string token) =>
        new(Provider, InstanceUrl, WebUrl, ProjectPath, id, branch, Hash(token));

    internal void RequireVerified(string token)
    {
        if (tokenHash is null || !CryptographicOperations.FixedTimeEquals(tokenHash, Hash(token)))
            throw new InvalidOperationException("Подтвердите проект CI с этим токеном.");
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    private static ArgumentException InvalidRemote() => new("Некорректный HTTPS или SSH адрес Git-проекта.");
}
