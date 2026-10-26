//! Scanner runs directly on the selected daemon, independently of v8-runner.
mod resources;
pub use resources::SonarResourceRecord;

use super::docker::{
    docker_mount_source, docker_process_request, freeze_docker_context, pin_request_config,
};
use super::{DockerExecutionOptions, DockerIdentity, ExecutorLayout, resolve_docker_identity};
use crate::{
    config::{HostPolicy, RedactionSet, SonarConfig, SonarTransport, sonar_mount_permitted},
    process::{ProcessLogContext, ProcessOutput, ProcessPort, ProcessSensitivity, ProcessStatus},
    steps::sonar::{SonarContext, SonarError, SonarInputs},
};
use resources::{CACHE, OWNER, SCHEMA};
use std::{
    collections::BTreeMap,
    ffi::OsString,
    fs,
    path::{Path, PathBuf},
    time::Duration,
};
use tokio_util::sync::CancellationToken;

const ROOT: &str = "/usr/src";
const WORK: &str = "/v8-ci-sonar-work";
const VERIFY: &str = concat!(
    "set -eu\npython3 - /usr/src /v8-ci-sonar-work <<'V8_CI_VERIFY'\n",
    include_str!("sonar/verify.py"),
    "\nV8_CI_VERIFY\n"
);

pub struct SonarRunRequest<'a> {
    pub config: &'a SonarConfig,
    pub inputs: &'a SonarInputs,
    pub context: &'a SonarContext,
    pub policy: &'a HostPolicy,
    pub layout: &'a ExecutorLayout,
    pub options: DockerExecutionOptions,
    pub attempt: u32,
    pub redactions: RedactionSet,
    pub log: Option<ProcessLogContext>,
    pub git_executable: Option<PathBuf>,
}

#[derive(Debug)]
pub struct SonarContainerOutput {
    pub attempt: u32,
    pub exit_code: i32,
    pub metadata: Vec<u8>,
    pub log: String,
    pub transport: SonarTransport,
    pub warnings: Vec<String>,
}

pub struct SonarDockerExecutor<'a> {
    port: &'a dyn ProcessPort,
}

impl<'a> SonarDockerExecutor<'a> {
    pub fn new(port: &'a dyn ProcessPort) -> Self {
        Self { port }
    }

    pub async fn execute(
        &self,
        request: SonarRunRequest<'_>,
        cancellation: CancellationToken,
    ) -> Result<SonarContainerOutput, SonarError> {
        let mut layout = request.layout.clone();
        layout.docker_executable =
            crate::process::resolve_executable(&layout.docker_executable).map_err(error)?;
        let request = SonarRunRequest {
            layout: &layout,
            ..request
        };
        if cancellation.is_cancelled() {
            return Err(SonarError("scanner cancelled".into()));
        }
        request.inputs.verify_unchanged()?;
        self.check_merge_base(&request, cancellation.clone())
            .await?;
        let identity = resolve_docker_identity(
            self.port,
            &request.layout.docker_executable,
            request.inputs.root(),
            request
                .config
                .scanner
                .context
                .as_deref()
                .or(request.options.context.as_deref()),
            &request.config.scanner.image,
            request.options.expected_image_id.as_deref(),
            request.options.expected_endpoint.as_deref(),
            cancellation.clone(),
        )
        .await
        .map_err(error)?;
        let (transport, host_root, warning) = transport(&request, &identity)?;
        let frozen = freeze_docker_context(
            &identity,
            self.port,
            &request.layout.docker_executable,
            request.inputs.root(),
            cancellation.clone(),
        )
        .await
        .map_err(error)?;
        let redactions = request
            .redactions
            .merged(&RedactionSet::from_secrets([request.config.token.clone()]));
        let session = DockerSession {
            port: self.port,
            executable: &request.layout.docker_executable,
            cwd: request.inputs.root(),
            identity: &identity,
            frozen: &frozen,
            timeout: request.config.scanner.timeout.min(Duration::from_secs(30)),
            redactions,
            log: request.log.clone(),
        };
        let path = request.layout.run_root.join("sonar-resources.json");
        // An uncertain previous attempt must be reconciled before replacing its record.
        if path.exists() {
            let old = SonarResourceRecord::load(&path)?;
            if old.cleanup != "clean" {
                return Err(SonarError(
                    "previous scanner cleanup requires reconciliation".into(),
                ));
            }
        }
        let mut record = SonarResourceRecord {
            schema: 1,
            context: identity.context.clone(),
            endpoint: identity.endpoint.clone(),
            image_id: identity.image_id.clone(),
            nonce: uuid::Uuid::new_v4().to_string(),
            containers: vec![],
            container_ids: BTreeMap::new(),
            unconfirmed_creates: vec![],
            volumes: vec![],
            cache: None,
            phase: format!("attempt-{}", request.attempt),
            cleanup: "pending".into(),
        };
        record.save(&path)?;
        let child = cancellation.child_token();
        let result = {
            let operation = async {
                let mut mount_unavailable = false;
                let result = self
                    .run_container(
                        &session,
                        &request,
                        transport,
                        host_root.as_deref(),
                        &mut record,
                        &path,
                        child.clone(),
                        &mut mount_unavailable,
                    )
                    .await;
                if result.is_err()
                    && mount_unavailable
                    && request.config.scanner.transport == SonarTransport::Auto
                    && !child.is_cancelled()
                {
                    // No scanner was started. Retry only after every owned probe
                    // resource is confirmed removed; uncertain creates fail closed.
                    resources::cleanup(&session, &mut record, &path).await?;
                    request.inputs.verify_unchanged()?;
                    record.cleanup = "pending".into();
                    record.phase = format!("attempt-{}-copy", request.attempt);
                    record.save(&path)?;
                    let mut output = self
                        .run_container(
                            &session,
                            &request,
                            SonarTransport::Copy,
                            None,
                            &mut record,
                            &path,
                            child.clone(),
                            &mut false,
                        )
                        .await?;
                    output.warnings.push(
                        "scanner uses copy: daemon-side checkout could not be verified".into(),
                    );
                    Ok(output)
                } else {
                    result
                }
            };
            tokio::pin!(operation);
            tokio::select! {
                result = &mut operation => result,
                _ = tokio::time::sleep(request.config.scanner.timeout) => {
                    child.cancel();
                    // Let ProcessPort terminate its CLI process tree before Docker cleanup.
                    let _ = tokio::time::timeout(Duration::from_secs(10), &mut operation).await;
                    Err(SonarError("scanner execution timed out".into()))
                }
            }
        };
        resources::cleanup(&session, &mut record, &path).await?;
        let mut output = result?;
        if let Some(warning) = warning {
            output.warnings.push(warning);
        }
        Ok(output)
    }

    async fn check_merge_base(
        &self,
        request: &SonarRunRequest<'_>,
        cancellation: CancellationToken,
    ) -> Result<(), SonarError> {
        let SonarContext::PullRequest { base, .. } = request.context else {
            return Ok(());
        };
        let git = request.git_executable.as_ref().ok_or_else(|| {
            SonarError("PR analysis requires git and target ref/common ancestor".into())
        })?;
        // Fully-qualified refs cannot be interpreted as command options or revision expressions.
        if base.starts_with('-')
            || base.contains(['~', '^', ':', '\\', ' ', '\n', '\r'])
            || base.contains("..")
            || base.contains("@{")
        {
            return Err(SonarError("invalid PR target ref".into()));
        }
        let mut found = false;
        for target in [
            format!("refs/remotes/origin/{base}"),
            format!("refs/heads/{base}"),
        ] {
            let output = self
                .port
                .run(
                    crate::process::ProcessRequest {
                        executable: git.clone(),
                        args: vec!["merge-base".into(), "HEAD".into(), target.into()],
                        cwd: request.inputs.root().to_owned(),
                        env: BTreeMap::new(),
                        timeout: Duration::from_secs(20),
                        sensitivity: ProcessSensitivity::normal(request.redactions.clone()),
                        log: None,
                    },
                    cancellation.clone(),
                )
                .await
                .map_err(error)?;
            if output.status == ProcessStatus::Exited(0)
                && !output.stdout.truncated
                && !output.stdout.text.trim().is_empty()
            {
                found = true;
                break;
            }
        }
        if !found {
            return Err(SonarError(
                "PR target ref/common ancestor missing; fetch full target history before analysis"
                    .into(),
            ));
        }
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    async fn run_container(
        &self,
        session: &DockerSession<'_>,
        request: &SonarRunRequest<'_>,
        transport: SonarTransport,
        host_root: Option<&str>,
        record: &mut SonarResourceRecord,
        path: &Path,
        cancellation: CancellationToken,
        mount_unavailable: &mut bool,
    ) -> Result<SonarContainerOutput, SonarError> {
        let staging = tempfile::Builder::new().prefix("v8-ci-sonar-").tempdir()?;
        let snapshot = staging.path().join("snapshot");
        fs::create_dir(&snapshot)?;
        if transport == SonarTransport::Copy {
            request.inputs.stage_copy(&snapshot)?;
        }
        let scm = staging.path().join("scm");
        fs::create_dir(&scm)?;
        if transport == SonarTransport::Mount {
            request.inputs.stage_scm(&scm)?;
        }
        let mut checksum = String::new();
        let mut expected = String::new();
        for (relative, fingerprint) in request.inputs.manifest() {
            if relative.contains(['\n', '\r', '\\']) {
                return Err(SonarError(
                    "scanner input path contains unsupported control characters".into(),
                ));
            }
            checksum.push_str(&format!("{}  {relative}\n", fingerprint.sha256));
            expected.push_str(&format!("{relative}\n"));
        }
        fs::write(staging.path().join("inputs.sha256"), checksum)?;
        fs::write(staging.path().join("expected.list"), expected)?;
        let work = volume(session, record, path, "work", cancellation.clone()).await?;
        let source = if transport == SonarTransport::Copy {
            Some(volume(session, record, path, "source", cancellation.clone()).await?)
        } else {
            None
        };
        let scm_volume =
            if transport == SonarTransport::Mount && request.inputs.root().join(".git").is_dir() {
                Some(volume(session, record, path, "scm", cancellation.clone()).await?)
            } else {
                None
            };
        let cache = if let Some(name) = &request.config.scanner.cache_volume {
            record.cache = Some(name.clone());
            record.save(path)?;
            cache_volume(session, name, cancellation.clone()).await?;
            Some(name.as_str())
        } else {
            None
        };
        let mut mounts = vec![format!("type=volume,source={work},target={WORK}")];
        if let Some(source) = &source {
            mounts.push(format!(
                "type=volume,source={source},target=/v8-ci-sonar-source"
            ));
        }
        if let Some(scm) = &scm_volume {
            mounts.push(format!("type=volume,source={scm},target=/v8-ci-sonar-scm"));
        }
        if let Some(cache) = cache {
            mounts.push(format!(
                "type=volume,source={cache},target=/v8-ci-sonar-cache"
            ));
        }
        let init_script = "set -eu; mkdir -p /v8-ci-sonar-work/home; chown -R 1000:1000 /v8-ci-sonar-work; for p in /v8-ci-sonar-source /v8-ci-sonar-scm /v8-ci-sonar-cache; do if test -d \"$p\"; then chown -R 1000:1000 \"$p\"; fi; done";
        let helper = create(
            session,
            record,
            path,
            &mounts,
            "0:0",
            "/bin/bash",
            &["-c", init_script],
            BTreeMap::new(),
            cancellation.clone(),
        )
        .await?;
        for name in ["inputs.sha256", "expected.list"] {
            let from = staging.path().join(name);
            session
                .checked(
                    &[
                        "cp",
                        &docker_mount_source(&from).to_string_lossy(),
                        &format!("{helper}:{WORK}/{name}"),
                    ],
                    cancellation.clone(),
                )
                .await?;
        }
        if source.is_some() {
            session
                .checked(
                    &[
                        "cp",
                        &format!("{}/.", docker_mount_source(&snapshot).to_string_lossy()),
                        &format!("{helper}:/v8-ci-sonar-source/"),
                    ],
                    cancellation.clone(),
                )
                .await?;
        }
        if scm_volume.is_some() {
            session
                .checked(
                    &[
                        "cp",
                        &format!("{}/.", docker_mount_source(&scm).to_string_lossy()),
                        &format!("{helper}:/v8-ci-sonar-scm/"),
                    ],
                    cancellation.clone(),
                )
                .await?;
        }
        run_helper(session, &helper, cancellation.clone()).await?;
        let source_mount = match &source {
            Some(source) => format!("type=volume,source={source},target={ROOT},readonly"),
            None => format!(
                "type=bind,source={},target={ROOT},readonly",
                host_root.ok_or_else(|| SonarError("missing scanner host mapping".into()))?
            ),
        };
        let mut analysis_mounts = vec![
            source_mount,
            format!("type=volume,source={work},target={WORK}"),
        ];
        if transport == SonarTransport::Mount && request.inputs.masks_run_store()? {
            let hidden =
                volume(session, record, path, "hidden-output", cancellation.clone()).await?;
            analysis_mounts.push(format!(
                "type=volume,source={hidden},target={ROOT}/build/v8-ci,readonly,volume-nocopy"
            ));
        }
        if let Some(scm) = &scm_volume {
            analysis_mounts.push(format!(
                "type=volume,source={scm},target={ROOT}/.git,readonly"
            ));
        }
        if let Some(cache) = cache {
            analysis_mounts.push(format!(
                "type=volume,source={cache},target=/v8-ci-sonar-cache"
            ));
        }
        let verify = create(
            session,
            record,
            path,
            &analysis_mounts,
            "1000:1000",
            "/bin/bash",
            &["-c", VERIFY],
            BTreeMap::new(),
            cancellation.clone(),
        )
        .await
        .inspect_err(|_| {
            *mount_unavailable = transport == SonarTransport::Mount;
        })?;
        run_helper(session, &verify, cancellation.clone())
            .await
            .map_err(|_| {
                *mount_unavailable = transport == SonarTransport::Mount;
                SonarError(
                    "scanner mount/snapshot manifest verification failed; no analysis started"
                        .into(),
                )
            })?;
        request.inputs.verify_unchanged()?;
        let mut args = vec![
            format!(
                "-Dproject.settings={ROOT}/{}",
                request.inputs.properties_relative()?
            ),
            format!("-Dsonar.working.directory={WORK}/analysis"),
            format!("-Dsonar.scanner.metadataFilePath={WORK}/report-task.txt"),
            "-Dsonar.qualitygate.wait=false".into(),
            format!("-Dsonar.host.url={}", request.config.server_url),
        ];
        args.extend(request.context.arguments());
        let env = BTreeMap::from([
            (
                "SONAR_TOKEN".into(),
                request.config.token.expose_secret().into(),
            ),
            (
                "SONAR_USER_HOME".into(),
                if cache.is_some() {
                    "/v8-ci-sonar-cache"
                } else {
                    "/v8-ci-sonar-work/home"
                }
                .into(),
            ),
        ]);
        let scanner = create(
            session,
            record,
            path,
            &analysis_mounts,
            "1000:1000",
            "/opt/sonar-scanner/bin/sonar-scanner",
            &args.iter().map(String::as_str).collect::<Vec<_>>(),
            env,
            cancellation.clone(),
        )
        .await?;
        record.phase = "scanner-running".into();
        record.save(path)?;
        let output = session
            .call(
                &["start", "--attach", &scanner],
                BTreeMap::new(),
                request.config.scanner.timeout,
                cancellation.clone(),
            )
            .await?;
        let state = session
            .inspect("container", &scanner, cancellation.clone())
            .await?
            .ok_or_else(|| SonarError("scanner container vanished".into()))?;
        let exit_code = state["State"]["ExitCode"]
            .as_i64()
            .filter(|_| state["State"]["Running"] == false)
            .ok_or_else(|| SonarError("scanner terminal state unconfirmed".into()))?
            as i32;
        let log = session
            .redactions
            .redact(&format!("{}\n{}", output.stdout.text, output.stderr.text));
        if exit_code != 0 || !matches!(output.status, ProcessStatus::Exited(0)) {
            return Err(SonarError(format!(
                "scanner exited with code {exit_code}: {log}"
            )));
        }
        let metadata = staging.path().join("report-task.txt");
        session
            .checked(
                &[
                    "cp",
                    &format!("{scanner}:{WORK}/report-task.txt"),
                    &docker_mount_source(&metadata).to_string_lossy(),
                ],
                cancellation.clone(),
            )
            .await?;
        if fs::metadata(&metadata)?.len() > 64 * 1024 {
            return Err(SonarError("scanner metadata exceeds 64 KiB".into()));
        }
        request.inputs.verify_unchanged()?;
        // For a bind also verify the daemon view after scanner; client files may be a mapping.
        if transport == SonarTransport::Mount {
            run_helper(session, &verify, cancellation)
                .await
                .map_err(|_| {
                    SonarError(
                        "scanner daemon inputs changed during analysis; result discarded".into(),
                    )
                })?;
        }
        Ok(SonarContainerOutput {
            attempt: request.attempt,
            exit_code,
            metadata: fs::read(metadata)?,
            log,
            transport,
            warnings: request.inputs.warnings().to_vec(),
        })
    }

    /// Re-resolve the recorded context only if it still identifies the exact endpoint.
    /// A changed/unavailable context leaves the ownership record for an operator.
    pub async fn reconcile_sonar_resources(
        &self,
        layout: &ExecutorLayout,
        path: &Path,
    ) -> Result<(), SonarError> {
        let mut record = SonarResourceRecord::load(path)?;
        record.validate()?;
        let identity = DockerIdentity {
            context: record.context.clone(),
            endpoint: record.endpoint.clone(),
            image_id: record.image_id.clone(),
        };
        let frozen = freeze_docker_context(
            &identity,
            self.port,
            &layout.docker_executable,
            &layout.run_root,
            CancellationToken::new(),
        )
        .await
        .map_err(error)?;
        let session = DockerSession {
            port: self.port,
            executable: &layout.docker_executable,
            cwd: &layout.run_root,
            identity: &identity,
            frozen: &frozen,
            timeout: Duration::from_secs(30),
            redactions: RedactionSet::default(),
            log: None,
        };
        resources::cleanup(&session, &mut record, path).await
    }
}

fn transport(
    request: &SonarRunRequest<'_>,
    identity: &DockerIdentity,
) -> Result<(SonarTransport, Option<String>, Option<String>), SonarError> {
    if request.config.scanner.transport == SonarTransport::Copy {
        return Ok((SonarTransport::Copy, None, None));
    }
    let mapping = request.config.scanner.host_project_root.as_deref();
    if let Some(mapping) = mapping
        && !sonar_mount_permitted(&request.policy.sonar_mounts, &identity.endpoint, mapping)
    {
        return Err(SonarError(
            "scanner mount host mapping is not granted for the selected endpoint".into(),
        ));
    }
    let local =
        identity.endpoint.starts_with("unix://") || identity.endpoint.starts_with("npipe://");
    let clean = request.inputs.mount_eligible()?;
    if clean && (mapping.is_some() || local) {
        let root = mapping.map(str::to_owned).unwrap_or_else(|| {
            docker_mount_source(request.inputs.root())
                .to_string_lossy()
                .into_owned()
        });
        if root.contains([',', '\n', '\r']) {
            return Err(SonarError(
                "scanner mount path contains unsupported characters".into(),
            ));
        }
        return Ok((SonarTransport::Mount, Some(root), None));
    }
    if request.config.scanner.transport == SonarTransport::Mount {
        return Err(SonarError("scanner mount requires a clean allowed checkout and a verified daemon-side path; use copy or provide a granted host mapping".into()));
    }
    Ok((SonarTransport::Copy,None,Some("scanner uses copy: checkout is not a clean mount view or Docker endpoint has no shared path".into())))
}

struct DockerSession<'a> {
    port: &'a dyn ProcessPort,
    executable: &'a Path,
    cwd: &'a Path,
    identity: &'a DockerIdentity,
    frozen: &'a tempfile::TempDir,
    timeout: Duration,
    redactions: RedactionSet,
    log: Option<ProcessLogContext>,
}
impl DockerSession<'_> {
    async fn call(
        &self,
        args: &[&str],
        env: BTreeMap<OsString, OsString>,
        timeout: Duration,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, SonarError> {
        let mut all = vec!["--context".into(), self.identity.context.clone().into()];
        all.extend(args.iter().map(OsString::from));
        let mut request = docker_process_request(
            self.executable.to_owned(),
            all,
            self.cwd.to_owned(),
            env,
            timeout,
            ProcessSensitivity::normal(self.redactions.clone()),
        )
        .map_err(error)?;
        pin_request_config(&mut request, Some(self.frozen));
        request.log = super::actual_process_log(
            self.log.clone(),
            "sonar.docker",
            self.executable,
            &request.args,
        );
        self.port.run(request, cancellation).await.map_err(error)
    }
    async fn checked(
        &self,
        args: &[&str],
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, SonarError> {
        let out = self
            .call(args, BTreeMap::new(), self.timeout, cancellation)
            .await?;
        if out.status != ProcessStatus::Exited(0) {
            return Err(SonarError(self.redactions.redact(&format!(
                "Docker scanner operation failed: {}",
                out.stderr.text
            ))));
        }
        Ok(out)
    }
    async fn inspect(
        &self,
        kind: &str,
        name: &str,
        cancellation: CancellationToken,
    ) -> Result<Option<serde_json::Value>, SonarError> {
        // Never inspect Config.Env: a scanner container contains the token there.
        let format = if kind == "container" {
            r#"{"Id":{{json .Id}},"Config":{"Labels":{{json .Config.Labels}}},"State":{"Running":{{json .State.Running}},"ExitCode":{{json .State.ExitCode}}}}"#
        } else {
            r#"{"Name":{{json .Name}},"Labels":{{json .Labels}}}"#
        };
        let out = self
            .call(
                &[kind, "inspect", "--format", format, name],
                BTreeMap::new(),
                self.timeout,
                cancellation,
            )
            .await?;
        if out.status != ProcessStatus::Exited(0) {
            // Desktop/Engine versions also report an absent volume this way.
            // Match its exact name; unrelated "not found" failures are uncertain.
            let missing_volume = kind == "volume"
                && out.stderr.text.trim()
                    == format!("Error response from daemon: volume {name} not found");
            if out.status == ProcessStatus::Exited(1)
                && !out.stderr.truncated
                && (out.stderr.text.to_ascii_lowercase().contains("no such") || missing_volume)
            {
                return Ok(None);
            }
            return Err(SonarError("cannot inspect scanner resources".into()));
        }
        if out.stdout.truncated {
            return Err(SonarError("truncated scanner resource inspection".into()));
        }
        serde_json::from_str(&out.stdout.text)
            .map(Some)
            .map_err(|_| SonarError("invalid scanner resource inspection".into()))
    }
}

async fn volume(
    session: &DockerSession<'_>,
    record: &mut SonarResourceRecord,
    path: &Path,
    role: &str,
    cancellation: CancellationToken,
) -> Result<String, SonarError> {
    let name = format!("v8-ci-sonar-{}-{role}", record.nonce);
    record.volumes.push(name.clone());
    record.save(path)?;
    if session
        .inspect("volume", &name, cancellation.clone())
        .await?
        .is_some()
    {
        return Err(SonarError("scanner volume name collision".into()));
    }
    record.unconfirmed_creates.push(name.clone());
    record.save(path)?;
    session
        .checked(
            &[
                "volume",
                "create",
                "--label",
                &format!("{OWNER}={}", record.nonce),
                "--label",
                &format!("{SCHEMA}=1"),
                &name,
            ],
            cancellation.clone(),
        )
        .await?;
    let value = session
        .inspect("volume", &name, cancellation)
        .await?
        .ok_or_else(|| SonarError("scanner volume creation unconfirmed".into()))?;
    resources::owned(&value["Labels"], &record.nonce)?;
    record
        .unconfirmed_creates
        .retain(|pending| pending != &name);
    record.save(path)?;
    Ok(name)
}

async fn cache_volume(
    session: &DockerSession<'_>,
    name: &str,
    cancellation: CancellationToken,
) -> Result<(), SonarError> {
    if !name.starts_with("v8-ci-sonar-cache-")
        || !name
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_' | b'.'))
    {
        return Err(SonarError("invalid scanner cache namespace".into()));
    }
    use sha2::{Digest, Sha256};
    let endpoint_hash = format!("{:x}", Sha256::digest(session.identity.endpoint.as_bytes()));
    const ENDPOINT: &str = "io.v8-ci.sonar.endpoint";
    let current = session
        .inspect("volume", name, cancellation.clone())
        .await?;
    let value = if let Some(value) = current {
        value
    } else {
        session
            .checked(
                &[
                    "volume",
                    "create",
                    "--label",
                    &format!("{OWNER}=v8-ci-sonar"),
                    "--label",
                    &format!("{SCHEMA}=1"),
                    "--label",
                    &format!("{CACHE}=analyzers"),
                    "--label",
                    &format!("{ENDPOINT}={endpoint_hash}"),
                    name,
                ],
                cancellation.clone(),
            )
            .await?;
        session
            .inspect("volume", name, cancellation)
            .await?
            .ok_or_else(|| SonarError("scanner cache creation unconfirmed".into()))?
    };
    if value["Labels"][OWNER] != "v8-ci-sonar"
        || value["Labels"][SCHEMA] != "1"
        || value["Labels"][CACHE] != "analyzers"
        || value["Labels"][ENDPOINT].as_str() != Some(endpoint_hash.as_str())
    {
        return Err(SonarError(
            "foreign scanner cache refused before permission initialization".into(),
        ));
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
async fn create(
    session: &DockerSession<'_>,
    record: &mut SonarResourceRecord,
    path: &Path,
    mounts: &[String],
    user: &str,
    entrypoint: &str,
    command: &[&str],
    env: BTreeMap<OsString, OsString>,
    cancellation: CancellationToken,
) -> Result<String, SonarError> {
    let name = format!("v8-ci-sonar-{}-c{}", record.nonce, record.containers.len());
    record.containers.push(name.clone());
    record.unconfirmed_creates.push(name.clone());
    record.save(path)?;
    let mut args = vec![
        "create".to_owned(),
        "--name".into(),
        name.clone(),
        "--label".into(),
        format!("{OWNER}={}", record.nonce),
        "--label".into(),
        format!("{SCHEMA}=1"),
        "--user".into(),
        user.into(),
        "--workdir".into(),
        ROOT.into(),
        "--entrypoint".into(),
        entrypoint.into(),
    ];
    for mount in mounts {
        args.extend(["--mount".into(), mount.clone()]);
    }
    if entrypoint != "/opt/sonar-scanner/bin/sonar-scanner" {
        args.extend(["--network".into(), "none".into()]);
    }
    for key in env.keys() {
        args.extend(["--env".into(), key.to_string_lossy().into_owned()]);
    }
    args.push(session.identity.image_id.clone());
    args.extend(command.iter().map(|s| s.to_string()));
    let out = session
        .call(
            &args.iter().map(String::as_str).collect::<Vec<_>>(),
            env,
            session.timeout,
            cancellation.clone(),
        )
        .await?;
    if out.status != ProcessStatus::Exited(0) {
        if matches!(out.status, ProcessStatus::Exited(_)) {
            // A completed create rejection is distinct from a lost/timeout reply.
            record
                .unconfirmed_creates
                .retain(|pending| pending != &name);
            record.save(path)?;
        }
        return Err(SonarError("cannot create scanner container".into()));
    }
    let actual = session
        .inspect("container", &name, cancellation)
        .await?
        .ok_or_else(|| SonarError("scanner container creation unconfirmed".into()))?;
    resources::owned(&actual["Config"]["Labels"], &record.nonce)?;
    let id = actual["Id"]
        .as_str()
        .filter(|id| !id.is_empty())
        .ok_or_else(|| SonarError("scanner container ID is missing".into()))?;
    record.container_ids.insert(name.clone(), id.to_owned());
    record
        .unconfirmed_creates
        .retain(|pending| pending != &name);
    record.save(path)?;
    Ok(name)
}
async fn run_helper(
    session: &DockerSession<'_>,
    name: &str,
    cancellation: CancellationToken,
) -> Result<(), SonarError> {
    session
        .checked(&["start", "--attach", name], cancellation.clone())
        .await?;
    let value = session
        .inspect("container", name, cancellation)
        .await?
        .ok_or_else(|| SonarError("scanner helper vanished".into()))?;
    if value["State"]["Running"] != false || value["State"]["ExitCode"] != 0 {
        return Err(SonarError("scanner helper failed".into()));
    }
    Ok(())
}
fn error(value: impl std::fmt::Display) -> SonarError {
    SonarError(value.to_string())
}

/// Scanner owns its Docker resources independently of database workers.
pub(crate) fn resources_quiescent(root: &std::path::Path) -> bool {
    let path = root.join("sonar-resources.json");
    match std::fs::symlink_metadata(&path) {
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => true,
        Ok(_) => resources::SonarResourceRecord::load(&path)
            .is_ok_and(|record| record.cleanup == "clean"),
        Err(_) => false,
    }
}
