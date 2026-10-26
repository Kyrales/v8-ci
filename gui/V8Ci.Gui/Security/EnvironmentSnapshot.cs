using System.Collections.ObjectModel;
using System.IO;

namespace V8Ci.Gui.Security;

public static class EnvironmentSnapshot
{
    public static async Task<IReadOnlyDictionary<string, string>> CreateAsync(string projectId, EnvDocument document,
        IReadOnlyDictionary<string, string> inherited, SecretStore? store = null, IReadOnlyDictionary<string, string>? protectedValues = null, bool allowMissingSecrets = false)
    {
        if (!document.IsValid) throw new InvalidOperationException("Исправьте env-файл перед запуском.");
        var result = new Dictionary<string, string>(inherited, StringComparer.OrdinalIgnoreCase);
        // Copy entries before awaiting: later form edits cannot change an operation snapshot.
        var entries = document.Entries.ToArray();
        foreach (var entry in entries)
        {
            if (entry.Kind == EnvValueKind.Unset) continue;
            var value = entry.Kind == EnvValueKind.SecretReference
                ? protectedValues is not null ? protectedValues.GetValueOrDefault(entry.Value!) : await (store ?? new SecretStore()).GetAsync(projectId, entry.Value!).ConfigureAwait(false) : entry.Value;
            if (value is null)
            {
                if (allowMissingSecrets) { result.Remove(entry.Name); continue; }
                throw new IOException("Не задано защищённое значение: " + entry.Name);
            }
            result[entry.Name] = value;
        }
        return new ReadOnlyDictionary<string, string>(result);
    }
}
