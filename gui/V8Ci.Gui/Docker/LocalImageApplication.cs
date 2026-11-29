using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Docker;

public sealed class LocalImageApplication
{
    internal static void PrepareProfile(DocumentSet documents, string? profile, DockerImage image)
    {
        var document = documents.Get(documents.ConfigurationPath);
        if (document.IsDirty || document.IsReadOnly || !document.IsSyntaxValid || document.HasExternalChange || documents.HasUnresolvedWrites)
            throw new InvalidOperationException("Образ собран; профиль не изменён: сохраните или сравните изменения конфигурации.");
        var form = new ConfigurationForm(documents, document.Path, "orchestrator");
        var profiles = form.ReadValue(["profiles"]) as JsonObject;
        if (profile == "Основной" && profiles is null) profile = null;
        if (profile is not null && profiles?[profile] is not JsonObject)
            throw new InvalidOperationException("Образ собран; исходный профиль запуска больше не существует.");
        string[] ownPath = profile is null ? ["executor"] : ["profiles", profile, "executor"];
        var own = form.ReadValue(ownPath) as JsonObject;
        var effective = own ?? form.ReadValue(["executor"]) as JsonObject;
        if (effective?["type"]?.GetValue<string>() != "docker")
            throw new InvalidOperationException("Образ собран; выбранный профиль использует нативный запуск. Настройки профиля не изменены.");
        ComponentImageRecipe.ValidateReference(image.Reference);
        if (own is null)
        {
            var replacement = (JsonObject)effective.DeepClone();
            replacement["image"] = image.Reference;
            documents.SetYamlValue(document.Path, ownPath, replacement);
        }
        else documents.SetYamlValue(document.Path, [.. ownPath, "image"], image.Reference);
        if (document.NeedsDiffApproval) documents.ApproveRewrite(document.Path, document.DraftHash);
    }
}
