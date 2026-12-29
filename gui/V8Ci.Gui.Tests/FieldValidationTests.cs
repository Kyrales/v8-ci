using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class FieldValidationTests
{
    [Theory]
    [InlineData("", "phase")]
    [InlineData("phase: unknown", "phase")]
    [InlineData("phase: result, name: \"Bad\\tName\"", "name")]
    [InlineData("phase: result, success_of: [other]", "success_of")]
    [InlineData("phase: result, success_of: [unit, unit]", "success_of")]
    [InlineData("phase: result, else: [build]", "else")]
    public async Task InvalidGatewayFieldsBlockSave(string fields, string field)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-fields-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string original = "version: 2\ninfobase: {type: file}\npipelines: {ci: [v8.prepare]}\n";
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var extra = fields.Length == 0 ? "" : ", " + fields;
            documents.SetDraft(path, "version: 2\ninfobase: {type: file}\npipelines:\n  ci:\n    steps:\n" +
                "      - {id: unit, step: v8.prepare}\n" +
                "      - {id: gate, step: gateway, needs: [unit], then: [build]" + extra + "}\n" +
                "      - {id: build, step: v8.make.cf}\n");
            Assert.Contains(FieldValidation.ValidateDetailed(documents), issue => issue.Pointer == "/pipelines/ci/steps/1/" + field);
            Assert.False((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(
                documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OptionalNullsAndSerdeDefaultsRemainValid()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-optional-fields-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nproject: null\ndefault_profile: null\nexecutor: null\ninfobase: {type: file, seed: null, user: null, password: null}\nprofiles: {ci: {executor: null, infobase: null}}\nprepare: {migration: {close_epf: null}, after: [{command: tool, cwd: null, timeout: null}]}\npipelines: {ci: [{step: exec, command: tool, args: null, cwd: null, env: null, timeout: null}]}\nreport: {publish: {allure: null}}\nrelease: {publish: {gitflic: null}}\nnotify: {send: {telegram: null}}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Empty(FieldValidation.ValidateDetailed(documents));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("version: 2\n", "/pipelines")]
    [InlineData("version: 2\npipelines: {ci: [{}]}\n", "/pipelines/ci/0/step")]
    [InlineData("version: 2\npipelines: {}\nexecutor: {type: docker}\n", "/executor/image")]
    [InlineData("version: 2\npipelines: {}\nexecutor: {}\n", "/executor/type")]
    [InlineData("version: 2\npipelines: {}\ninfobase: {type: server}\n", "/infobase/dbms")]
    [InlineData("version: 2\npipelines: {}\ncleanup: {enabled: null}\n", "/cleanup/enabled")]
    [InlineData("version: 2\npipelines: {}\nprofiles: null\n", "/profiles")]
    [InlineData("version: 2\npipelines: {}\nprepare: {after: [{}]}\n", "/prepare/after/0/command")]
    [InlineData("version: 2\npipelines: {}\nnotify: {send: {telegram: {}}}\n", "/notify/send/telegram/token")]
    [InlineData("version: 2\npipelines: {}\nrelease: {publish: {gitlab: {}}}\n", "/release/publish/gitlab/token")]
    public async Task MissingRequiredAndForbiddenNullFieldsAreDiagnosed(string yaml, string pointer)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-required-fields-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); await File.WriteAllTextAsync(config, yaml);
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Contains(FieldValidation.ValidateDetailed(documents), issue => issue.DocumentPath == config && issue.Pointer == pointer);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("step: exec\n      command: tool\n      retry: 0", "/retry")]
    [InlineData("step: exec\n      command: tool\n      retry: null", "/retry")]
    [InlineData("step: exec", "/command")]
    [InlineData("step: v8.prepare\n      command: null", "/command")]
    [InlineData("step: v8.prepare\n      args: []", "/args")]
    public async Task StepFieldPresenceMatchesCliRules(string step, string suffix)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-step-rules-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines:\n  ci:\n    - " + step + "\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Contains(FieldValidation.ValidateDetailed(documents), issue => issue.Pointer == "/pipelines/ci/0" + suffix);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FieldLocationsKeepNamedKeysUnambiguous()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-field-location-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\npipelines:\n  'ci.a/b~c':\n    - step: v8.make.cf\n      timeout: bad\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Contains(FieldValidation.ValidateDetailed(documents), issue =>
                issue.DocumentPath == config && issue.Pointer == "/pipelines/ci.a~1b~0c/0/timeout");
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("- item\n")]
    [InlineData("? [complex, key]\n: value\n")]
    [InlineData("version: 2\nnode: &node\n  child: *node\n")]
    public async Task UnsupportedYamlStructureProducesDiagnostic(string text)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-validation-structure-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), text);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.NotEmpty(FieldValidation.Validate(documents));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LiteralSecretDiagnosticDoesNotContainItsValue()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-validation-secret-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ninfobase:\n  type: file\n  password: literal-secret-canary\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var errors = FieldValidation.Validate(documents);
            Assert.Contains(errors, error => error.Contains("password"));
            Assert.DoesNotContain("literal-secret-canary", string.Join("\n", errors));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RunnerSchemaChecksRangeWithoutLeakingInput()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-schema-validation-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nproject: v8project.yaml\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\nmcp:\n  port: 70000\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var errors = FieldValidation.Validate(documents);
            Assert.NotEmpty(errors);
            Assert.DoesNotContain("70000", string.Join("\n", errors));
            documents.SetDraft(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            Assert.Empty(FieldValidation.Validate(documents));
            documents.SetDraft(Path.Combine(root, "v8project.yaml"), "workPath: work\nmcp:\n  unknown: true\n");
            var unknownField = FieldValidation.Validate(documents);
            Assert.Contains(unknownField, error => error.Contains("поле не предусмотрено"));
            Assert.DoesNotContain(unknownField, error => error.Contains("JSON"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OrchestratorChecksDurationAndRetryWithoutPrintingSecrets()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-field-validation-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprepare:\n  migration:\n    timeout: timeout-secret-canary\npipelines:\n  ci:\n    - step: v8.make.cf\n      retry: 2\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var errors = FieldValidation.Validate(documents);
            Assert.Contains(errors, e => e.Contains("timeout"));
            Assert.Contains(errors, e => e.Contains("retry"));
            Assert.DoesNotContain("timeout-secret-canary", string.Join("\n", errors));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RelativePathsUseDocumentOwner()
    {
        var document = Path.Combine(Path.GetTempPath(), "external", "runner", "v8project.yaml");
        Assert.Equal(Path.Combine(Path.GetTempPath(), "external", "runner", "src"), FieldValidation.ResolvePath(document, "src"));
    }
    [Theory]
    [InlineData("[{step: v8.test.va, tag: sales}, v8.make.cf, {step: v8.test.va, tag: stock}]", "/pipelines/ci/2")]
    [InlineData("[{step: v8.test.yaxunit, tag: sales}]", "/pipelines/ci/0/tag")]
    [InlineData("[{step: exec, command: tool, untag: sales}]", "/pipelines/ci/0/untag")]
    [InlineData("[{step: v8.test.va, tag: null}]", "/pipelines/ci/0/tag")]
    [InlineData("[{step: v8.test.va, tag: [sales]}]", "/pipelines/ci/0/tag")]
    [InlineData("[{step: v8.test.va, tag: 'sales,,stock'}]", "/pipelines/ci/0/tag")]
    [InlineData("[{step: v8.test.va, untag: 'tag one'}]", "/pipelines/ci/0/untag")]
    [InlineData("[{step: v8.test.va, typo_tag: sales}]", "/pipelines/ci/0/typo_tag")]
    public async Task VaGroupValidationMatchesCli(string steps, string pointer)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-va-validation-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: " + steps + "}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.Contains(FieldValidation.ValidateDetailed(documents), issue => issue.Pointer == pointer);
        }
        finally {Directory.Delete(root, true);}
    }

    [Fact]
    public async Task OverlappingVaTagsAndLegacyScalarStepsAreValid()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-va-valid-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines:\n  ci:\n    - v8.prepare\n    - {step: v8.test.va, tag: '@sales, stock', untag: sales}\n    - {step: v8.test.va, tag: sales}\n    - v8.test.va\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.DoesNotContain(FieldValidation.ValidateDetailed(documents), issue => issue.DocumentPath == Path.Combine(root, "v8ci.yaml"));
        }
        finally {Directory.Delete(root, true);}
    }

    [Theory]
    [InlineData("va1,,va2")]
    [InlineData("va1,VA1")]
    [InlineData("prepare_db,va2")]
    [InlineData("va1,yaxunit_db")]
    public async Task VaDatabaseCsvAllowsPositionsThatAreNotValidatedUntilPipelineSelection(string databases)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-va-databases-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, "version: 2\ninfobase:\n  type: server\n  databases:\n    prepare: prepare_db\n    yaxunit: yaxunit_db\n    va: \"" + databases + "\"\npipelines: {ci: [v8.test.va]}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Assert.DoesNotContain(FieldValidation.ValidateDetailed(documents), issue => issue.DocumentPath == path && issue.Pointer == "/infobase/databases/va");
        }
        finally { Directory.Delete(root, true); }
    }

}
