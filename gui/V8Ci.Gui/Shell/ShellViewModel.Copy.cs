using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    public async Task<ProjectCopyResult> CopyProjectSettingsAsync(string sourceRepository,CancellationToken ct)
    {
        if(IsBusy||SelectedProject is null||Documents is null)return new(false,null,[]);
        IsBusy=true;Error=null;
        try
        {
            var target=SelectedProject;var config=Documents.ConfigurationPath;
            var drafts=Documents.Documents.Where(d=>d.IsDirty).Select(d=>new ProjectCopyDraftBackup(d.Path,d.EncodeDraft())).ToArray();
            var transaction=new ProjectCopyTransaction(projectCopyRoot);
            await transaction.RecoverAsync(target,ct);
            if(Documents.HasUnresolvedWrites)
            {
                // Preserve pending drafts before ordinary save recovery changes disk state.
                var backup=Path.Combine(projectCopyRoot??UserStorage.Root,"service","project-copy",target.Id,"prior-drafts-"+Guid.NewGuid().ToString("N"));
                StorageMigration.PrivateDirectory(backup);
                for(var i=0;i<drafts.Length;i++)StorageMigration.WriteAtomic(Path.Combine(backup,i+".bin"),
                    System.Security.Cryptography.ProtectedData.Protect(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(drafts[i]),null,System.Security.Cryptography.DataProtectionScope.CurrentUser));
                var restored=await saver.RestoreAsync(Documents,CurrentLockedPaths(),ct);
                if(!restored.Success)throw new IOException("Не удалось восстановить предыдущее сохранение.");
            }
            var request=new ProjectCopyRequest(sourceRepository,target,config,drafts);
            var plan=await new ProjectCopy(projectCopyRoot).PrepareAsync(request,ct);
            var result=await transaction.CommitAsync(plan,ct);
            if(!result.Success){Error="Не удалось сохранить копию. Исходные данные и резервные копии сохранены. Журнал: "+Path.Combine(projectCopyRoot??UserStorage.Root,"service","project-copy",target.Id);return result;}
            // Commit success remains success even for a copied schema that the editor cannot understand.
            try
            {
                var loaded=await DocumentSet.LoadAsync(target,config,CancellationToken.None);
                await ReplaceImportDocumentsAsync(loaded,CancellationToken.None);
                if(ConnectedServer is { } connected)
                {
                    var profile=new V8Ci.Gui.Servers.ServerProfileStore(projectCopyRoot).Load(plan.TargetKey).SingleOrDefault(item=>item.Id==connected.Id);
                    if(profile is not null)RefreshConnectedProfile(profile);
                }
                SelectedSection=1;
                Error=null;
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or YamlDotNet.Core.YamlException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
            {Error="Копия сохранена. Проверьте замечания в v8-ci-transfer-report.md.";}
            return result;
        }
        catch(ProjectCopyRecoveryException recovery)
        {Error="Не удалось восстановить перенос. Сохранён журнал: "+recovery.JournalPath;return new(false,null,[]);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException or OperationCanceledException)
        {
            Error="Копирование не завершено. Проверьте доступ к файлам. Журнал: "+Path.Combine(projectCopyRoot??UserStorage.Root,"service","project-copy",SelectedProject!.Id);
            return new(false,null,[]);
        }
        finally{IsBusy=false;}
    }
}
