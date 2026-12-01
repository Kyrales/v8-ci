using System.IO;

namespace V8Ci.Gui.Servers;

internal enum ImageInputKind { Base, Platform, Edt }
internal sealed record SavedImagePath(string Path, string? Version, RemoteBaseFormat? BaseFormat);

internal static class SavedImagePaths
{
    internal static IReadOnlyList<RemoteImageInputs> Read(LocalImageSettingsStore local, ServerProfileStore servers) => local.ReadCompositions()
        .Concat(servers.Load().SelectMany(ServerProjectProfiles.Configurations).SelectMany(profile => new[] { profile.ImageInputs, profile.PendingImageInputs }).OfType<RemoteImageInputs>()).ToArray();

    internal static IReadOnlyList<SavedImagePath> Collect(IEnumerable<RemoteImageInputs> inputs, ImageInputKind kind)
    {
        var unique = new Dictionary<string, SavedImagePath>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            var path = (kind switch { ImageInputKind.Base => input.Base.LocalPath, ImageInputKind.Platform => input.Platform.LocalPath,
                _ => input.Edt?.LocalPath })?.Trim();
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) continue;
            try
            {
                var canonical = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
                unique.TryAdd(canonical, new(path, kind switch { ImageInputKind.Platform => input.PlatformVersion, ImageInputKind.Edt => input.EdtVersion, _ => null },
                    kind == ImageInputKind.Base ? input.BaseFormat : null));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return unique.Values.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
