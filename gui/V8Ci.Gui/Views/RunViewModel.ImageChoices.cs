using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;
public sealed partial class RunViewModel
{
    private LocalImageBinding? oneRunImage;
    internal bool IsCurrentRunImage(ServerImage image)
    {
        var saved=(oneRunImage??localImages?.FindWorkingImage(LocalProjectKey.From(documents)))?.Image;
        return saved is not null ? saved.Reference==image.Reference&&saved.Id==image.Id : image.Reference==RunImageReference;
    }
    private OperationSnapshot ImageOwner(string executable)=>new(Guid.NewGuid(),documents.Project,OperationKind.DockerBuild,
        executable,[],documents.Project.RepositoryPath,inheritedEnvironment(),documents.Documents.Select(file=>file.Path).ToArray(),[],
        documents.Documents.ToDictionary(file=>file.Path,file=>file.OriginalHash,StringComparer.OrdinalIgnoreCase));
    internal async Task<IReadOnlyList<ServerImage>> ReadImageChoicesAsync(CancellationToken ct)
    {
        if(!InputsEditable||!IsDocker||localImages is null||operations is null)return [];
        var original=documents;
        var key=LocalProjectKey.From(original);
        await localImages.InitializeAsync(key,original,ct);
        var executable=DockerRuntime.LocateExecutable(inheritedEnvironment());var owner=ImageOwner(executable);
        var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,ct);
        var images=await new LocalImageCatalog(executable,operations,localImages).ListAsync(owner,desktop,ct);
        ct.ThrowIfCancellationRequested();
        if(documents!=original||!InputsEditable)return [];
        return images.Where(image=>ProjectImages.Matches(image,original.Project.Name,new[]{RunImageReference})).ToArray();
    }
    internal async Task SelectRunImageAsync(ServerImage image,CancellationToken ct)
    {
        if(!InputsEditable||localImages is null||operations is null)throw new IOException("Выбор образа сейчас недоступен.");
        var original=documents;var key=LocalProjectKey.From(original);
        var executable=DockerRuntime.LocateExecutable(inheritedEnvironment());var owner=ImageOwner(executable);
        busy=true;AvailabilityChanged();
        try
        {
            Status="Проверка совместимости образа…";
            var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,ct);
            if(documents!=original)throw new IOException("Проект изменился.");
            var selected=await new DockerClient(executable,owner).InspectAsync(desktop.Identity.Context,image.Reference,ct);
            if(selected.Id!=image.Id)throw new IOException("Образ изменился. Обновите список.");
            await ImageCompatibility.CheckLocalAsync(executable,owner,desktop.Identity.Context,image.Id,ImageCompatibility.RequiresEdt(original),ct);
            var checkedImage=await new DockerClient(executable,owner).InspectAsync(desktop.Identity.Context,image.Reference,ct);
            ct.ThrowIfCancellationRequested();
            if(documents!=original||checkedImage!=selected)throw new IOException("Проект или образ изменился.");
            oneRunImage=new(null,selected,desktop.EngineId);
            ImageSelectionChanged();Status="Образ проверен и выбран для следующего запуска.";
        }
        finally{busy=false;AvailabilityChanged();}
    }
}
