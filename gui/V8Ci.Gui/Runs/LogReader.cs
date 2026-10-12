using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed record LogPage(string Text, long NextOffset, int BytesRead, bool IsEndOfFile, bool WasReset);

public sealed class LogReader
{
    private readonly string[] secrets;
    private readonly int retainedCharacters;
    private readonly Dictionary<string, Cursor> cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim gate = new(1, 1);

    public LogReader(IReadOnlyList<string>? sensitiveValues = null)
    {
        secrets = (sensitiveValues ?? []).Where(value => value.Length != 0)
            .SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        if (secrets.Length > 4096 || secrets.Sum(value => (long)value.Length) > 8 * 1024 * 1024 || secrets.Any(value => value.Length > 512 * 1024))
            throw new ArgumentException("Слишком большой набор секретов операции.");
        retainedCharacters = secrets.Length == 0 ? 0 : secrets[0].Length - 1;
    }

    public async Task<LogPage> ReadPageAsync(string path, long offset, int maxBytes, CancellationToken ct, bool completed = false)
    {
        if (offset < 0 || maxBytes is < 1 or > 128 * 1024) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        path = Path.GetFullPath(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь журнала изменился.");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var identity = Identify(stream.SafeFileHandle);
            var reset = false;
            cursors.TryGetValue(path, out var existing);
            if (secrets.Length != 0 && offset != 0 && (existing is null || existing.Identity == identity && existing.NextOffset != offset))
                throw new IOException("Продолжайте чтение журнала с подтверждённой позиции либо перечитайте с начала.");
            if (!cursors.TryGetValue(path, out var cursor) || cursor.Identity != identity || stream.Length < offset || cursor.NextOffset != offset)
            {
                reset = cursor is not null;
                if (cursor is not null && (cursor.Identity != identity || stream.Length < offset)) offset = 0;
                cursor = new(identity) { NextOffset = offset };
                if (cursors.Count >= 4096 && !cursors.ContainsKey(path)) throw new IOException("Слишком много журналов запуска.");
                cursors[path] = cursor;
            }
            stream.Position = offset;
            var bytes = new byte[maxBytes];
            var count = await stream.ReadAsync(bytes, ct).ConfigureAwait(false);
            var eof = stream.Position >= stream.Length;
            var characters = new char[count + 2];
            cursor.Decoder.Convert(bytes.AsSpan(0, count), characters, completed && eof, out _, out var charsUsed, out _);
            cursor.Pending += new string(characters, 0, charsUsed);
            var safeEnd = completed && eof ? cursor.Pending.Length : Math.Max(0, cursor.Pending.Length - retainedCharacters);
            var output = new StringBuilder(); var consumed = 0;
            while (consumed < safeEnd)
            {
                var matchStart = int.MaxValue; string? matched = null;
                foreach (var secret in secrets)
                {
                    var index = cursor.Pending.IndexOf(secret, consumed, StringComparison.Ordinal);
                    if (index >= 0 && index < matchStart) { matchStart = index; matched = secret; }
                }
                if (matched is null || matchStart >= safeEnd)
                { output.Append(cursor.Pending, consumed, safeEnd - consumed); consumed = safeEnd; }
                else
                {
                    output.Append(cursor.Pending, consumed, matchStart - consumed).Append("[скрыто]");
                    consumed = matchStart + matched.Length;
                }
            }
            cursor.Pending = cursor.Pending[consumed..];
            cursor.NextOffset = stream.Position;
            return new(output.ToString(), cursor.NextOffset, count, eof, reset);
        }
        finally { gate.Release(); }
    }

    private sealed class Cursor(string identity)
    {
        public string Identity { get; } = identity;
        public Decoder Decoder { get; } = new UTF8Encoding(false, false).GetDecoder();
        public string Pending { get; set; } = "";
        public long NextOffset { get; set; }
    }

    private static string Identify(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("Не удалось проверить файл журнала.");
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerialNumber, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
