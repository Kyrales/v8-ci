using System.Globalization;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Docker;

internal static class DockerImageSize
{
    // Docker image ls exposes its summary size as a human-readable decimal value.
    // In a containerd store this differs from image inspect's content size.
    internal static long? Parse(string? value)
    {
        if (value is null) return null;
        var match = Regex.Match(value.Trim(), @"\A([0-9]+(?:\.[0-9]+)?)\s*(B|kB|MB|GB|TB|PB|KiB|MiB|GiB|TiB|PiB)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return null;
        var factor = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "B" => 1m, "KB" => 1000m, "MB" => 1000000m, "GB" => 1000000000m,
            "TB" => 1000000000000m, "PB" => 1000000000000000m,
            "KIB" => 1024m, "MIB" => 1048576m, "GIB" => 1073741824m,
            "TIB" => 1099511627776m, "PIB" => 1125899906842624m, _ => 0m
        };
        if (factor == 0 || number > long.MaxValue / factor) return null;
        return (long)(number * factor);
    }
}
