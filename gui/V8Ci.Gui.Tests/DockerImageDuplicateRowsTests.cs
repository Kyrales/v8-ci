using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DockerImageDuplicateRowsTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task DuplicateListRowsResolveTheActualTagInsteadOfFailing(bool staleFirst,bool sameId)
    {
        var root=Directory.CreateTempSubdirectory("docker-duplicate-rows-").FullName;
        try
        {
            const string reference="local/system:tag";
            var current="sha256:"+new string('a',64);var stale="sha256:"+new string('b',64);
            JsonObject Row(string id)=>new(){["reference"]=reference,["id"]=id,["size"]=id==current?4096L:2048L,["labels"]=new JsonObject()};
            var state=Path.Combine(root,"state.json");
            var duplicate=sameId?current:stale;
            await File.WriteAllTextAsync(state,new JsonObject
            {
                ["components"]=true,["context"]="desktop-linux",["endpoint"]="npipe:////./pipe/dockerDesktopLinuxEngine",
                ["targetReference"]=reference,["candidateId"]=current,["scenario"]="success",
                ["images"]=new JsonArray(Row(current)),
                ["imageStore"]=new JsonObject{[current]=Row(current),[stale]=Row(stale)},
                ["imageListRows"]=new JsonArray(Row(staleFirst?duplicate:current),Row(staleFirst?current:duplicate))
            }.ToJsonString());
            var executable=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
            var probe=new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state};
            var owner=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.Plan,executable,[],root,probe,[]);
            var client=new DockerClient(executable,owner,probe);
            var image=Assert.Single(await client.ListImagesAsync("desktop-linux",default));
            Assert.Equal(reference,image.Reference);Assert.Equal(current,image.Id);Assert.Equal(4096,image.SizeBytes);
            Assert.Equal(image,await client.FindTagAsync("desktop-linux",reference,default));
        }
        finally{Directory.Delete(root,true);}
    }
}
