using System.Text.Encodings.Web;
using System.Text.Json;

namespace V8Ci.Gui.Storage;

// File presentation only. Identity keys and canonical permission hashes keep their own serializers.
internal static class SettingsJson
{
    internal static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
