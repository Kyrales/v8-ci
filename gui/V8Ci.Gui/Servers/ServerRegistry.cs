using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed class ServerRegistryException(string message, int? httpStatus = null) : InvalidOperationException(message)
{
    public int? HttpStatus { get; } = httpStatus;
}

public sealed record ServerImage(string Reference, string Id, IReadOnlyList<string> Digests, bool IsCiImage)
{
    public string? ProjectName { get; init; }
    public string? SizeDisplay { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? PlacedAt { get; init; }
    public string MetadataLabel => $"Размер: {SizeDisplay ?? "нет данных"} · Размещён/обновлён: {PlacedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"} · Создан: {CreatedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}";
}

public sealed class ServerRegistry
{
    public const string RegistryDockerConfig = "/srv/v8-ci/registry-client";
    private static readonly Regex Repository = new(@"\A[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*\z");
    private static readonly Regex Tag = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z");
    private static readonly Regex Digest = new(@"\Asha256:[a-f0-9]{64}\z");
    private readonly IServerSsh ssh;
    private readonly string docker;
    private readonly string? dockerConfigPath;
    private readonly string? workingImage;
    private readonly string? rollbackImage;
    private readonly IReadOnlyList<string> protectedImages;

    public ServerRegistry(IServerSsh ssh, string? registry, string? workingImage, string? dockerConfigPath = null, string? rollbackImage = null, IReadOnlyList<string>? protectedImages = null)
    {
        this.protectedImages=protectedImages??[];
        this.ssh = ssh;
        this.workingImage = string.IsNullOrWhiteSpace(workingImage) ? null : workingImage.Trim();
        this.rollbackImage = string.IsNullOrWhiteSpace(rollbackImage) ? null : rollbackImage.Trim();
        this.dockerConfigPath = string.IsNullOrWhiteSpace(dockerConfigPath) ? null : ValidateAbsolutePath(dockerConfigPath);
        RegistryHost = string.Equals(registry?.Trim(), "local", StringComparison.OrdinalIgnoreCase) ? null :
            string.IsNullOrWhiteSpace(registry) ? RegistryFromImage(this.workingImage) : NormalizeHost(registry);
        docker = DockerCommand(this.dockerConfigPath);
    }

    internal static string DockerCommand(string? configPath) => string.IsNullOrWhiteSpace(configPath)
        ? "docker" : "docker --config " + Quote(ValidateAbsolutePath(configPath));

    public string? RegistryHost { get; }

    public async Task<IReadOnlyList<ServerImage>> ListImagesAsync(CancellationToken ct)
    {
        const string format = """'{{.Repository}}\t{{.Tag}}\t{{.ID}}\t{{.Digest}}\t{{.Size}}\t{{.CreatedAt}}'""";
        var listings = await RunDockerAsync($"image ls --digests --no-trunc --format {format}", ct);
        var ciIds = await ListCiImageIdsAsync(ct);
        var images = Lines(listings).Select(line => line.Split('\t')).Where(parts => parts.Length is 4 or 6).ToArray();
        var placement=new Dictionary<string,DateTimeOffset>(StringComparer.Ordinal);
        var projects=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var batch in images.Select(parts=>parts[2]).Distinct(StringComparer.Ordinal).Chunk(100))
        {
            var details=await ssh.RunAsync($"{docker} image inspect --format '{{{{.Id}}}}\t{{{{json .Metadata}}}}\t{{{{if .Config.Labels}}}}{{{{json (index .Config.Labels \"v8-ci.project\")}}}}{{{{else}}}}null{{{{end}}}}' -- {string.Join(" ",batch.Select(Quote))}",ct);
            // A concurrent removal can fail one inspect while others still return valid metadata.
            foreach(var line in Lines(details.Output))
            {
                var parts=line.Split('\t',3);
                if(parts.Length<2)continue;
                try
                {
                    using var metadata=JsonDocument.Parse(parts[1]);
                    if(parts.Length==3 && JsonSerializer.Deserialize<string?>(parts[2]) is {Length:>0} project)projects[parts[0]]=project;
                    if(metadata.RootElement.ValueKind==JsonValueKind.Object && metadata.RootElement.TryGetProperty("LastTagTime",out var value) &&
                        value.ValueKind==JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var time) && time>DateTimeOffset.UnixEpoch)
                        placement[parts[0]]=time;
                }
                catch(JsonException) { } // Older Docker versions may omit local tag metadata.
            }
        }
        var digests = images.Where(parts => parts[0] != "<none>" && parts[3] != "<none>")
            .ToLookup(parts => parts[2], parts => parts[0] + "@" + parts[3], StringComparer.Ordinal);
        foreach (var image in images)
        {
            var reference = image[0] + ":" + image[1];
            if (SameReference(workingImage, reference) || digests[image[2]].Contains(workingImage, StringComparer.Ordinal))
                ciIds.Add(image[2]);
        }
        return images
            .Where(parts => parts[0] != "<none>")
            .Select(parts => new ServerImage(parts[1] == "<none>" ? parts[0] + "@" + parts[3] : parts[0] + ":" + parts[1],
                parts[2], digests[parts[2]].Distinct(StringComparer.Ordinal).ToArray(), ciIds.Contains(parts[2]))
                { SizeDisplay=parts.Length==6 && parts[4].Length>0?parts[4]:null,CreatedAt=parts.Length==6?ParseCreatedAt(parts[5]):null,
                    PlacedAt=placement.TryGetValue(parts[2],out var time)?time:null,ProjectName=projects.GetValueOrDefault(parts[2]) })
            .Where(image => !image.Reference.EndsWith("@<none>", StringComparison.Ordinal))
            .DistinctBy(image => image.Reference, StringComparer.Ordinal)
            .ToArray();
    }

    private static DateTimeOffset? ParseCreatedAt(string value)
    {
        value=Regex.Replace(value,@"\s+[A-Za-z]{2,8}$","");
        return DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out var parsed)?parsed:null;
    }

    public Task<IReadOnlyList<string>> ListRepositoriesAsync(CancellationToken ct) =>
        ReadRegistryAsync("/v2/_catalog?n=100", "repositories", ct);

    public async Task VerifyPushAccessAsync(string repository,CancellationToken ct)
    {
        if(!Repository.IsMatch(repository))throw new ArgumentException("Укажите репозиторий registry без тега.");
        await QueryRegistryAsync("/v2/"+repository+"/blobs/uploads/","push-probe",ct);
    }

    public Task<IReadOnlyList<string>> ListTagsAsync(string repository, CancellationToken ct)
    {
        if (repository.Length > 255 || !Repository.IsMatch(repository))
            throw new ArgumentException("Укажите имя репозитория без адреса registry и тега.", nameof(repository));
        return ReadRegistryAsync($"/v2/{repository}/tags/list?n=100", "tags", ct);
    }

    public async Task<string> GetManifestDigestAsync(string reference, CancellationToken ct)
    {
        ValidateReference(reference);
        if (!string.Equals(RegistryFromImage(reference), RequireRegistry(), StringComparison.Ordinal))
            throw new ArgumentException("Образ должен принадлежать выбранному registry.", nameof(reference));
        var repository = reference[(reference.IndexOf('/') + 1)..];
        var separator = repository.LastIndexOf('@');
        var byDigest = separator >= 0;
        if (!byDigest) separator = repository.LastIndexOf(':');
        if (separator < 0) throw new ArgumentException("Укажите точный тег или digest образа.", nameof(reference));
        var identifier = repository[(separator + 1)..];
        repository = repository[..separator];
        if (byDigest && repository.LastIndexOf(':')>repository.LastIndexOf('/')) repository = repository[..repository.LastIndexOf(':')];
        if ((RegistryHost is "docker.io" or "index.docker.io" or "registry-1.docker.io") && !repository.Contains('/'))
            repository = "library/" + repository;

        var output = await QueryRegistryAsync($"/v2/{repository}/manifests/{identifier}", "manifest", ct);
        var digest = output.Trim();
        if (!Digest.IsMatch(digest) || (byDigest && digest != identifier))
            throw new ServerRegistryException("Не удалось подтвердить digest манифеста registry.");
        return digest;
    }

    public async Task<ServerImage> PullAsync(string image, CancellationToken ct)
    {
        var host = RequireRegistry();
        var prefix = host + "/";
        if (image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) image = image[prefix.Length..];
        else if (RegistryFromImage(image) is not null)
            throw new ArgumentException("Образ должен принадлежать выбранному registry.", nameof(image));
        var reference = prefix + image;
        ValidateReference(reference);
        if (!reference.Contains('@') && (SameReference(workingImage, reference) || SameReference(rollbackImage, reference) || protectedImages.Any(value=>SameReference(value,reference))))
            throw new ServerRegistryException("Этот тег закреплён для CI или сохранён для отката. Укажите другой тег или точный digest.");
        await RunDockerAsync($"pull -- {Quote(reference)}", ct, TimeSpan.FromMinutes(30));
        var imageInfo = await InspectImageAsync(reference, ct) ?? throw new ServerRegistryException("Загруженный образ не найден в Docker Engine.");
        return imageInfo with { IsCiImage = imageInfo.IsCiImage || (await ListCiImageIdsAsync(ct)).Contains(imageInfo.Id) };
    }

    public async Task RemoveAsync(string image, string? activeImage, string? rollbackImage, CancellationToken ct,
        string? confirmedId = null)
    {
        ValidateReference(image);
        var target = await InspectImageAsync(image, ct) ?? throw new ServerRegistryException("Образ отсутствует на сервере.");
        if (confirmedId is not null && target.Id != confirmedId)
            throw new ServerRegistryException("Тег образа изменился. Обновите список образов перед удалением.");
        var removingTag = !Digest.IsMatch(image) && !image.Contains('@') && image.LastIndexOf(':') > image.LastIndexOf('/');
        foreach (var protectedImage in new[] { activeImage, rollbackImage, workingImage, this.rollbackImage }.Concat(protectedImages)
                     .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct())
        {
            if (SameReference(protectedImage, image) || protectedImage == target.Id || target.Digests.Contains(protectedImage!, StringComparer.Ordinal) ||
                (!removingTag && (await InspectImageAsync(protectedImage!, ct))?.Id == target.Id))
                throw new ServerRegistryException("Образ используется как рабочий или сохранён для отката.");
        }
        var containers = Lines(await RunDockerAsync("ps -aq --no-trunc", ct)).ToArray();
        foreach (var batch in containers.Chunk(100))
        {
            var arguments = string.Join(" ", batch.Select(Quote));
            var ids = await RunDockerAsync($"container inspect --format '{{{{.Image}}}}' -- {arguments}", ct);
            if (Lines(ids).Contains(target.Id, StringComparer.Ordinal))
                throw new ServerRegistryException("Образ используется контейнером на сервере.");
        }
        var id = await RunDockerAsync($"image inspect --format '{{{{.Id}}}}' -- {Quote(image)}", ct);
        if (id.Trim() != target.Id)
            throw new ServerRegistryException("Тег образа изменился. Обновите список образов перед удалением.");
        // Docker checks remaining references again while committing a non-forced removal.
        await RunDockerAsync($"image rm --no-prune -- {Quote(image)}", ct);
    }

    public async Task LoginAsync(string user, string password, CancellationToken ct)
    {
        var host = RequireRegistry();
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password) || user.Any(char.IsControl) || password.Any(char.IsControl))
            throw new ArgumentException("Введите имя и пароль registry без переводов строки.");
        try
        {
            var result = await ssh.RunAsync($"{docker} login --password-stdin --username {Quote(user)} -- {Quote(host)} >/dev/null 2>&1",
                ct, password + "\n");
            if (result.ExitCode != 0) throw LoginFailure();
        }
        catch (Exception error) when (error is not OperationCanceledException and not ServerRegistryException)
        {
            throw LoginFailure();
        }
    }

    private async Task<ServerImage?> InspectImageAsync(string reference, CancellationToken ct)
    {
        var format = """'{"Id":{{json .Id}},"RepoDigests":{{json .RepoDigests}}}'""";
        var result = await ssh.RunAsync($"{docker} image inspect --format {format} -- {Quote(reference)}", ct);
        if (result.ExitCode != 0 && (result.Error.Contains("No such image", StringComparison.OrdinalIgnoreCase) ||
            result.Error.Contains("No such object", StringComparison.OrdinalIgnoreCase))) return null;
        CheckDocker(result);
        try
        {
            using var document = JsonDocument.Parse(result.Output);
            var image = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement[0] : document.RootElement;
            var digests = image.GetProperty("RepoDigests");
            return new ServerImage(reference, image.GetProperty("Id").GetString()!,
                digests.ValueKind == JsonValueKind.Array ? digests.EnumerateArray().Select(item => item.GetString()!).ToArray() : [],
                SameReference(workingImage, reference));
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new ServerRegistryException("Docker Engine вернул неожиданные сведения об образе.");
        }
    }

    private async Task<HashSet<string>> ListCiImageIdsAsync(CancellationToken ct)
    {
        var marked = await RunDockerAsync("image ls --filter label=v8-ci.runtime --no-trunc --format '{{.ID}}'", ct);
        return Lines(marked).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<string>> ReadRegistryAsync(string path, string field, CancellationToken ct)
    {
        var output = await QueryRegistryAsync(path, field, ct);
        try
        {
            var values = JsonSerializer.Deserialize<string[]>(output) ?? [];
            var pattern = field == "tags" ? Tag : Repository;
            if (values.Any(value => value is null || value.Length > 255 || !pattern.IsMatch(value)))
                throw new ServerRegistryException("Registry вернул недопустимое имя репозитория или тега.");
            return values;
        }
        catch (JsonException) { throw new ServerRegistryException("Registry вернул данные в неожиданном формате."); }
    }

    private async Task<string> QueryRegistryAsync(string path, string field, CancellationToken ct)
    {
        var command = $"python3 - {Quote(RequireRegistry())} {Quote(dockerConfigPath ?? "")} {Quote(path)} {Quote(field)}";
        var result = await ssh.RunAsync(command, ct, RegistryQuery.Replace("\r\n", "\n"), TimeSpan.FromMinutes(2));
        if (result.ExitCode != 0)
        {
            var marker = result.Error.Trim();
            var http = Regex.Match(marker, @"\Aregistry-http:([1-5][0-9]{2})\z");
            if (http.Success)
            {
                var status = int.Parse(http.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                throw new ServerRegistryException($"Registry вернул HTTP {status}.", status);
            }
            var message = marker == "registry-credentials" ? "Не удалось прочитать авторизацию из Docker config на сервере." :
                result.ExitCode == 127 ? "Для чтения данных registry на сервере нужен python3." :
                marker == "registry-digest" ? "Не удалось подтвердить digest манифеста registry." :
                "Не удалось прочитать данные registry. Проверьте TLS и доступ к серверу.";
            throw new ServerRegistryException(message);
        }
        return result.Output;
    }

    private async Task<string> RunDockerAsync(string arguments, CancellationToken ct, TimeSpan? timeout = null)
    {
        var result = await ssh.RunAsync($"{docker} {arguments}", ct, timeout: timeout);
        CheckDocker(result);
        return result.Output;
    }

    private static void CheckDocker(ServerCommandResult result)
    {
        if (result.ExitCode == 0) return;
        var error = result.Error;
        if (error.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("authentication required", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("pull access denied", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("denied:", StringComparison.OrdinalIgnoreCase))
            throw new ServerRegistryException("Registry запросил авторизацию для образа.", 401);
        throw new ServerRegistryException($"Операция Docker Engine завершилась с ошибкой ({result.ExitCode}).");
    }

    private string RequireRegistry() => RegistryHost ?? throw new ServerRegistryException("Для локальных образов registry не задан. Укажите адрес registry.");
    private static ServerRegistryException LoginFailure() => new("Вход в registry на сервере не выполнен.", 401);
    private static IEnumerable<string> Lines(string output) => output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool SameReference(string? first, string second) => first is not null && ImageTag(first) == ImageTag(second);

    private static string ImageTag(string image) =>
        image.Contains('@') || image.LastIndexOf(':') > image.LastIndexOf('/') ? image : image + ":latest";

    private static string? RegistryFromImage(string? image)
    {
        if (image is null) return null;
        var slash = image.IndexOf('/');
        if (slash <= 0) return null;
        var first = image[..slash];
        return first.Contains('.') || first.Contains(':') || first.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? NormalizeHost(first) : null;
    }

    internal static string NormalizeHost(string host)
    {
        host = host.Trim();
        if (!host.Contains("://", StringComparison.Ordinal)) host = "https://" + host;
        if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            host.Contains('\\') || host.Any(char.IsWhiteSpace))
            throw new ArgumentException("Укажите адрес HTTPS registry с необязательным портом.", nameof(host));
        var authority = uri.Authority.ToLowerInvariant();
        if (uri.IsDefaultPort && !authority.Contains('.') && !authority.Contains(':') && authority != "localhost")
        {
            if (host.EndsWith(":443", StringComparison.Ordinal) || host.EndsWith(":443/", StringComparison.Ordinal)) return authority + ":443";
            throw new ArgumentException("Укажите полное имя registry или добавьте порт к короткому имени.", nameof(host));
        }
        return authority;
    }

    private static void ValidateReference(string reference)
    {
        if (reference.Length > 512 || string.IsNullOrWhiteSpace(reference) || reference != reference.Trim())
            throw new ArgumentException("Укажите точное имя Docker-образа.", nameof(reference));
        if (Digest.IsMatch(reference)) return;

        // A port comes before the repository separator, a tag comes after it.
        var host = RegistryFromImage(reference);
        var local = host is null ? reference : reference[(reference.IndexOf('/') + 1)..];
        var at = local.IndexOf('@');
        if (at >= 0 && !Digest.IsMatch(local[(at + 1)..])) throw InvalidReference();
        if (at >= 0) local = local[..at];
        var colon = local.LastIndexOf(':');
        if (colon >= 0 && !Tag.IsMatch(local[(colon + 1)..])) throw InvalidReference();
        if (!Repository.IsMatch(colon >= 0 ? local[..colon] : local)) throw InvalidReference();

        static ArgumentException InvalidReference() => new("Укажите корректное имя Docker-образа с тегом или digest.", nameof(reference));
    }

    private const string RegistryQuery = """
        import base64
        import hashlib
        import json
        import os
        import re
        import subprocess
        import sys
        import urllib.error
        import urllib.parse
        import urllib.request

        host, config_dir, path, field = sys.argv[1:]
        base = 'https://' + host
        # Docker Hub's registry and token hosts are separate. Docker stores its login with a legacy key.
        hub = host in ('docker.io', 'index.docker.io', 'registry-1.docker.io')
        if hub:
            base = 'https://registry-1.docker.io'
        config_dir = config_dir or os.environ.get('DOCKER_CONFIG') or os.path.expanduser('~/.docker')
        limit = 2 * 1024 * 1024
        manifest_types = (
            'application/vnd.oci.image.index.v1+json',
            'application/vnd.oci.image.manifest.v1+json',
            'application/vnd.docker.distribution.manifest.list.v2+json',
            'application/vnd.docker.distribution.manifest.v2+json',
        )

        class NoRedirect(urllib.request.HTTPRedirectHandler):
            def redirect_request(self, req, fp, code, msg, headers, newurl):
                return None

        opener = urllib.request.build_opener(NoRedirect())

        def origin(url):
            uri = urllib.parse.urlsplit(url)
            if uri.scheme != 'https' or not uri.hostname or uri.username or uri.password or uri.fragment:
                raise ValueError()
            return uri.hostname.lower(), uri.port or 443

        def get(url, authorization=None, accept='application/json', method='GET', data=None):
            headers = {'Accept': accept}
            if authorization and not authorization.startswith('Refresh '):
                headers['Authorization'] = authorization
            if data is not None:
                headers['Content-Type'] = 'application/x-www-form-urlencoded'
            request = urllib.request.Request(url, headers=headers, method=method,
                                             data=data if data is not None else b'' if method in ('POST', 'DELETE') else None)
            try:
                return opener.open(request, timeout=15)
            except urllib.error.HTTPError as response:
                return response

        def read_body(response):
            data = response.read(limit + 1)
            if len(data) > limit:
                raise ValueError()
            return data

        def authorization(user, secret):
            if user == '<token>':
                return 'Refresh ' + secret
            return 'Basic ' + base64.b64encode((user + ':' + secret).encode()).decode('ascii')

        def docker_credentials():
            try:
                with open(os.path.join(config_dir, 'config.json'), encoding='utf-8') as source:
                    config = json.load(source)
            except FileNotFoundError:
                return None
            key = 'https://index.docker.io/v1/' if hub else host
            helpers = config.get('credHelpers') or {}
            helper = helpers.get(key) or helpers.get(host) or config.get('credsStore')
            if helper:
                if not re.fullmatch(r'[a-zA-Z0-9_.-]+', helper):
                    raise ValueError()
                result = subprocess.run(['docker-credential-' + helper, 'get'],
                                        input=key + '\n', text=True, capture_output=True, timeout=15)
                if result.returncode:
                    combined = (result.stdout + result.stderr).lower()
                    if 'credentials not found' in combined or 'no credentials' in combined:
                        return None
                    raise ValueError()
                lookup = json.loads(result.stdout)
                return authorization(lookup['Username'], lookup['Secret'])
            auths = config.get('auths') or {}
            for server, values in auths.items():
                address = urllib.parse.urlsplit(server if '://' in server else 'https://' + server)
                if server in (key, host) or address.netloc.lower() == host.lower():
                    if values.get('registrytoken'):
                        return 'Bearer ' + values['registrytoken']
                    if values.get('identitytoken'):
                        return 'Refresh ' + values['identitytoken']
                    if values.get('auth'):
                        auth = values['auth']
                        base64.b64decode(auth, validate=True)
                        return 'Basic ' + auth
                    if values.get('username') is not None and values.get('password') is not None:
                        return authorization(values['username'], values['password'])
            return None

        def fail(status):
            print('registry-http:' + str(status), file=sys.stderr)
            sys.exit(1)

        def bearer(challenge, credentials):
            params = {key.lower(): re.sub(r'\\(.)', r'\1', value)
                      for key, value in re.findall(r'(\w+)\s*=\s*"((?:[^"\\]|\\.)*)"', challenge)}
            if field == 'push-probe':
                params['scope'] = 'repository:' + path[len('/v2/'):-len('/blobs/uploads/')] + ':pull,push'
            realm = params['realm']
            origin(realm)
            uri = urllib.parse.urlsplit(realm)
            query = urllib.parse.parse_qsl(uri.query)
            query.extend((key, params[key]) for key in ('service', 'scope') if key in params)
            token_url = urllib.parse.urlunsplit(uri._replace(query=urllib.parse.urlencode(query)))
            # A verified registry can delegate authentication to a separate HTTPS token service.
            # Redirects stay disabled, so credentials cannot follow another hop.
            refresh = credentials and credentials.startswith('Refresh ')
            form = urllib.parse.urlencode({'grant_type': 'refresh_token', 'refresh_token': credentials[len('Refresh '):],
                                           'service': params.get('service', ''), 'scope': params.get('scope', '')}).encode() if refresh else None
            with get(token_url, None if refresh else credentials, method='POST' if refresh else 'GET', data=form) as response:
                if response.status != 200:
                    fail(response.status)
                data = json.loads(read_body(response))
            token = data.get('token') or data.get('access_token')
            if not isinstance(token, str) or not token or not re.fullmatch(r'[!-~]+', token):
                raise ValueError()
            return 'Bearer ' + token

        def values():
            url = base + path
            expected_path = urllib.parse.urlsplit(url).path
            accept = ', '.join(manifest_types) if field == 'manifest' else 'application/json'
            # Some registries return a filtered anonymous catalog with HTTP 200.
            # Apply the saved Docker login before the first request.
            try:
                credentials = docker_credentials()
            except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
                print('registry-credentials', file=sys.stderr)
                sys.exit(1)
            auth = credentials
            if field == 'push-probe':
                if not credentials:
                    fail(401)
                response = get(url, auth, method='POST')
                if response.status == 401:
                    with response:
                        challenge = next((item for item in response.headers.get_all('WWW-Authenticate', [])
                                          if item.lower().startswith('bearer ')), None)
                    if challenge:
                        auth = bearer(challenge, credentials)
                        response = get(url, auth, method='POST')
                    else:
                        fail(401)
                with response:
                    if response.status != 202:
                        fail(response.status)
                    location = response.headers.get('Location')
                    upload = urllib.parse.urljoin(url, location or '')
                    upload_path = urllib.parse.urlsplit(upload).path
                    if (not location or origin(upload) != origin(base)
                            or not upload_path.startswith(expected_path)
                            or not re.fullmatch(r'[a-zA-Z0-9_.=-]+', upload_path[len(expected_path):])):
                        raise ValueError()
                with get(upload, auth, method='DELETE') as cancelled:
                    if cancelled.status not in (204, 404):
                        fail(cancelled.status)
                return []
            seen = set()
            result = []
            for page in range(200):
                if (url in seen or origin(url) != origin(base)
                        or urllib.parse.urlsplit(url).path != expected_path):
                    raise ValueError()
                seen.add(url)
                response = get(url, auth, accept)
                if response.status == 401:
                    with response:
                        options = response.headers.get_all('WWW-Authenticate', [])
                    challenge = next((item for item in options if item.lower().startswith('bearer ')), None)
                    if credentials and credentials.startswith('Bearer '):
                        auth = credentials
                    elif challenge:
                        auth = bearer(challenge, credentials)
                    elif credentials and any(item.lower().startswith('basic ') for item in options):
                        auth = credentials
                    else:
                        fail(401)
                    response = get(url, auth, accept)
                with response:
                    if response.status != 200:
                        fail(response.status)
                    if field == 'manifest':
                        media_type = response.headers.get_content_type()
                        body = read_body(response)
                        document = json.loads(body)
                        digest = 'sha256:' + hashlib.sha256(body).hexdigest()
                        declared = response.headers.get_all('Docker-Content-Digest')
                        if (media_type not in manifest_types or document.get('schemaVersion') != 2
                                or (declared is not None and declared != [digest])):
                            print('registry-digest', file=sys.stderr)
                            sys.exit(1)
                        return digest
                    items = json.loads(read_body(response)).get(field)
                    if items is not None:
                        if not isinstance(items, list) or any(not isinstance(item, str) for item in items):
                            raise ValueError()
                        result.extend(items)
                    links = response.headers.get_all('Link', [])
                    targets = [target for header in links for target in
                               re.findall(r'<([^>]+)>\s*;\s*rel\s*=\s*(?:"next"|next)(?:\s|,|;|$)', header, re.I)]
                    if not targets:
                        return list(dict.fromkeys(result))
                    if len(targets) != 1:
                        raise ValueError()
                    url = urllib.parse.urljoin(url, targets[0])
            raise ValueError()

        try:
            result = values()
            output = result if field == 'manifest' else json.dumps(result)
            if len(output) > limit:
                raise ValueError()
            print(output)
        except (OSError, ValueError, KeyError, AttributeError, TypeError, subprocess.SubprocessError):
            print('registry-query', file=sys.stderr)
            sys.exit(1)
        """;
}
