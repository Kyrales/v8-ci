using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal static class ServerImageTarget
{
    internal static string Registry(ServerProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.Registry) ? NormalizeRegistry(profile.Registry) :
        ImageParts(profile.WorkingImage).Registry ?? ImageParts(profile.LastBuiltImage).Registry ?? "local";

    internal static string Repository(ServerProfile profile, string? defaultName = null)
    {
        var repository = profile.ImageRepository;
        if (string.IsNullOrWhiteSpace(repository))
            repository = ImageParts(profile.WorkingImage).Repository ?? ImageParts(profile.LastBuiltImage).Repository;
        if (string.IsNullOrWhiteSpace(repository))
        {
            var name = Uri.TryCreate(profile.ProjectUrl, UriKind.Absolute, out var project)
                ? project.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() : null;
            name = string.IsNullOrWhiteSpace(name) ? defaultName : Uri.UnescapeDataString(name);
            if (name?.EndsWith(".git", StringComparison.OrdinalIgnoreCase) == true) name = name[..^4];
            repository = Regex.Replace((name ?? "v8-ci").ToLowerInvariant(), "[^a-z0-9._-]+", "-").Trim('.', '-', '_');
            if (repository.Length == 0) repository = "v8-ci";
        }
        ValidateRepository(repository);
        return repository;
    }

    internal static string QualifiedRepository(ServerProfile profile) => Registry(profile) + "/" + Repository(profile);

    internal static string NormalizeRegistry(string registry)
    {
        registry = registry.Trim();
        if (registry.Equals("local", StringComparison.OrdinalIgnoreCase)) return "local";
        var address = registry.Contains("://", StringComparison.Ordinal) ? registry : "https://" + registry;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            address.Contains('\\') || address.Any(char.IsWhiteSpace) || uri.HostNameType == UriHostNameType.Unknown)
            throw InvalidRegistry();
        var authority = uri.Authority.ToLowerInvariant();
        if (uri.IsDefaultPort && !authority.Contains('.') && !authority.Contains(':') && authority != "localhost")
        {
            if (address.EndsWith(":443", StringComparison.Ordinal) || address.EndsWith(":443/", StringComparison.Ordinal)) return authority + ":443";
            throw InvalidRegistry();
        }
        return authority;
    }

    internal static void ValidateQualifiedRepository(string repository)
    {
        var slash = repository.IndexOf('/');
        if (slash <= 0 || NormalizeRegistry(repository[..slash]) != repository[..slash])
            throw new ArgumentException("Укажите registry и репозиторий образа без тега.");
        ValidateRepository(repository[(slash + 1)..]);
        ComponentImageRecipe.ValidateReference(repository + ":latest");
    }

    private static (string? Registry, string? Repository) ImageParts(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return (null, null);
        ComponentImageRecipe.ValidateReference(image);
        var repository = image.Split('@', 2)[0];
        var colon = repository.LastIndexOf(':');
        if (colon > repository.LastIndexOf('/')) repository = repository[..colon];
        var slash = repository.IndexOf('/');
        if (slash > 0)
        {
            var first = repository[..slash];
            if (first == "local" || first.Contains('.') || first.Contains(':') || first == "localhost")
                return (NormalizeRegistry(first), repository[(slash + 1)..]);
        }
        return (null, repository);
    }

    private static void ValidateRepository(string repository)
    {
        if (repository.Length > 255 || !Regex.IsMatch(repository, @"\A[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*\z"))
            throw new ArgumentException("Укажите имя репозитория Docker без registry, тега и digest.");
    }

    private static ArgumentException InvalidRegistry() => new("Укажите local или адрес HTTPS registry с необязательным портом.");
}
