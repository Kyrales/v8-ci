using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

[Trait("Category", "Packaging")]
public sealed class SyntaxWorkflowAcceptanceTests
{
    [Fact]
    public async Task FormEditsProduceSequentialAndParallelGraphsThroughRealCli()
    {
        var output = Environment.GetEnvironmentVariable("V8CI_GUI_PUBLISH_DIR");
        Assert.False(string.IsNullOrWhiteSpace(output), "Set V8CI_GUI_PUBLISH_DIR to the candidate release directory.");
        var cli = Path.Combine(output!, "v8-ci.exe");
        Assert.True(File.Exists(cli));
        var root = Directory.CreateTempSubdirectory("v8-ci-syntax-workflow-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(Path.Combine(root, "seed.1CD"), "isolated-fixture");
            await File.WriteAllTextAsync(Path.Combine(root, "known.txt"), "known diagnostic\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: build/runner\n");
            await File.WriteAllTextAsync(config, "version: 2\ninfobase: { type: file, seed: seed.1CD }\npipelines:\n  ci: [v8.prepare, v8.test.yaxunit, v8.test.va, v8.cleanup]\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var form = new ConfigurationForm(documents, config, "orchestrator");
            form.Append(["pipelines", "ci"], JsonValue.Create("v8.syntax"));
            form.Move(["pipelines", "ci"], 4, 1);
            form.SetValue(["syntax", "exception_file"], JsonValue.Create("known.txt"));
            form.SetValue(["scheduling", "max_parallel"], JsonValue.Create(4));
            foreach (var (index, dependency) in new[] { (1, "v8.prepare"), (2, "v8.prepare"), (3, "v8.test.yaxunit") })
            {
                var keys = new[] { "pipelines", "ci", index.ToString() };
                PipelineEditor.Expand(form, keys);
                form.SetValue([.. keys, "needs"], new JsonArray(dependency));
            }
            foreach (var sequential in new[] { true, false })
            {
                if (!sequential) form.SetValue(["pipelines", "ci", "3", "needs"], new JsonArray("v8.prepare"));
                Assert.Empty(FieldValidation.Validate(documents));
                documents.ApproveRewrite(config, documents.Get(config).DraftHash);
                var saved = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
                Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
                using var process = new Process { StartInfo = new ProcessStartInfo(cli) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
                foreach (var argument in new[] { "--config", config, "plan", "ci" }) process.StartInfo.ArgumentList.Add(argument);
                process.Start();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(process.ExitCode == 0, await stderr);
                var graph = PipelineGraphLayout.Build(CliPlan.Parse(await stdout), false);
                var syntax = graph.Nodes.Single(node => node.Id == "v8.syntax");
                var yaxunit = graph.Nodes.Single(node => node.Id == "v8.test.yaxunit");
                var va = graph.Nodes.Single(node => node.Id == "v8.test.va");
                Assert.Equal(syntax.Layer, yaxunit.Layer);
                Assert.Equal(yaxunit.Layer + (sequential ? 1 : 0), va.Layer);
                Assert.Equal("known.txt", form.ReadValue(["syntax", "exception_file"])!.GetValue<string>());
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
