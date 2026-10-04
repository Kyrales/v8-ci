using System.IO;
using System.Text;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentTests
{
    [Theory]
    [InlineData("PASSWORD=\"unterminated-secret\n")]
    [InlineData("PASSWORD='value-secret' extra-secret\n")]
    [InlineData("PASSWORD=\"bad\\q-secret\"\n")]
    [InlineData("PASSWORD=value-secret\npassword=other-secret\n")]
    public async Task MalformedOrDuplicateWindowsNamesCannotProduceSnapshot(string input)
    {
        var document = EnvDocument.Parse(input);
        Assert.False(document.IsValid);
        Assert.DoesNotContain("secret", string.Join("\n", document.Diagnostics));
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnvironmentSnapshot.CreateAsync("project", document, new Dictionary<string, string>()));
        Assert.Equal(input, document.Text);
    }

    [Fact]
    public async Task SelectedNamesOverrideWindowsCaseVariantsAndSnapshotStaysFrozen()
    {
        var document = EnvDocument.Parse("NAME=selected\n");
        var inherited = new Dictionary<string, string> { ["name"] = "inherited" };
        var snapshot = await EnvironmentSnapshot.CreateAsync("project", document, inherited);
        document.Set("NAME", EnvValueKind.Value, "later");
        Assert.Single(snapshot);
        Assert.Equal("selected", snapshot["name"]);
        Assert.Equal("inherited", inherited["name"]);
    }

    [Fact]
    public void EnvIsDataNotShell()
    {
        var document = EnvDocument.Parse("# keep\r\nLITERAL=$(touch nope)\r\nUNICODE='Привет $ ` # = мир' # note\r\nDOUBLE=\"a=b#c $ `\"\r\nEMPTY=\r\n");
        Assert.Empty(document.Diagnostics);
        Assert.Equal("$(touch nope)", document["LITERAL"]);
        Assert.Equal("Привет $ ` # = мир", document["UNICODE"]);
        Assert.Equal("a=b#c $ `", document["DOUBLE"]);
        document.Set("UNICODE", EnvValueKind.Value, "изменено #=$`");
        Assert.Contains("# keep\r\n", document.Text);
        Assert.Contains(" # note\r\n", document.Text);
        Assert.Equal("изменено #=$`", EnvDocument.Parse(document.Text)["UNICODE"]);
        Assert.Equal("", document["EMPTY"]);
    }

    [Fact]
    public void DuplicateKeyRejectedWithoutValue()
    {
        var document = EnvDocument.Parse("TOKEN=canary-secret\nTOKEN=other-secret\nsource private-secret\n");
        Assert.False(document.IsValid);
        Assert.Contains(document.Diagnostics, d => d.Line == 2);
        Assert.DoesNotContain("canary-secret", string.Join("\n", document.Diagnostics));
        Assert.DoesNotContain("other-secret", document.ToString());
        Assert.Contains("source private-secret", document.Text);
    }

    [Fact]
    public async Task UnsetEmptyAndSecretDifferAndSelectedSourceOverridesInherited()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-test-" + Guid.NewGuid());
        try
        {
            var store = new SecretStore(root);
            await store.SetAsync("project", "PASSWORD", "protected-canary");
            var document = EnvDocument.Parse("VALUE=selected\nEMPTY=\n");
            document.Set("UNSET", EnvValueKind.Unset, null);
            document.Set("PASSWORD", EnvValueKind.SecretReference, "PASSWORD");
            var inherited = new Dictionary<string, string> { ["VALUE"] = "inherited", ["UNSET"] = "retained", ["OTHER"] = "kept", ["EMPTY"] = "old" };
            var snapshot = await EnvironmentSnapshot.CreateAsync("project", document, inherited, store);
            Assert.Equal("selected", snapshot["VALUE"]);
            Assert.Equal("retained", snapshot["UNSET"]);
            Assert.Equal("", snapshot["EMPTY"]);
            Assert.Equal("protected-canary", snapshot["PASSWORD"]);
            Assert.Equal("protected-canary", await new SecretStore(root).GetAsync("project", "password"));
            Assert.Equal("inherited", inherited["VALUE"]);
            Assert.DoesNotContain("protected-canary", document.ExportMetadata());
            Assert.DoesNotContain("protected-canary", document.Text);
            Assert.DoesNotContain("protected-canary", Encoding.UTF8.GetString(File.ReadAllBytes(Directory.GetFiles(root, "*.bin", SearchOption.AllDirectories).Single())));
            await store.SetAsync("project", "PASSWORD", "");
            Assert.Equal("", await store.GetAsync("project", "PASSWORD"));
            Assert.Null(await store.GetAsync("other-project", "PASSWORD"));
            await store.SetAsync("project", "PASSWORD", null);
            Assert.Null(await store.GetAsync("project", "PASSWORD"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
