using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class RemoteUploadCleanupTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxFirstSweepClosesAbandonedStagingWithoutPreexistingWorkerLock()
    {
        var cleanup=DockerRecipeTemplate.Render("remote-upload-cleanup.py",new Dictionary<string,string>(),false);
        var script="cleanup="+JsonSerializer.Serialize(cleanup)+"\n"+"""
            import os,pathlib,subprocess,sys,tempfile,time
            with tempfile.TemporaryDirectory(prefix='v8ci-abandoned-') as directory:
                root=pathlib.Path(directory)
                def operation(name):
                    op=root/'ci-image-builds'/('a'*32)/('b'*64)/(name*32)
                    (op/'context/inputs').mkdir(parents=True)
                    (op/'context/inputs/partial').write_bytes(b'partial')
                    (op/'status').write_text('staging\ttransfer\t-\t-\t-\t-\n')
                    return op
                abandoned=operation('c')
                old=time.time()-4*3600
                for parent,dirs,files in os.walk(abandoned,topdown=False):
                    for name in dirs+files:os.utime(pathlib.Path(parent)/name,(old,old))
                    os.utime(parent,(old,old))
                active=operation('d')
                readable=root/'ci-image-builds'/'project'/'2026-12-04_18-33-47'
                readable.mkdir(parents=True)
                (readable/'operation.json').write_text('{"Version":1}')
                (readable/'status').write_text('succeeded\timported\t-\t-\t-\t-\n')
                (readable/'import.json').write_text('{}')
                (readable/'scanner.tar').write_bytes(b'temporary scanner')
                assert not (abandoned/'worker.lock').exists()
                for repeat in range(2):
                    subprocess.run([sys.executable,'-c',cleanup,str(root)],check=True)
                    assert not (abandoned/'context').exists(), 'Maintenance lock revived abandoned upload'
                    assert (abandoned/'launch').is_dir()
                    assert (abandoned/'status').read_text().startswith('failed\ttransfer\t')
                    assert (active/'context/inputs/partial').read_bytes()==b'partial'
                    assert (active/'status').read_text().startswith('staging\t')
                    assert not (readable/'scanner.tar').exists()
                    assert (readable/'status').read_text().startswith('succeeded\t')
            """;
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,await error);
    }
}
