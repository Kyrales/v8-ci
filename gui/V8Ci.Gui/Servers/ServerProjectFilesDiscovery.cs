using System.IO;
using System.Text.Json;

namespace V8Ci.Gui.Servers;

internal static class ServerProjectFilesDiscovery
{
    internal sealed record Page<T>(T[] Nodes, int? NextOffset, string[]? Errors = null);
    internal sealed record Result<T>(T[] Nodes, string[] Errors);

    internal static async Task<Result<T>> ReadAsync<T>(
        Func<int, CancellationToken, Task<Page<T>>> readPage, CancellationToken ct)
    {
        var nodes = new List<T>();
        var errors = new List<string>();
        var offset = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await readPage(offset, ct).ConfigureAwait(false);
                if (page.Nodes is null)
                    throw new InvalidDataException("Список объектов отсутствует в ответе сервера.");
                nodes.AddRange(page.Nodes);
                if (page.Errors is not null)
                    errors.AddRange(page.Errors);
                if (page.NextOffset is not { } next)
                    break;
                if (next <= offset)
                {
                    errors.Add("Сервер вернул повторную страницу списка файлов.");
                    break;
                }
                offset = next;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or JsonException)
        {
            errors.Add("Не удалось прочитать все страницы списка файлов.");
        }
        return new(nodes.ToArray(), errors.Distinct(StringComparer.Ordinal).ToArray());
    }
}
