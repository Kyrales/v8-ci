use crate::ci_context::{CiContext, CiProvider, RefKind};
use base64::Engine;
use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
use tokio::io::AsyncReadExt;
use tokio::process::Command;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

const MAX_REFS: usize = 8 * 1024 * 1024;
const MAX_ORIGIN: usize = 4096;

#[derive(Clone, Debug)]
pub(crate) struct BranchSource {
    directory: PathBuf,
    remote: Option<String>,
}

impl BranchSource {
    pub(crate) fn new(directory: &Path, remote: Option<String>) -> Self {
        Self {
            directory: directory.to_owned(),
            remote,
        }
    }

    pub(crate) async fn resolve(
        &self,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<Repository> {
        let endpoint = match &self.remote {
            Some(remote) => remote.clone(),
            None => {
                let bytes = self
                    .git(
                        &["config", "--get-all", "remote.origin.url"],
                        MAX_ORIGIN,
                        cancel,
                        deadline,
                    )
                    .await?;
                let origin = std::str::from_utf8(&bytes)
                    .ok()?
                    .trim_end_matches(['\r', '\n']);
                if origin.contains(['\r', '\n']) {
                    return None;
                }
                origin.to_owned()
            }
        };
        let identity = repository_identity(&endpoint)?;
        Some(Repository {
            source: self.clone(),
            endpoint,
            identity,
        })
    }

    async fn git(
        &self,
        args: &[&str],
        limit: usize,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<Vec<u8>> {
        let mut command = Command::new("git");
        command
            .current_dir(&self.directory)
            .args([
                "-c",
                "protocol.ext.allow=never",
                "-c",
                "protocol.file.allow=never",
                "-c",
                "http.followRedirects=false",
            ])
            .args(args)
            .env("GIT_TERMINAL_PROMPT", "0")
            .env("GCM_INTERACTIVE", "never")
            .stdin(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .stdout(std::process::Stdio::piped())
            .kill_on_drop(true);
        for (name, _) in std::env::vars_os() {
            if name.to_string_lossy().starts_with("GIT_") {
                command.env_remove(name);
            }
        }
        command.env("GIT_TERMINAL_PROMPT", "0");
        if args.first() == Some(&"ls-remote")
            && let Some(remote) = &self.remote
            && let Some(header) = ci_basic_auth(remote)
        {
            command
                .env("GIT_CONFIG_COUNT", "1")
                .env("GIT_CONFIG_KEY_0", format!("http.{remote}.extraHeader"))
                .env("GIT_CONFIG_VALUE_0", header);
        }
        let mut child = command.spawn().ok()?;
        let mut stdout = child.stdout.take()?.take((limit + 1) as u64);
        let mut bytes = Vec::new();
        tokio::select! {
            _ = cancel.cancelled() => None,
            _ = tokio::time::sleep_until(deadline) => None,
            result = async {
                stdout.read_to_end(&mut bytes).await.ok()?;
                if bytes.len() > limit || !child.wait().await.ok()?.success() { return None; }
                Some(bytes)
            } => result,
        }
    }
}

fn ci_basic_auth(remote: &str) -> Option<String> {
    let raw = std::env::var("CI_REPOSITORY_URL").ok()?;
    ci_basic_auth_for(remote, &raw)
}

fn ci_basic_auth_for(remote: &str, repository_url: &str) -> Option<String> {
    let remote = Url::parse(remote).ok()?;
    let supplied = Url::parse(repository_url).ok()?;
    if remote.scheme() != "https"
        || supplied.origin() != remote.origin()
        || supplied.path() != remote.path()
        || supplied.query().is_some()
        || supplied.fragment().is_some()
        || supplied.username() != "gitlab-ci-token"
    {
        return None;
    }
    let token = supplied.password()?;
    if token.is_empty()
        || !token
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.'))
    {
        return None;
    }
    let authorization =
        base64::engine::general_purpose::STANDARD.encode(format!("gitlab-ci-token:{token}"));
    Some(format!("Authorization: Basic {authorization}"))
}

pub(crate) struct Repository {
    source: BranchSource,
    endpoint: String,
    pub(crate) identity: String,
}

impl Repository {
    pub(crate) async fn branch_ids(
        &self,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<BTreeSet<String>> {
        let effective = self
            .source
            .git(
                &["ls-remote", "--get-url", "--", &self.endpoint],
                MAX_ORIGIN,
                cancel,
                deadline,
            )
            .await?;
        if std::str::from_utf8(&effective)
            .ok()?
            .trim_end_matches(['\r', '\n'])
            != self.endpoint
        {
            return None;
        }
        let bytes = self
            .source
            .git(
                &["ls-remote", "--refs", "--heads", "--", &self.endpoint],
                MAX_REFS,
                cancel,
                deadline,
            )
            .await?;
        parse_refs(&bytes)
    }
}

fn parse_refs(bytes: &[u8]) -> Option<BTreeSet<String>> {
    let text = std::str::from_utf8(bytes).ok()?;
    if !text.ends_with('\n') {
        return None;
    }
    let mut branches = BTreeSet::new();
    let mut ids = BTreeSet::new();
    for line in text.lines() {
        let (oid, reference) = line.split_once('\t')?;
        let branch = reference.strip_prefix("refs/heads/")?;
        if !matches!(oid.len(), 40 | 64)
            || !oid.bytes().all(|byte| byte.is_ascii_hexdigit())
            || !valid_branch(branch)
            || !branches.insert(branch)
        {
            return None;
        }
        ids.insert(CiContext::slug_for_ref(branch));
        if branch.contains('K') {
            // Older Windows GUI builds lowercased the Kelvin sign to ASCII before slugging.
            ids.insert(CiContext::slug_for_ref(&branch.replace('K', "k")));
        }
    }
    (!ids.is_empty()).then_some(ids)
}

pub(crate) fn valid_branch(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 1024
        && !value.contains("..")
        && !value.contains("@{")
        && !value.ends_with('.')
        && value != "@"
        && !value
            .chars()
            .any(|c| c.is_control() || matches!(c, ' ' | '~' | '^' | ':' | '?' | '*' | '[' | '\\'))
        && value.split('/').all(|segment| {
            !segment.is_empty() && !segment.starts_with('.') && !segment.ends_with(".lock")
        })
}

pub(crate) fn context_remote(context: &CiContext) -> Option<String> {
    if context.ref_kind != RefKind::Branch {
        return None;
    }
    let mut url = Url::parse(context.project.as_str()).ok()?;
    let prefix = if context.provider == CiProvider::Gitflic {
        "/project"
    } else {
        ""
    };
    url.set_path(&format!("{prefix}{}.git", url.path()));
    Some(url.into())
}

fn repository_identity(endpoint: &str) -> Option<String> {
    if !endpoint.contains("://") {
        let (user_host, path) = endpoint.split_once(':')?;
        let (user, host) = user_host.split_once('@')?;
        if !valid_origin_component(user)
            || !valid_origin_component(host)
            || !valid_origin_path(path)
        {
            return None;
        }
        // GitFlic SaaS documents exactly this SSH route as the HTTPS clone counterpart.
        if user == "git" && host.eq_ignore_ascii_case("gitflic.ru") && gitflic_cloud_project(path) {
            return Some(format!("https://gitflic.ru/project/{path}"));
        }
        // SCP-style paths are relative to the SSH user's home unless they begin with '/'.
        return Some(format!("scp:{user}@{}:{path}", host.to_ascii_lowercase()));
    }
    let parsed = Url::parse(endpoint).ok()?;
    let (_, raw_location) = endpoint.split_once("://")?;
    let (_, raw_path) = raw_location.split_once('/')?;
    if !matches!(parsed.scheme(), "http" | "https" | "ssh")
        || parsed.password().is_some()
        || (parsed.scheme() == "ssh" && !valid_origin_component(parsed.username()))
        || (parsed.scheme() != "ssh" && !parsed.username().is_empty())
        || parsed.query().is_some()
        || parsed.fragment().is_some()
        || !valid_origin_path(raw_path)
    {
        return None;
    }
    parsed.host_str()?;
    Some(parsed.to_string())
}

fn gitflic_cloud_project(path: &str) -> bool {
    !path.starts_with('/') && path.ends_with(".git") && path.split('/').count() == 2
}

fn valid_origin_path(path: &str) -> bool {
    let path = path.strip_prefix('/').unwrap_or(path);
    path.split('/').count() >= 2 && path.split('/').all(valid_origin_component)
}

fn valid_origin_component(value: &str) -> bool {
    !value.is_empty()
        && !matches!(value, "." | "..")
        && value
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'_' | b'-' | b'.'))
}

#[cfg(test)]
mod tests {
    #[test]
    fn gitlab_job_token_supports_legacy_and_jwt_formats() {
        let remote = "https://git.example/team/project.git";
        for token in ["legacy_token-123", "header.payload.signature"] {
            let repository_url =
                format!("https://gitlab-ci-token:{token}@git.example/team/project.git");
            let expected = base64::Engine::encode(
                &base64::engine::general_purpose::STANDARD,
                format!("gitlab-ci-token:{token}"),
            );
            assert_eq!(
                super::ci_basic_auth_for(remote, &repository_url),
                Some(format!("Authorization: Basic {expected}")),
            );
            assert!(
                super::ci_basic_auth_for("https://git.example/team/other.git", &repository_url)
                    .is_none()
            );
            assert!(
                super::ci_basic_auth_for("https://other.example/team/project.git", &repository_url)
                    .is_none()
            );
        }
    }

    use super::*;

    #[test]
    fn remote_refs_protect_all_colliding_slugs_and_reject_partial_or_invalid_output() {
        let oid = "a".repeat(40);
        let refs = format!(
            "{oid}\trefs/heads/feature/one\n{oid}\trefs/heads/feature-one\n{oid}\trefs/heads/main\n"
        );
        assert_eq!(
            parse_refs(refs.as_bytes()),
            Some(BTreeSet::from([
                "feature-one".to_owned(),
                "main".to_owned()
            ]))
        );
        assert!(parse_refs(refs.trim_end().as_bytes()).is_none());
        assert!(parse_refs(format!("{refs}{oid}\trefs/heads/bad..name\n").as_bytes()).is_none());
        assert!(parse_refs(b"").is_none());
        let legacy = format!("{oid}\trefs/heads/feature/K/demo\n");
        assert_eq!(
            parse_refs(legacy.as_bytes()).unwrap(),
            BTreeSet::from(["feature-demo".into(), "feature-k-demo".into()])
        );
    }

    #[test]
    fn repository_identity_separates_ssh_users_paths_and_transports() {
        let identities = [
            "git@git.example:org/project.git",
            "git@git.example:/org/project.git",
            "alice@git.example:org/project.git",
            "ssh://git@git.example/org/project.git",
            "ssh://alice@git.example/org/project.git",
            "https://git.example/org/project",
            "https://git.example/org/project.git",
        ]
        .into_iter()
        .map(|origin| repository_identity(origin).unwrap())
        .collect::<BTreeSet<_>>();
        assert_eq!(identities.len(), 7);
        assert!(repository_identity("https://token@git.example/org/project.git").is_none());
        assert!(repository_identity("ext::arbitrary transport").is_none());
        let gitflic = repository_identity("https://gitflic.ru/project/team/project.git");
        assert_eq!(
            repository_identity("git@gitflic.ru:team/project.git"),
            gitflic
        );
        assert_ne!(
            repository_identity("alice@gitflic.ru:team/project.git"),
            gitflic
        );
        assert_ne!(
            repository_identity("git@gitflic.ru:/team/project.git"),
            gitflic
        );
    }

    #[tokio::test]
    async fn verified_gitlab_and_gitflic_contexts_resolve_without_checkout() {
        let variables = std::collections::BTreeMap::from([
            ("CI_SERVER_URL", "https://git.example"),
            ("CI_PROJECT_NAMESPACE", "team"),
            ("CI_PROJECT_NAME", "project"),
            ("CI_COMMIT_REF_NAME", "feature/demo"),
            ("CI_PIPELINE_ID", "37"),
            ("CI_COMMIT_SHA", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        ]);
        let get = |name: &str| variables.get(name).map(|value| (*value).to_owned());
        let dir = tempfile::tempdir().unwrap();
        for context in [
            CiContext::from_gitlab(get).unwrap(),
            CiContext::from_gitflic(get).unwrap(),
        ] {
            let source = BranchSource::new(dir.path(), context_remote(&context));
            let result = source
                .resolve(
                    &CancellationToken::new(),
                    Instant::now() + std::time::Duration::from_secs(2),
                )
                .await
                .unwrap();
            let expected = match context.provider {
                CiProvider::Gitlab => "https://git.example/team/project.git",
                CiProvider::Gitflic => "https://git.example/project/team/project.git",
            };
            assert_eq!(result.identity, expected);
            assert_eq!(context.ref_slug(), "feature-demo");
        }
    }

    #[tokio::test]
    async fn refuses_instead_of_for_configured_and_explicit_origins() {
        let checkout = tempfile::tempdir().unwrap();
        let origin = "https://git.example/team/repo.git";
        for args in [
            vec!["init", "--quiet"],
            vec!["remote", "add", "origin", origin],
            vec![
                "config",
                "url.http://127.0.0.1:9/foreign.git.insteadOf",
                origin,
            ],
        ] {
            assert!(
                Command::new("git")
                    .current_dir(checkout.path())
                    .args(args)
                    .status()
                    .await
                    .unwrap()
                    .success()
            );
        }
        let cancel = CancellationToken::new();
        let deadline = Instant::now() + std::time::Duration::from_secs(8);
        for remote in [None, Some(origin.to_owned())] {
            let source = BranchSource::new(checkout.path(), remote);
            let repo = source.resolve(&cancel, deadline).await.unwrap();
            assert_eq!(repo.identity, origin);
            let effective = source
                .git(
                    &["ls-remote", "--get-url", "--", origin],
                    MAX_ORIGIN,
                    &cancel,
                    deadline,
                )
                .await
                .unwrap();
            assert_eq!(
                std::str::from_utf8(&effective).unwrap().trim(),
                "http://127.0.0.1:9/foreign.git"
            );
            assert!(repo.branch_ids(&cancel, deadline).await.is_none());
        }
    }

    #[tokio::test]
    async fn queries_remote_heads_without_checkout() {
        use tokio::io::AsyncWriteExt;
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let endpoint = format!("http://{}/team/repo.git", listener.local_addr().unwrap());
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut request = vec![];
            while !request.ends_with(b"\r\n\r\n") && request.len() < 8192 {
                request.push(stream.read_u8().await.unwrap());
            }
            assert!(request.starts_with(b"GET /team/repo.git/info/refs"));
            let body = format!(
                "{}\trefs/heads/feature/one\n{}\trefs/heads/main\n",
                "a".repeat(40),
                "b".repeat(40)
            );
            let response = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            stream.write_all(response.as_bytes()).await.unwrap();
        });
        let dir = tempfile::tempdir().unwrap();
        let source = BranchSource::new(dir.path(), Some(endpoint));
        let cancel = CancellationToken::new();
        let deadline = Instant::now() + std::time::Duration::from_secs(8);
        let repo = source.resolve(&cancel, deadline).await.unwrap();
        assert_eq!(
            repo.branch_ids(&cancel, deadline).await,
            Some(BTreeSet::from(["feature-one".into(), "main".into()]))
        );
        server.await.unwrap();
    }
}
