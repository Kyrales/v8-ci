using System.IO;

namespace V8Ci.Gui.Servers;

internal enum ImageInputKind { Base, Platform, Edt, Runner }
internal sealed record SavedImagePath(string Path, string? Version, string? BaseLogin);

internal static class SavedImagePaths
{
    internal static IReadOnlyList<RemoteImageInputs> Read(LocalImageSettingsStore local, ServerProfileStore servers) => local.ReadCompositions()
        .Concat(servers.Load().SelectMany(ServerProjectProfiles.Configurations).SelectMany(profile => new[] { profile.ImageInputs, profile.PendingImageInputs }).OfType<RemoteImageInputs>()).ToArray();

    internal static IReadOnlyList<SavedImagePath> Collect(IEnumerable<RemoteImageInputs> inputs, ImageInputKind kind, RemoteBaseFormat? baseFormat = null)
    {
        var unique = new Dictionary<(string Path, string? Login), SavedImagePath>();
        foreach (var input in inputs)
        {
            var path = (kind switch { ImageInputKind.Base => input.Base.LocalPath, ImageInputKind.Platform => input.Platform.LocalPath,
                ImageInputKind.Edt => input.Edt?.LocalPath, ImageInputKind.Runner => input.RunnerFilePath, _ => null })?.Trim();
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) continue;
            if (kind == ImageInputKind.Base && (baseFormat is not null && input.BaseFormat != baseFormat ||
                !MatchesBaseFormat(path, input.BaseFormat))) continue;
            try
            {
                var canonical = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
                var login = kind == ImageInputKind.Base && input.BaseFormat == RemoteBaseFormat.File ? input.BaseLogin : null;
                unique.TryAdd((canonical.ToUpperInvariant(), login), new(path, kind switch { ImageInputKind.Platform => input.PlatformVersion,
                    ImageInputKind.Edt => input.EdtVersion, ImageInputKind.Runner => input.RunnerVersion, _ => null },
                    login));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return unique.Values.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool MatchesBaseFormat(string path, RemoteBaseFormat format) => format == RemoteBaseFormat.File
        ? string.Equals(Path.GetFileName(path), "1Cv8.1CD", StringComparison.OrdinalIgnoreCase)
        : string.Equals(Path.GetExtension(path), ".dt", StringComparison.OrdinalIgnoreCase);
}
