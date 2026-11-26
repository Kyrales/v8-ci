using System.IO;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace V8Ci.Gui.Servers;

public sealed record ServerCommandResult(int ExitCode, string Output, string Error);

public interface IServerSsh
{
    Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null);
    Task UploadAsync(Stream source, string remotePath, CancellationToken ct);
    Task DownloadAsync(string remotePath, Stream target, CancellationToken ct);
}

public sealed class ServerHostKeyException(string fingerprint, bool isChanged) : IOException(
    isChanged ? "Ключ SSH-сервера изменился. Сверьте новый отпечаток." : "Сверьте отпечаток ключа SSH-сервера.")
{
    public string Fingerprint { get; } = fingerprint;
    public bool IsChanged { get; } = isChanged;
}

public sealed class ServerSsh(ServerProfile profile, ServerProfileStore? store = null, string? credential = null) : IServerSsh
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(2);
    private const int MaxOutputCharacters = 4 * 1024 * 1024;

    public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null) =>
        WithClientAsync(info => new SshClient(info), (client, token) => RunCommandAsync(client, command, standardInput, token),
            timeout ?? CommandTimeout, ct);

    public Task UploadAsync(Stream source, string remotePath, CancellationToken ct)
    {
        ValidateAbsolutePath(remotePath);
        return WithClientAsync(CreateSftpClient, async (client, token) =>
        {
            await client.UploadFileAsync(source, remotePath, canOverride: false, cancellationToken: token).ConfigureAwait(false);
            return true;
        }, TransferTimeout, ct);
    }

    public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct)
    {
        ValidateAbsolutePath(remotePath);
        return WithClientAsync(CreateSftpClient, async (client, token) =>
        {
            await client.DownloadFileAsync(remotePath, target, token).ConfigureAwait(false);
            return true;
        }, TransferTimeout, ct);
    }

    private static SftpClient CreateSftpClient(ConnectionInfo info) => new(info) { OperationTimeout = ConnectionTimeout };

    private async Task<T> WithClientAsync<TClient, T>(Func<ConnectionInfo, TClient> createClient,
        Func<TClient, CancellationToken, Task<T>> operation, TimeSpan timeout, CancellationToken ct) where TClient : BaseClient
    {
        profile.ValidateConnection();
        using var operationTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        operationTimeout.CancelAfter(timeout);
        var token = operationTimeout.Token;
        var needsTrust = string.IsNullOrWhiteSpace(profile.HostKeyFingerprint);
        var secret = needsTrust ? null : credential ?? await (store ?? new ServerProfileStore()).ReadCredential(profile).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var key = !needsTrust && profile.Authentication == ServerAuthentication.PrivateKey
            ? await Task.Run(() => new PrivateKeyFile(profile.PrivateKeyPath, secret), token).ConfigureAwait(false)
            : null;
        using AuthenticationMethod authentication = needsTrust ? new NoneAuthenticationMethod(profile.Username)
            : key is null ? new PasswordAuthenticationMethod(profile.Username, secret ?? "")
            : new PrivateKeyAuthenticationMethod(profile.Username, key);
        var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, authentication) { Timeout = ConnectionTimeout };
        using var client = createClient(info);
        ServerHostKeyException? rejected = null;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            try
            {
                VerifyHostKey(profile.HostKeyFingerprint, e.HostKey);
                e.CanTrust = true;
            }
            catch (ServerHostKeyException error) { rejected = error; }
        };

        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(ConnectionTimeout);
            try { await client.ConnectAsync(connect.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (connect.IsCancellationRequested && !token.IsCancellationRequested)
            { throw new TimeoutException("Истекло время подключения к SSH-серверу.", error); }
            return await operation(client, token).ConfigureAwait(false);
        }
        catch (SshException) when (rejected is not null) { throw rejected; }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new TimeoutException("Истекло время выполнения операции по SSH.", error); }
    }

    private static async Task<ServerCommandResult> RunCommandAsync(SshClient client, string command, string? standardInput, CancellationToken ct)
    {
        using var commandCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = commandCancellation.Token;
        using var request = client.CreateCommand(command);
        var execute = request.ExecuteAsync(token);
        var output = ReadBoundedAsync(request.OutputStream, commandCancellation);
        var error = ReadBoundedAsync(request.ExtendedOutputStream, commandCancellation);
        try
        {
            if (standardInput is not null && !execute.IsCompleted)
            {
                using var input = request.CreateInputStream();
                var inputBytes = Encoding.UTF8.GetBytes(standardInput);
                try { await input.WriteAsync(inputBytes, token).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(inputBytes); }
            }
        }
        catch
        {
            commandCancellation.Cancel();
            try { await Task.WhenAll(execute, output, error).ConfigureAwait(false); }
            catch (Exception) { }
            ct.ThrowIfCancellationRequested();
            throw;
        }
        await Task.WhenAll(execute, output, error).ConfigureAwait(false);
        var exit = request.ExitStatus ?? throw new IOException("SSH-сервер не подтвердил код завершения команды.");
        return new ServerCommandResult(exit, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static async Task<string> ReadBoundedAsync(Stream stream, CancellationTokenSource cancellation)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var output = new StringBuilder();
        var block = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(block.AsMemory(), cancellation.Token).ConfigureAwait(false);
            if (count == 0) return output.ToString();
            if (output.Length + count > MaxOutputCharacters)
            {
                cancellation.Cancel();
                throw new IOException("Команда SSH превысила лимит вывода.");
            }
            output.Append(block, 0, count);
        }
    }

    internal static void VerifyHostKey(string? expected, ReadOnlySpan<byte> key)
    {
        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
        if (!string.Equals(expected?.Trim(), fingerprint, StringComparison.Ordinal))
            throw new ServerHostKeyException(fingerprint, !string.IsNullOrWhiteSpace(expected));
    }

    public static string ValidateAbsolutePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith('/') || path.Any(char.IsControl) || path.Contains('\\') ||
            (path.Length > 1 && path[1..].Split('/').Any(part => part is "" or "." or "..")))
            throw new ArgumentException("Требуется абсолютный Linux-путь без неоднозначных компонентов.", nameof(path));
        return path;
    }

    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("Аргумент команды содержит нулевой символ.", nameof(value));
        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }
}
