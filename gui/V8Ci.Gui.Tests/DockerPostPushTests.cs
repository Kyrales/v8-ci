using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class DockerPostPushTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("declined")]
    [InlineData("disabled")]
    [InlineData("changed")]
    [InlineData("unauthorized")]
    [InlineData("quota")]
    public async Task PushAndServerUpdateHaveDistinctOutcomes(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-post-push-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  server:\n    executor: {type: docker, image: '${V8_CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            var marker = Path.Combine(root, "updated.txt");
            await File.WriteAllTextAsync(Path.Combine(root, "update.ps1"), "param($Image, $ImageId, $Marker)\n[IO.File]::WriteAllText($Marker,$Image + ' ' + $ImageId)\nexit " + (scenario == "failure" ? "7" : "0"));
            var config = new JsonObject { ["version"] = 1, ["dockerContext"] = "desktop-linux", ["imageReference"] = "registry.example/project:next", ["postPush"] = new JsonObject { ["enabled"] = scenario != "disabled", ["scriptPath"] = scenario == "missing" ? "missing.ps1" : "update.ps1", ["arguments"] = new JsonArray("-Image", "{image}", "-ImageId", "{imageId}", "-Marker", marker) } };
            documents.SetDraft(settings.Document.Path, config.ToJsonString());
            var id = "sha256:" + new string('a', 64); var state = Path.Combine(root,"state.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new {context="desktop-linux",endpoint="npipe:////./pipe/dockerDesktopLinuxEngine",imageId=id,
                pushExit = scenario is "unauthorized" or "quota" ? 1 : 0, pushError = scenario switch { "unauthorized" => "unauthorized: authentication required", "quota" => "error from registry: Превышены лимиты занимаемого места", _ => "" },
                images=new[]{new{reference="registry.example/project:next",id,size=123L}}}));
            using var registry = new OperationRegistry(Path.Combine(root,"operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe"),probeEnvironment:new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state});
            model.ResolveBeforeOperation = _ => Task.FromResult(true);
            model.ConfirmPostPush = async _ =>
            {
                if (scenario == "changed") await File.AppendAllTextAsync(Path.Combine(root, "update.ps1"), "\n# changed");
                return scenario != "declined";
            };
            Assert.Equal(scenario is "success" or "disabled", await model.PushAsync(CancellationToken.None));
            if (scenario is "missing" or "declined") Assert.Empty(registry.Records);
            else if (scenario == "disabled") { Assert.Single(registry.Records); Assert.Equal("Образ отправлен в registry", model.Status); }
            else if (scenario == "changed") { Assert.Single(registry.Records); Assert.False(File.Exists(marker)); Assert.Contains("не выполнено", model.Status); }
            else if (scenario is "unauthorized" or "quota")
            {
                Assert.Equal(OperationState.Failed, Assert.Single(registry.Records).State);
                Assert.False(File.Exists(marker));
                Assert.Equal("Образ не отправлен", model.Status);
                Assert.True(model.InputsEditable);
                Assert.True(model.CanPush);
                Assert.False(model.IsBusy);
                Assert.Contains(scenario == "quota" ? "места" : "docker login", model.Error);
            }
            else
            {
                Assert.Equal(2, registry.Records.Count);
                Assert.Equal("registry.example/project:next " + id, await File.ReadAllTextAsync(marker));
                Assert.Contains(scenario == "success" ? "сервер обновлён" : "неизвестен", model.Status);
                if (scenario == "failure")
                {
                    Assert.Equal(OperationState.Unknown, registry.Records.Single(record => record.Kind == OperationKind.DockerUpdate).State);
                    Assert.False(registry.CanUseProject(documents.Project));
                }
            }
        }
        finally { Directory.Delete(root,true); }
    }
}
