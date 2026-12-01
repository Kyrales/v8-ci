using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Projects;

internal sealed class ProjectCopyRecoveryException(string journal):IOException("Не удалось автоматически восстановить перенос.")
{internal string JournalPath{get;}=journal;}

internal sealed record CopyJournalEntry(string Path,string? BeforeHash,string? DesiredHash,string Blob);
internal sealed record CopyDraftJournal(string Path,string Blob);
internal sealed record CopyJournal(int Version,string ProjectId,string Repository,string Configuration,CopyJournalEntry[] Files,CopyDraftJournal[] Drafts);
internal sealed record CopyJournalBytes(byte[]? Before,byte[]? Desired);

internal sealed class ProjectCopyTransaction(string? storageRoot=null,Action<int>? afterPublish=null)
{
    private string Root=>storageRoot??UserStorage.Root;
    internal Task<ProjectCopyResult> CommitAsync(ProjectCopyPlan plan,CancellationToken ct)=>Task.Run(()=>CommitCore(plan,ct),CancellationToken.None);
    internal Task<bool> RecoverAsync(ProjectIdentity target,CancellationToken ct)=>Task.Run(()=>
    {
        var root=Path.Combine(Root,"service","project-copy",target.Id);
        if(!Directory.Exists(root))return true;
        StorageMigration.RequirePhysicalPath(root);
        // Ordinary project navigation must remain available while a build or store writer is active.
        if(!Directory.EnumerateDirectories(root).Any(path=>File.Exists(Path.Combine(path,"pending.bin"))))return true;
        return WithLocks(target,()=>RecoverCore(target,ct));
    },CancellationToken.None);
    private T WithLocks<T>(ProjectIdentity target,Func<T> action)
    {
        StorageMigration.RequirePhysicalPath(Root);Directory.CreateDirectory(Root);
        var identities=new[]{"v8-ci-copy-"+target.Id,"v8-ci-servers-"+ProjectCopy.Hash(Path.GetFullPath(Path.Combine(Root,"servers.json")).ToUpperInvariant())};
        var locks=new List<Mutex>();
        try
        {
            foreach(var name in identities)
            {
                var mutex=new Mutex(false,name);var acquired=false;
                try{try{acquired=mutex.WaitOne(TimeSpan.FromSeconds(10));}catch(AbandonedMutexException){acquired=true;}
                    if(!acquired)throw new IOException("Настройки заняты другим окном GUI.");locks.Add(mutex);}
                finally{if(!acquired)mutex.Dispose();}
            }
            using var imageLock=new FileStream(Path.Combine(Root,"local-images.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            using var registry=new OperationRegistry(Path.Combine(Root,"service","operations"));
            if(registry.Diagnostic is not null||registry.Active.Any(record=>record.Project.Id==target.Id))throw new IOException("Дождитесь завершения операции назначения.");
            return action();
        }
        finally{for(var i=locks.Count-1;i>=0;i--){locks[i].ReleaseMutex();locks[i].Dispose();}}
    }
    private ProjectCopyResult CommitCore(ProjectCopyPlan plan,CancellationToken ct)
    {
        string? pending=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var directory=Path.Combine(Root,"service","project-copy",plan.Request.Target.Id,Guid.NewGuid().ToString("N"));
            StorageMigration.PrivateDirectory(directory);
            var reportPath=Path.Combine(plan.Request.Target.RepositoryPath,"v8-ci-transfer-report.md");
            var report=new ProjectCopyFile(null,reportPath,File.Exists(reportPath)?File.ReadAllBytes(reportPath):null,Encoding.UTF8.GetBytes(ProjectCopyReport.Render(plan,directory)));
            var participants=plan.Files.Append(report).ToArray();
            var entries=new List<CopyJournalEntry>();
            foreach(var file in participants)
            {
                ValidateTarget(file.TargetPath,plan.Request.Target.RepositoryPath,plan.Request.TargetConfigurationPath);
                var blob=entries.Count.ToString("D6")+".bin";
                WriteProtected(Path.Combine(directory,blob),JsonSerializer.SerializeToUtf8Bytes(new CopyJournalBytes(file.Before,file.Desired)));
                entries.Add(new(file.TargetPath,BytesHash(file.Before),BytesHash(file.Desired),blob));
            }
            for(var i=0;i<plan.Request.UnsavedDrafts.Count;i++)
                WriteProtected(Path.Combine(directory,"draft-"+i.ToString("D6")+".bin"),plan.Request.UnsavedDrafts[i].Bytes);
            var journal=new CopyJournal(1,plan.Request.Target.Id,plan.Request.Target.RepositoryPath,plan.Request.TargetConfigurationPath,entries.ToArray(),
                plan.Request.UnsavedDrafts.Select((draft,i)=>new CopyDraftJournal(draft.Path,"draft-"+i.ToString("D6")+".bin")).ToArray());
            return WithLocks(plan.Request.Target,()=>
            {
                if(!RecoverCore(plan.Request.Target,ct))throw new IOException("Сначала завершите восстановление переноса.");
                ct.ThrowIfCancellationRequested();
                foreach(var (path,hash) in plan.SourceHashes)if(CurrentHash(path)!=hash)throw new IOException("Исходные настройки изменились.");
                foreach(var file in participants)if(CurrentHash(file.TargetPath)!=BytesHash(file.Before))throw new IOException("Настройки назначения изменились.");
                foreach(var path in plan.Directories)
                {
                    ValidateTarget(path,plan.Request.Target.RepositoryPath,plan.Request.TargetConfigurationPath);
                    StorageMigration.PrivateDirectory(path);
                }
                pending=Path.Combine(directory,"pending.bin");WriteProtected(pending,JsonSerializer.SerializeToUtf8Bytes(journal));
                // No awaits while thread-affine Mutexes are owned. Each exact prepared blob is published once.
                for(var i=0;i<entries.Count;i++)
                {
                    ct.ThrowIfCancellationRequested();var entry=entries[i];
                    if(CurrentHash(entry.Path)!=entry.BeforeHash)throw new IOException("Файл назначения изменился во время записи.");
                    if(participants[i].Desired is { } desired)StorageMigration.WriteAtomic(entry.Path,desired);
                    else if(File.Exists(entry.Path))File.Delete(entry.Path);
                    afterPublish?.Invoke(i);
                }
                foreach(var entry in entries)if(CurrentHash(entry.Path)!=entry.DesiredHash)throw new IOException("Проверка сохранённой копии не пройдена.");
                ct.ThrowIfCancellationRequested();
                File.Move(pending,Path.Combine(directory,"completed.bin"));pending=null;
                if(plan.Request.UnsavedDrafts.Count==0)
                {
                    var journalRoot=Path.GetFullPath(Path.Combine(Root,"service","project-copy",plan.Request.Target.Id));
                    if(!ProjectCopy.Inside(journalRoot,Path.GetFullPath(directory)))throw new IOException("Некорректный каталог журнала.");
                    try{StorageMigration.RequirePhysicalPath(directory);Directory.Delete(directory,true);}
                    catch(Exception cleanup)when(cleanup is IOException or UnauthorizedAccessException){ /* A completed journal never blocks a saved copy. */ }
                }
                return new ProjectCopyResult(true,reportPath,plan.Issues);
            });
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or OperationCanceledException or CryptographicException)
        {
            // Reacquire the same global store locks before rollback; never revert someone else's later changes.
            if(pending is not null)
            {
                try{WithLocks(plan.Request.Target,()=>{Rollback(pending);return true;});}
                catch(Exception recovery)when(recovery is IOException or UnauthorizedAccessException or CryptographicException){ }
            }
            return new(false,null,[new("copy-failed",null,null,"Копирование не завершено. Исходные данные сохранены; проверьте доступ и журнал service/project-copy.")]);
        }
    }
    private bool RecoverCore(ProjectIdentity target,CancellationToken ct)
    {
        var directory=Path.Combine(Root,"service","project-copy",target.Id);
        if(!Directory.Exists(directory))return true;
        StorageMigration.RequirePhysicalPath(directory);
        foreach(var operation in Directory.EnumerateDirectories(directory))
        {
            ct.ThrowIfCancellationRequested();StorageMigration.RequirePhysicalPath(operation);
            var pending=Path.Combine(operation,"pending.bin");if(File.Exists(pending))Rollback(pending);
        }
        return true;
    }
    private void Rollback(string pending)
    {
        var journal=JsonSerializer.Deserialize<CopyJournal>(ReadProtected(pending))??throw new IOException("Не удалось прочитать журнал переноса.");
        if(journal.Version!=1)throw new IOException("Неизвестный журнал переноса.");
        var directory=Path.GetDirectoryName(pending)!;
        var prepared=new List<(CopyJournalEntry Entry,CopyJournalBytes Bytes)>();
        foreach(var entry in journal.Files)
        {
            ValidateTarget(entry.Path,journal.Repository,journal.Configuration);
            if(Path.GetFileName(entry.Blob)!=entry.Blob)throw new IOException("Повреждён путь журнала переноса.");
            var bytes=JsonSerializer.Deserialize<CopyJournalBytes>(ReadProtected(Path.Combine(directory,entry.Blob)))??throw new IOException("Повреждена резервная копия.");
            if(BytesHash(bytes.Before)!=entry.BeforeHash||BytesHash(bytes.Desired)!=entry.DesiredHash)throw new IOException("Повреждена резервная копия.");
            var current=CurrentHash(entry.Path);if(current!=entry.BeforeHash&&current!=entry.DesiredHash)throw new ProjectCopyRecoveryException(directory);
            prepared.Add((entry,bytes));
        }
        foreach(var (entry,bytes) in prepared.AsEnumerable().Reverse())
        {
            var current=CurrentHash(entry.Path);
            if(current==entry.BeforeHash)continue;
            if(current!=entry.DesiredHash)throw new ProjectCopyRecoveryException(directory);
            if(bytes.Before is null)File.Delete(entry.Path);else StorageMigration.WriteAtomic(entry.Path,bytes.Before);
        }
        File.Move(pending,Path.Combine(directory,"rolled-back.bin"));
    }
    private void ValidateTarget(string path,string repository,string configuration)
    {
        if(!ProjectCopy.Inside(repository,path)&&!ProjectCopy.Inside(Root,path)&&!Path.GetFullPath(path).Equals(Path.GetFullPath(configuration),StringComparison.OrdinalIgnoreCase))
            throw new IOException("Назначение выходит за каталоги настроек.");
        StorageMigration.RequirePhysicalPath(path);
    }
    private static string? BytesHash(byte[]? bytes)=>bytes is null?null:ProjectCopy.Hash(bytes);
    private static string? CurrentHash(string path)
    {StorageMigration.RequirePhysicalPath(path);return File.Exists(path)?StorageMigration.FileHash(path):null;}
    private static void WriteProtected(string path,byte[] bytes)
    {
        var owned=bytes.ToArray();
        try{StorageMigration.WriteAtomic(path,ProtectedData.Protect(owned,null,DataProtectionScope.CurrentUser));}
        finally{CryptographicOperations.ZeroMemory(owned);}
    }
    private static byte[] ReadProtected(string path)
    {StorageMigration.RequirePhysicalPath(path);return ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);}
}
