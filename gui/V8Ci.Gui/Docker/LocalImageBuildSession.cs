using System.Diagnostics;
using System.Text;

namespace V8Ci.Gui.Docker;

// Observation state lives in Shell, so navigating away never starts or cancels another build.
internal sealed class LocalImageBuildSession(string reference)
{
    internal V8Ci.Gui.Servers.ServerProfile? ServerTarget { get; init; }
    internal V8Ci.Gui.Servers.IServerSsh? ServerTransport { get; init; }
    internal LocalImageBuildResult? LocalReadyResult { get; set; }
    internal V8Ci.Gui.Servers.RemoteImageBuildState? DeliveryResult { get; set; }
    internal string? DeliveryError { get; set; }
    internal string? DeliveryWarning { get; set; }
    internal bool DeliveryUncertain { get; set; }
    internal V8Ci.Gui.Servers.RegistryPublicationResult? Publication {get;set;}
    internal bool Successful => Result is { Verified: true, Uncertain: false, Application.Applied: true } &&
        (ServerTarget is null || DeliveryResult is { Verified: true } && DeliveryError is null);
    internal string Reference { get; } = reference;
    internal Stopwatch Clock { get; } = Stopwatch.StartNew();
    internal LocalBuildProgress Progress { get; private set; } = new("validate", "");
    internal LocalImageBuildResult? Result { get; private set; }
    internal string Log => log.ToString();
    internal bool Notified { get; set; }
    internal Task? Observation { get; set; }
    internal CancellationTokenSource Cancellation { get; } = new();
    internal event Action? Changed;
    private readonly StringBuilder log = new();
    internal void Report(LocalBuildProgress value) { Progress = value; Changed?.Invoke(); }
    internal void Append(string line)
    {
        log.AppendLine(line);
        if (log.Length > 2 * 1024 * 1024) log.Remove(0, log.Length - 1024 * 1024);
        Changed?.Invoke();
    }
    internal void Finish(LocalImageBuildResult result) { Result = result; Clock.Stop(); Changed?.Invoke(); }
}
