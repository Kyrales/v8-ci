using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectRunEnvFileTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "")]
    public void ValidateCiEnvFilePath_MissingOrEmpty_ReturnsNull(bool present, string? value)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (present) env["CI_ENV_FILE"] = value!;
        Assert.Null(ServerDirectRun.ValidateCiEnvFilePath(env));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("relative.env")]
    [InlineData(@"C:\work\project.env")]
    [InlineData("   ")]
    [InlineData("/etc/ci/../secret.env")]
    public void ValidateCiEnvFilePath_RejectsRootRelativeWindowsAndWhitespace(string badPath)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = badPath };
        var error = Assert.Throws<IOException>(() => ServerDirectRun.ValidateCiEnvFilePath(env));
        Assert.Contains("CI_ENV_FILE", error.Message);
        Assert.Contains(badPath, error.Message);
    }

    [Fact]
    public void ValidateCiEnvFilePath_AcceptsValidAbsolutePosixPath()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
        Assert.Equal("/etc/v8-ci/project.env", ServerDirectRun.ValidateCiEnvFilePath(env));
    }

    [Fact]
    public void EnvFileParser_ParsesValidSyntaxWithoutShellExecution()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envPath = Path.Combine(directory.FullName, "project.env");
            var content = "\ufeff# header comment\r\n" +
                          "\r\n" +
                          "KEY=val\r\n" +
                          "EMPTY=\n" +
                          "  export  SPACED = 'a $b $(whoami)' # trailing comment\n" +
                          "DQ=\"line1\\nline2\\\"\\\\\\t\"\n" +
                          "INLINE=plain_val # inline comment\n" +
                          "DUP=first\n" +
                          "DUP=second\n" +
                          "dup=lowercase\n";
            File.WriteAllText(envPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         "import json, sys\n" +
                         "print(json.dumps(read_ci_env_file(sys.argv[1])))\n";
            var (code, stdout, stderr) = RunPython(script, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stdout)!;
            Assert.Equal("val", parsed["KEY"]);
            Assert.Equal("", parsed["EMPTY"]);
            Assert.Equal("a $b $(whoami)", parsed["SPACED"]);
            Assert.Equal("line1\nline2\"\\\t", parsed["DQ"]);
            Assert.Equal("plain_val", parsed["INLINE"]);
            Assert.Equal("second", parsed["DUP"]);
            Assert.Equal("lowercase", parsed["dup"]);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("NO_EQUALS_LINE_secret_value\n", "secret_value", 1)]
    [InlineData("VALID=1\n1BAD=secret_value\n", "secret_value", 2)]
    [InlineData("UNCLOSED=\"secret_value\n", "secret_value", 1)]
    [InlineData("BAD_ESC=\"\\xsecret_value\"\n", "secret_value", 1)]
    [InlineData("TAIL='ok' extra_secret_value\n", "extra_secret_value", 1)]
    [InlineData("NUL=secret\0value\n", "secret", 1)]
    public void EnvFileParser_RejectsInvalidSyntaxWithoutLeakingValues(string content, string secretSnippet, int expectedLine)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envPath = Path.Combine(directory.FullName, "bad.env");
            File.WriteAllText(envPath, content, Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         "import sys\n" +
                         "try:\n" +
                         "    read_ci_env_file(sys.argv[1])\n" +
                         "except Exception as exc:\n" +
                         "    print(str(exc), file=sys.stderr)\n" +
                         "    sys.exit(1)\n";
            var (code, _, stderr) = RunPython(script, envPath);
            Assert.Equal(1, code);
            Assert.Contains(envPath, stderr);
            if (!content.Contains('\0'))
                Assert.Contains(expectedLine.ToString(), stderr);
            Assert.DoesNotContain(secretSnippet, stderr);
        }
        finally { directory.Delete(true); }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunPython(string script, params string[] args)
    {
        var psi = new ProcessStartInfo("python")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-");
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }
}
