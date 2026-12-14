namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal static RemoteImageInputs RememberLocalPaths(RemoteImageInputs stored, RemoteImageInputs selected) => stored with
    {
        Base = stored.Base with { LocalPath = selected.Base.LocalPath },
        Platform = stored.Platform with { LocalPath = selected.Platform.LocalPath },
        Edt = stored.Edt is { } edt && selected.Edt is { } source ? edt with { LocalPath = source.LocalPath } : stored.Edt,
        RunnerFilePath = stored.RunnerSha256 is not null && stored.RunnerSha256 == selected.RunnerSha256
            ? selected.RunnerFilePath : stored.RunnerFilePath
    };

    internal Task<RemoteImageInputs> PrepareLocalInputsAsync(RemoteImageInputs inputs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateLocalFile(inputs.Base.LocalPath, inputs.BaseFormat == RemoteBaseFormat.File ? "1Cv8.1CD" : "base.dt");
        ValidateLocalFile(inputs.Platform.LocalPath, "platform.run");
        if (inputs.Edt is { } edt) ValidateLocalFile(edt.LocalPath, "edt.tar.gz");
        // These files build the image on the PC; delivery does not upload them to server inputs.
        return Task.FromResult(inputs with
        {
            Base = new(inputs.Base.LocalPath), Platform = new(inputs.Platform.LocalPath),
            BaseUploadTarget = null,
            Edt = inputs.Edt is { } selectedEdt ? new(selectedEdt.LocalPath) : null,
            RunnerServerPath = null, RunnerStorageScope = null
        });
    }
}
