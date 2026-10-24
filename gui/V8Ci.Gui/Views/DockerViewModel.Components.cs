using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    private ComponentBuildOperation? componentOperation;
    private void ComponentOperationChanged()
    { if (componentOperation is { } current) { Status = current.Status; Error = current.Error; } StateChanged(); }

    private async Task<bool> BuildComponentsAsync(DockerBuildSettings build, CancellationToken ct)
    {
        var owner = await OwnerAsync(); var source = documents; var sourceEnvironment = environment;
        var sourceDrafts = source.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
        var targetProfile = profile?.Name; var targetVariable = variable;
        var recipe = new ComponentImageRecipe().Generate(build, build.ComponentPlatformImage, build.ComponentEdtImage);
        if (recipe.Values.Any(text => SafeReference(text) != text)) throw new InvalidOperationException("Рецепт содержит закрытое значение.");
        if (componentOperation is { } previous) { previous.Changed -= ComponentOperationChanged; previous.Output -= Append; previous.Dispose(); }
        componentOperation = new(owner.Executable, registry, probeEnvironment);
        componentOperation.Changed += ComponentOperationChanged; componentOperation.Output += Append;
        ClearOperationLog();
        var result = await componentOperation.BuildAsync(owner, build, ct);
        if (componentOperation.WorkspaceDirectory is { } path && Directory.Exists(path))
        { if (!preparedContexts.Contains(path)) preparedContexts.Add(path); preparedContextPath = path; Changed(nameof(PreparedContextPath)); }
        Status = componentOperation.Status; Error = componentOperation.Error;
        if (!result.Succeeded || result.Image is null) return false;
        selectedImage = result.Image; candidateReference = result.Image.Reference; Changed(nameof(CandidateReference)); ImageReady = true;
        Changed(nameof(SelectedImage)); Changed(nameof(Reference));
        if (!await ConfirmApplyAsync(result.Image.Reference) || !ReferenceEquals(source, documents) || !ReferenceEquals(sourceEnvironment, environment) ||
            source.Documents.Any(file => !sourceDrafts.TryGetValue(file.Path, out var hash) || hash != file.DraftHash) || !await ReadinessService.FilesMatchAsync(owner, ct))
        { Status = "Образ собран, настройки не применены"; return true; }
        new ImageApplication(environment, targetProfile, settings).PrepareApply(documents, targetVariable, result.Image);
        reference = result.Image.Reference; Changed(nameof(Reference));
        EnvironmentApplied = await SaveAfterSuccess(ct);
        Status = EnvironmentApplied ? "Образ собран, настройки сохранены" : "Образ собран · настройки не сохранены; нажмите «Сохранить»";
        return true;
    }
}
