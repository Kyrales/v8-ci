using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public enum ProcessObservation { Alive, Exited, Unknown }

public sealed class OperationRecovery(OperationRegistry registry, Func<OperationRecord, Task<ProcessObservation>>? inspect = null)
{
    public async Task<IReadOnlyList<OperationRecord>> ReconcileAsync(CancellationToken ct, IReadOnlySet<Guid>? owned = null)
    {
        registry.Refresh();
        var observations = new List<OperationRecord>();
        foreach (var record in registry.Active)
        {
            if (owned?.Contains(record.Id) == true) continue;
            ct.ThrowIfCancellationRequested();
            var observation = await (inspect?.Invoke(record) ?? InspectAsync(record));
            var recovered = record with { State = observation switch {
                ProcessObservation.Alive => OperationState.Running,
                ProcessObservation.Exited when record.Kind is OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate => OperationState.Unknown,
                ProcessObservation.Exited => OperationState.Interrupted, _ => OperationState.Unknown } };
            registry.SetRecovered(recovered); observations.Add(recovered);
        }
        return observations;
    }

    public static Task<ProcessObservation> InspectAsync(OperationRecord record) => Task.Run(() => Inspect(record));
    private static ProcessObservation Inspect(OperationRecord record)
    {
        if (record.ProcessId is not { } pid || record.ProcessCreationTime is null || string.IsNullOrWhiteSpace(record.ExecutableIdentity)) return ProcessObservation.Unknown;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return ProcessObservation.Exited;
            if (new DateTimeOffset(process.StartTime.ToUniversalTime()) != record.ProcessCreationTime) return ProcessObservation.Unknown;
            var executable = process.MainModule?.FileName;
            if (executable is null || !ProjectCatalog.FinalPath(executable).Equals(ProjectCatalog.FinalPath(record.Executable), StringComparison.OrdinalIgnoreCase)) return ProcessObservation.Unknown;
            using var stream = File.OpenRead(executable);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(record.ExecutableIdentity, StringComparison.OrdinalIgnoreCase) ? ProcessObservation.Alive : ProcessObservation.Unknown;
        }
        catch (ArgumentException) { return ProcessObservation.Exited; }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        { return ProcessObservation.Unknown; }
    }
}
