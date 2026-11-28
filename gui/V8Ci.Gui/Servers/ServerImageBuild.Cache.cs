using System.IO;
using System.Security.Cryptography;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    // Content-addressed objects are shared across operations; operation files remain private copies.
    internal async Task StageCachedAsync(Stream source,string name,string target,CancellationToken ct,
        IProgress<RemoteImageTransferProgress>? progress,IProgress<string>? status=null)
    {
        if(!source.CanSeek||source.Length<=0)throw new IOException("Для кэша нужен непустой файл с известным размером: "+name);
        if(!target.StartsWith(root+"/ci-image-builds/",StringComparison.Ordinal))throw new IOException("Файл должен принадлежать операции сборки.");
        _=ValidateAbsolutePath(target);
        source.Position=0;
        var hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct));source.Position=0;
        var directory=root+"/offline-cache/files";var cached=directory+"/"+hash;
        var incoming=cached+"."+Guid.NewGuid().ToString("N")+".partial";
        var expected=source.Length;
        var setup=$$"""
            set -eu
            umask 077
            physical_directory() {
              test "$(realpath -m -- "$1")" = "$1" || exit 45
              if ! test -d "$1"; then mkdir -m 700 -- "$1" || test -d "$1" || exit 45; fi
              test "$(realpath -e -- "$1")" = "$1" && test -O "$1" || exit 45
            }
            physical_directory {{Quote(root)}}
            physical_directory {{Quote(root+"/offline-cache")}}
            physical_directory {{Quote(directory)}}
            object={{Quote(cached)}}
            valid() {
              test -f "$1" && test ! -L "$1" && test -O "$1" &&
              test "$(realpath -e -- "$1")" = "$1" &&
              test "$(stat -c %s -- "$1")" = {{expected}} &&
              test "$(sha256sum -- "$1" | cut -d' ' -f1)" = {{Quote(hash)}}
            }
            """;
        var probe=await ssh.RunAsync($"# v8-ci-cache-probe {hash}\n{setup}\nvalid \"$object\" || exit 44",ct,timeout:TimeSpan.FromMinutes(10));
        if(probe.ExitCode is not(0 or 44))throw new IOException("Серверный кэш недоступен или не принадлежит пользователю SSH.");
        if(probe.ExitCode==44)
        {
            try
            {
                status?.Report("Передаётся: "+name);
                await UploadWithProgressAsync(source,name,incoming,ct,progress);
                await RequireAsync($$"""
                    # v8-ci-cache-publish {{hash}}
                    {{setup}}
                    incoming={{Quote(incoming)}}
                    valid "$incoming" || exit 45
                    test ! -L {{Quote(directory+"/.publish.lock")}} || exit 45
                    exec 6>>{{Quote(directory+"/.publish.lock")}}
                    flock 6
                    mv -fT -- "$incoming" "$object"
                    ""","Переданный файл не прошёл серверную проверку: "+name,ct,TimeSpan.FromMinutes(10));
            }
            finally
            {
                // A disconnected upload never becomes a valid shared object.
                try{await ssh.RunAsync($"# v8-ci-cache-discard\n{setup}\nrm -f -- {Quote(incoming)}",CancellationToken.None,timeout:TimeSpan.FromSeconds(5));}
                catch(Exception error) when(error is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException){}
            }
        }
        else status?.Report("Уже на сервере: "+name);
        var temporary=target+"."+Guid.NewGuid().ToString("N")+".partial";
        await RequireAsync($$"""
            # v8-ci-cache-stage {{hash}}
            {{setup}}
            target={{Quote(target)}}
            parent=${target%/*}
            test "$(realpath -e -- "$parent")" = "$parent" && test -O "$parent" || exit 45
            valid "$object" || exit 45
            temporary={{Quote(temporary)}}
            trap 'rm -f -- "$temporary"' EXIT
            cp --reflink=auto -- "$object" "$temporary"
            valid "$temporary" || exit 45
            mv -fT -- "$temporary" "$target"
            receipt={{Quote(cached+".manifest."+Guid.NewGuid().ToString("N"))}}
            printf '%s\t%s\n' {{Quote(hash)}} {{expected}} > "$receipt"
            mv -fT -- "$receipt" "$object.manifest"
            ""","Не удалось подготовить проверенную копию файла: "+name,ct,TimeSpan.FromMinutes(30));
    }
}
