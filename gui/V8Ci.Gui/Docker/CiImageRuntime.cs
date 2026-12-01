using System.IO;

namespace V8Ci.Gui.Docker;

public static class CiImageRuntime
{
    public static async Task StageAsync(string contextDirectory, CancellationToken ct)
    {
        var root = Path.GetFullPath(contextDirectory);
        SeedPreparation.RequireRegular(root);
        if (!Directory.Exists(root)) throw new IOException("Не найден каталог контекста CI-образа.");
        using var source = await OpenAsync(ct);
        using var output = new FileStream(Path.Combine(root, "v8-ci"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        await source.CopyToAsync(output, ct);
    }

    internal static async Task<Stream> OpenAsync(CancellationToken ct)
    {
        var source = typeof(CiImageRuntime).Assembly.GetManifestResourceStream("V8Ci.Gui.CiImageRuntime.linux-musl")
            ?? throw new IOException("В GUI отсутствует Linux musl v8-ci для итогового образа. Пересоберите релиз через build-release.ps1.");
        try
        {
            var header = new byte[64];
            await source.ReadExactlyAsync(header, ct);
            if (source.Length > 512L * 1024 * 1024 || !header.AsSpan(0, 6).SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1 }) || header[18] != 62 || header[19] != 0)
                throw new IOException("Встроенный v8-ci должен быть Linux x64 musl binary.");
            source.Position = 0;
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }
}
