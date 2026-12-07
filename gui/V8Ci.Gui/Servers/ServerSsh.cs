using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace V8Ci.Gui.Servers;

public sealed record ServerCommandResult(int ExitCode, string Output, string Error);

public interface IServerSsh
{
    Task<ServerCommandResult> RunBinaryAsync(string command, Stream input, CancellationToken ct, TimeSpan timeout)
        => throw new NotSupportedException("SSH-транспорт не поддерживает бинарную передачу образа.");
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

public sealed class ServerConnectionException(string message, Exception inner) : IOException(message, inner);

public sealed class ServerSsh(ServerProfile profile, ServerProfileStore? store = null, string? credential = null) : IServerSsh
{
    internal static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(2);
    private const int MaxOutputCharacters = 4 * 1024 * 1024;

    public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null) =>
        WithClientAsync(info => new SshClient(info), (client, token) => RunCommandAsync(client, command, standardInput, token),
            timeout ?? CommandTimeout, ct);

    public Task<ServerCommandResult> RunBinaryAsync(string command, Stream input, CancellationToken ct, TimeSpan timeout) =>
        WithClientAsync(info => new SshClient(info), (client, token) => RunBinaryCommandAsync(client, command, input, token), timeout, ct);

    private static async Task<ServerCommandResult> RunBinaryCommandAsync(SshClient client, string command, Stream source, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var request = client.CreateCommand(LinuxText(command));
        var execute = request.ExecuteAsync(stop.Token);
        var output = ReadBoundedAsync(request.OutputStream, stop);
        var error = ReadBoundedAsync(request.ExtendedOutputStream, stop);
        using var input = request.CreateInputStream();
        try
        {
            await PumpInputAsync(source, input, execute, stop.Token).ConfigureAwait(false);
            await Task.WhenAll(execute, output, error).ConfigureAwait(false);
            return new(request.ExitStatus ?? throw new IOException("SSH-сервер не подтвердил завершение загрузки."),
                await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch
        {
            stop.Cancel();
            input.Dispose(); // Close the channel input and send EOF, including on cancellation.
            try { await Task.WhenAll(execute, output, error).ConfigureAwait(false); } catch (Exception) { }
            throw;
        }
    }

    internal static async Task PumpInputAsync(Stream source, Stream input, Task execute, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = source.CopyToAsync(input, 128 * 1024, stop.Token);
        try
        {
            var first = await Task.WhenAny(execute, pump).ConfigureAwait(false);
            if (first == execute && !pump.IsCompleted)
            {
                stop.Cancel();
                input.Dispose();
                throw new IOException("SSH-команда завершилась до окончания передачи образа.");
            }
            await pump.ConfigureAwait(false);
            input.Dispose(); // SSH.NET input stream sends EOF on Dispose; Flush alone does not.
            await execute.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            try { await pump.ConfigureAwait(false); } catch (Exception) { }
        }
    }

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

    private static SftpClient CreateSftpClient(ConnectionInfo info) => new(info) { OperationTimeout = TimeSpan.FromSeconds(20) };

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
        // Connection cancellation has its own five-second deadline. SSH flow control also uses
        // ConnectionInfo.Timeout while uploading, so keep the session timeout independent.
        var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, authentication) { Timeout = TimeSpan.FromSeconds(20) };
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
            catch (Exception) when (rejected is not null) { throw rejected; }
            catch (OperationCanceledException error) when (connect.IsCancellationRequested && !token.IsCancellationRequested)
            { throw ConnectionFailure(profile, error); }
            catch (Exception error) when (error is SshException or SocketException or TimeoutException)
            { throw ConnectionFailure(profile, error); }
            return await operation(client, token).ConfigureAwait(false);
        }
        catch (SshException) when (rejected is not null) { throw rejected; }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new TimeoutException("Истекло время выполнения операции по SSH.", error); }
    }

    internal static ServerConnectionException ConnectionFailure(ServerProfile profile, Exception error)
    {
        var address = $"{profile.Host}:{profile.Port}";
        var message = error switch
        {
            SshAuthenticationException => $"Не удалось войти на {address}. Проверьте пользователя, пароль или SSH-ключ в «Настроить SSH».",
            SocketException {SocketErrorCode:SocketError.ConnectionRefused} => $"Сервер {address} отклонил SSH-подключение. Проверьте, что служба SSH работает и порт указан верно.",
            SocketException {SocketErrorCode:SocketError.HostNotFound or SocketError.NoData} => $"Не найден сервер {address}. Проверьте имя или IP-адрес.",
            SocketException {SocketErrorCode:SocketError.TimedOut} => $"Сервер {address} не ответил за 5 секунд. Возможно, он выключен или недоступен по сети. Проверьте питание сервера, сеть и порт SSH.",
            OperationCanceledException or SshOperationTimeoutException or TimeoutException => $"Сервер {address} не ответил за 5 секунд. Возможно, он выключен или недоступен по сети. Проверьте питание сервера, сеть и порт SSH.",
            _ => $"Не удалось подключиться к серверу {address} по SSH. Проверьте, что сервер включён, доступен по сети и служба SSH работает."
        };
        return new(message, error);
    }

    private static async Task<ServerCommandResult> RunCommandAsync(SshClient client, string command, string? standardInput, CancellationToken ct)
    {
        (command,standardInput)=PrepareScriptTransport(command,standardInput);
        using var commandCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = commandCancellation.Token;
        using var request = client.CreateCommand(LinuxText(command));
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

    internal static string LinuxText(string text) => text.ReplaceLineEndings("\n");

    internal static (string Command,string? StandardInput) PrepareScriptTransport(string command,string? standardInput)
        // Large offline manifests exceed SSH.NET's exec-request packet limit.
        // Scripts without a separate input can stream through the existing stdin path.
        =>standardInput is null&&Encoding.UTF8.GetByteCount(command)>32*1024
            ?("bash -s",LinuxText(command)):(command,standardInput);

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
