using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentCredentialTests
{
    [Fact]
    public async Task InheritedCredentialEditCreatesOnlySelectedProfileOverride()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-inherited-credentials-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ninfobase:\n  type: file\n  seed: seed.dt\n  password: '${BASE_PASSWORD}'\n  custom: retained\nprofiles: {first: {}, second: {}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None);
            workspace.Set("BASE_PASSWORD", EnvValueKind.SecretReference, "base-canary");
            var model = new EnvironmentEditorViewModel(workspace, documents) { SelectedProfile = "first" };
            var password = Assert.Single(model.Credentials, binding => binding.Purpose == "Пароль 1С");
            Assert.NotEqual("BASE_PASSWORD", password.Variable);
            model.Set(password.Variable, EnvValueKind.SecretReference, "first-canary");
            var form = new ConfigurationForm(documents, config, "orchestrator");
            Assert.Equal("${BASE_PASSWORD}", form.ReadValue(["infobase", "password"])!.GetValue<string>());
            Assert.Equal("${" + password.Variable + "}", form.ReadValue(["profiles", "first", "infobase", "password"])!.GetValue<string>());
            Assert.Equal("seed.dt", form.ReadValue(["profiles", "first", "infobase", "seed"])!.GetValue<string>());
            Assert.Equal("retained", form.ReadValue(["profiles", "first", "infobase", "custom"])!.GetValue<string>());
            Assert.Null(form.ReadValue(["profiles", "second", "infobase"]));
            Assert.Equal("base-canary", workspace.ReadValue("BASE_PASSWORD"));
            model.SelectedProfile = "second";
            var second = Assert.Single(model.Credentials, binding => binding.Purpose == "Пароль 1С");
            model.LinkCredential(second, "SECOND_PASSWORD");
            Assert.Equal("${SECOND_PASSWORD}", form.ReadValue(["profiles", "second", "infobase", "password"])!.GetValue<string>());
            Assert.Equal("${" + password.Variable + "}", form.ReadValue(["profiles", "first", "infobase", "password"])!.GetValue<string>());
            Assert.Equal("${BASE_PASSWORD}", form.ReadValue(["infobase", "password"])!.GetValue<string>());
            Assert.True(documents.Get(config).NeedsDiffApproval);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SelectedProfileCredentialsLinkExplicitlyWithoutMigratingLiteral()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-credentials-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_profile: server\ninfobase: {type: file, password: '${BASE_PASSWORD}'}\nprofiles:\n  server:\n    infobase:\n      type: server\n      password: literal-canary\n      dbms: {user: '${DB_USER}', password: '${DB_PASSWORD}'}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None);
            var model = new EnvironmentEditorViewModel(workspace, documents);
            Assert.Equal("server", model.SelectedProfile);
            var password = Assert.Single(model.Credentials, field => field.Purpose == "Пароль 1С");
            Assert.True(password.HasLiteral);
            Assert.Null(workspace.ReadValue(password.Variable));
            Assert.False(documents.IsDirty);
            Assert.Contains(model.Rows, row => row.Name == "DB_USER" && row.Purpose == "Пользователь СУБД");
            var user = Assert.Single(model.Credentials, field => field.Purpose == "Пользователь 1С");
            model.Set(user.Variable, EnvValueKind.Value, "ci-user");
            Assert.Equal("${" + user.Variable + "}", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["profiles", "server", "infobase", "user"])!.GetValue<string>());
            password = Assert.Single(model.Credentials, field => field.Purpose == "Пароль 1С");
            model.LinkCredential(password, "CI_PASSWORD");
            Assert.Equal("${CI_PASSWORD}", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["profiles", "server", "infobase", "password"])!.GetValue<string>());
            Assert.Equal("${BASE_PASSWORD}", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["infobase", "password"])!.GetValue<string>());
            model.SelectedProfile = "";
            Assert.Equal("BASE_PASSWORD", Assert.Single(model.Credentials, field => field.Purpose == "Пароль 1С").Variable);
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class ProjectFieldBindingTests
{
    [Fact]
    public async Task BoundFieldsUpdateEnvironmentAndDetachOnlySelectedProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-binding-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ninfobase: {type: server, server: '${Server1C}'}\nprofiles: {server: {}, server-single: {}}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            await File.WriteAllTextAsync(Path.Combine(root, ".env"), "Server1C=srv-1\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var workspace = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None);
            var binding = new ProjectFieldBinding(documents, workspace);
            Assert.Equal("srv-1", binding.Read("server", "server").Value);
            Assert.Contains("server-single", binding.AffectedProfiles("Server1C"));
            binding.Edit("server", "server", "srv-2");
            binding.Bind("server", "server", null);
            binding.Edit("server", "server", "srv-3");
            Assert.Equal("srv-2", binding.Read("server-single", "server").Value);
            Assert.Equal("srv-3", binding.Read("server", "server").Value);
            Assert.Equal("srv-2", workspace.ReadValue("Server1C"));
            var impact = Assert.Single(workspace.AffectedProfileChanges);
            Assert.Contains("server-single", impact);
            Assert.DoesNotContain("srv-2", impact);
            binding.Bind("server", "server", "CI_ONLY");
            Assert.False(binding.Read("server", "server").IsDefined);
            Assert.Throws<InvalidOperationException>(() => binding.Bind("server", "server", null));
            binding.Edit("server", "password", "password-canary");
            var password = binding.Read("server", "password");
            Assert.True(password.IsSecret);
            Assert.Equal("password-canary", workspace.ReadValue(password.Variable!));
            Assert.DoesNotContain("password-canary", documents.Get(config).Draft);
            Assert.Throws<InvalidOperationException>(() => binding.Bind("server", "password", null));
        }
        finally { Directory.Delete(root, true); }
    }
}
