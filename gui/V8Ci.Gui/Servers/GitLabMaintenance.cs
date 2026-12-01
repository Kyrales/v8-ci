using System.Globalization;
using System.IO;

namespace V8Ci.Gui.Servers;

internal sealed class GitLabMaintenance(CiProviderClient client, CiProjectLink project, string token,
    IServerSsh ssh, string lockPath)
{
    public async Task ApplyAsync(GitLabRunner selected, Func<CancellationToken,Task> operation, CancellationToken ct,
        Action<PendingServerMaintenance?> checkpoint)
    {
        var owner = Guid.NewGuid().ToString("N");
        var ownership = new RemoteMaintenanceLock(ssh,lockPath,owner);
        var runner = await client.GetRunnerAsync(project,token,selected.Id,ct);
        if (runner.RunnerType != "project_type" || !runner.ProjectIds.Contains(project.ProjectId))
            throw new InvalidOperationException("Выбранный Runner не принадлежит проекту.");
        var pending = new PendingServerMaintenance(owner,runner.Id,runner.Paused,lockPath);
        checkpoint(pending);
        if (!await ownership.AcquireAsync(ct))
        {
            checkpoint(null);
            throw new IOException("На сервере уже выполняется обслуживание.");
        }

        var mayHaveChangedPause = false;
        var safeToRelease = true;
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (await HasWorkAsync(runner,ct))
            {
                if (runner.Paused || DateTimeOffset.UtcNow >= deadline)
                    throw new InvalidOperationException("Дождитесь завершения активных pipeline и повторите.");
                await Task.Delay(TimeSpan.FromSeconds(3),ct);
            }
            var current = await client.GetRunnerAsync(project,token,runner.Id,ct);
            if (current.Paused != runner.Paused || !current.ProjectIds.ToHashSet().SetEquals(runner.ProjectIds))
                throw new InvalidOperationException("Настройки Runner изменились во время ожидания. Обновите подключение.");
            if (!runner.Paused)
            {
                safeToRelease = false;
                mayHaveChangedPause = true;
                await client.SetRunnerPausedAsync(project,token,runner.Id,true,ct);
                if (!(await client.GetRunnerAsync(project,token,runner.Id,ct)).Paused)
                    throw new IOException("Не удалось подтвердить паузу Runner.");
                safeToRelease = true;
            }
            if (await HasWorkAsync(runner,ct))
                throw new InvalidOperationException("Во время приостановки появился активный pipeline. Изменений не было.");
            safeToRelease = false;
            await operation(ct);
            safeToRelease = true;
        }
        finally
        {
            if (safeToRelease)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (mayHaveChangedPause)
                {
                    await client.SetRunnerPausedAsync(project,token,runner.Id,false,cleanup.Token);
                    if ((await client.GetRunnerAsync(project,token,runner.Id,cleanup.Token)).Paused)
                        throw new IOException("Не удалось подтвердить восстановление Runner. Блокировка сохранена.");
                }
                await ownership.ReleaseAsync(cleanup.Token);
                checkpoint(null);
                try { await ownership.CleanupAsync(cleanup.Token); } catch (Exception error) when (error is IOException or TimeoutException or Renci.SshNet.Common.SshException or OperationCanceledException) { }
            }
        }
    }

    public async Task RecoverAsync(PendingServerMaintenance pending,Func<CancellationToken,Task> verify,CancellationToken ct)
    {
        if (pending.LockPath != lockPath || !Guid.TryParseExact(pending.Owner,"N",out _))
            throw new InvalidOperationException("Запись блокировки не относится к этому проекту.");
        var ownership = new RemoteMaintenanceLock(ssh,lockPath,pending.Owner);
        if (!await ownership.IsOwnedAsync(ct))
        {
            if (!await ownership.WasReleasedAsync(ct) && !await ownership.AbandonUnclaimedAsync(ct))
                throw new InvalidOperationException("Блокировка не принадлежит этой операции.");
            await verify(ct);
            return;
        }
        var runner = await client.GetRunnerAsync(project,token,pending.RunnerId,ct);
        if (runner.RunnerType != "project_type" || !runner.ProjectIds.Contains(project.ProjectId))
            throw new InvalidOperationException("Runner изменился после начала операции.");
        if ((await client.ListRunnerJobsAsync(project,token,pending.RunnerId,ct)).Count > 0)
            throw new InvalidOperationException("Дождитесь завершения заданий Runner.");
        await verify(ct);
        if (runner.Paused != pending.InitiallyPaused)
            await client.SetRunnerPausedAsync(project,token,pending.RunnerId,pending.InitiallyPaused,ct);
        if ((await client.GetRunnerAsync(project,token,pending.RunnerId,ct)).Paused != pending.InitiallyPaused)
            throw new IOException("Не удалось подтвердить состояние Runner.");
        await ownership.ReleaseAsync(ct);
    }

    private async Task<bool> HasWorkAsync(GitLabRunner runner, CancellationToken ct)
    {
        if ((await client.ListRunnerJobsAsync(project,token,runner.Id,ct)).Count != 0) return true;
        foreach (var id in runner.ProjectIds)
            if ((await client.ListActiveGitLabPipelinesAsync(project,token,id,ct)).Count != 0) return true;
        return false;
    }
}
