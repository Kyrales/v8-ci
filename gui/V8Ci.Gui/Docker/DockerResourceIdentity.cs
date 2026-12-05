namespace V8Ci.Gui.Docker;

internal static class DockerResourceIdentity
{
    public static string Key(string endpoint, string reference) => "docker-tag|" + endpoint + "|" + NormalizeReference(reference);
    public static string NormalizeKey(string key)
    {
        if (!key.StartsWith("docker-tag|", StringComparison.Ordinal)) return key;
        var separator = key.LastIndexOf('|');
        return separator <= "docker-tag|".Length ? key : key[..(separator + 1)] + NormalizeReference(key[(separator + 1)..]);
    }
    internal static string NormalizeReference(string reference)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(reference, @"\Asha256:[a-f0-9]{64}\z")) return reference;
        var digest = reference.IndexOf('@');
        var name = digest < 0 ? reference : reference[..digest];
        var suffix = digest < 0 ? "" : reference[digest..];
        if (digest < 0 && name.LastIndexOf(':') <= name.LastIndexOf('/')) name += ":latest";
        var slash = name.IndexOf('/');
        var first = slash < 0 ? name : name[..slash];
        if (slash < 0 || !(first.Contains('.') || first.Contains(':') || first.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            name = "docker.io/" + name;
        var domainEnd = name.IndexOf('/');
        var domain = name[..domainEnd].ToLowerInvariant();
        if (domain == "index.docker.io") domain = "docker.io";
        var remainder = name[(domainEnd + 1)..];
        if (domain == "docker.io" && !remainder.Contains('/')) remainder = "library/" + remainder;
        return domain + "/" + remainder + suffix;
    }
}
