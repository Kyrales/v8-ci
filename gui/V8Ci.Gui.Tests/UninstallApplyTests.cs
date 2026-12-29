using System.Diagnostics;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class UninstallApplyTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ReplacedFileAndRedirectedParentArePreserved()
    {
        var source = DockerRecipeTemplate.Render("uninstall-files.py", new Dictionary<string, string>(), false);
        var harness = "source=" + JsonSerializer.Serialize(source) + "\n" + """
import os, pathlib, tempfile
api={}
exec(source, api)
with tempfile.TemporaryDirectory() as location:
 root=pathlib.Path(location)
 scope=root/'managed'; scope.mkdir()
 external=root/'foreign'; external.mkdir()
 path=scope/'a'; path.write_text('owned')
 sentinel=external/'a'; sentinel.write_text('outside')
 expected=api['file_identity'](str(path))
 old=scope/'old'; path.rename(old)
 path.write_text('replacement')
 assert not api['remove_file'](str(path),expected)
 assert path.read_text()=='replacement'
 path.unlink(); old.rename(path)
 scope.rename(root/'old-managed')
 scope.symlink_to(external, target_is_directory=True)
 assert not api['remove_file'](str(path),expected)
 assert sentinel.read_text()=='outside'
 scope.unlink(); (root/'old-managed').rename(scope)
 fresh=api['file_identity'](str(path))
 assert api['remove_file'](str(path),fresh)
 assert not path.exists()
 assert sentinel.read_text()=='outside'
""";
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false)
        })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
}
