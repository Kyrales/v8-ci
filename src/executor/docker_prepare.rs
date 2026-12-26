//! Durable ownership and file exchange for the Windows Docker prepare workspace.
use super::DockerIdentity;
use super::{DockerExecutor, ExecutorContext, ExecutorError};
use crate::config::RedactionSet;
use crate::process::{ProcessOutput, ProcessSensitivity, ProcessStatus};
use crate::run_store::{RunStore, RunStoreAccess};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::io::Read;
use std::path::PathBuf;
use std::{collections::BTreeMap, ffi::OsString, path::Path, sync::Arc, time::Duration};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

fn failure(message: impl ToString) -> ExecutorError {
    ExecutorError::PrepareWorkspace(message.to_string())
}
fn store_error(error: impl ToString) -> ExecutorError {
    failure(error)
}

pub const DESKTOP_ENDPOINT: &str = "npipe:////./pipe/dockerDesktopLinuxEngine";

/// The caller OS is deliberately explicit so the scope matrix is testable on Linux.
pub fn should_use_workspace(windows: bool, docker: bool, file: bool) -> bool {
    windows && docker && file
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PrepareWorkspaceState {
    Preflight,
    Intent,
    Created,
    Exported,
    Removed,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct PreparePathMap {
    pub host: PathBuf,
    pub container: camino::Utf8PathBuf,
    pub read_only: bool,
    #[serde(default)]
    pub file: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct PrepareWorkspaceRecord {
    pub name: String,
    pub nonce: String,
    pub run_id: String,
    pub attempt: u32,
    pub docker_identity: DockerIdentity,
    pub state: PrepareWorkspaceState,
    #[serde(default)]
    pub diagnostics_exported: bool,
    #[serde(default)]
    pub redactions_fingerprint: Option<String>,
    #[serde(default)]
    pub mappings: Vec<PreparePathMap>,
}

impl PrepareWorkspaceRecord {
    pub fn intent(run_id: &str, attempt: u32, docker_identity: DockerIdentity) -> Self {
        let nonce = Uuid::new_v4().simple().to_string();
        let redactions_fingerprint = Some(RedactionSet::default().recovery_fingerprint(&nonce));
        Self {
            name: format!("v8-ci-prepare-{run_id}-{attempt}-{nonce}"),
            nonce,
            run_id: run_id.into(),
            attempt,
            docker_identity,
            state: PrepareWorkspaceState::Intent,
            diagnostics_exported: false,
            redactions_fingerprint,
            mappings: Vec::new(),
        }
    }
    pub fn is_pending(&self) -> bool {
        self.state != PrepareWorkspaceState::Removed
    }
}

#[derive(Clone)]
pub struct DockerPrepareWorkspace {
    pub(crate) record: PrepareWorkspaceRecord,
    pub(crate) run_root: PathBuf,
    redactions: RedactionSet,
    pub(crate) frozen_layers: Option<Arc<crate::runner::FrozenProjectLayers>>,
    log: Option<crate::process::ProcessLogContext>,
}

impl DockerPrepareWorkspace {
    async fn operation(
        &self,
        name: &str,
        started: Option<std::time::Instant>,
    ) -> Result<(), ExecutorError> {
        if let Some(log) = &self.log {
            let message = match started {
                Some(started) => format!(
                    "{name}: завершено; длительность={} мс",
                    started.elapsed().as_millis()
                ),
                None => format!("{name}: начало"),
            };
            log.stage
                .message("ПОДГОТОВКА", message)
                .await
                .map_err(failure)?;
        }
        Ok(())
    }

    pub(crate) fn process_log(&self) -> Option<crate::process::ProcessLogContext> {
        self.log.clone()
    }

    pub(crate) fn begin_process(&self, name: &str, step: &str) -> Result<(), ExecutorError> {
        let root = self.exchange_root();
        ensure_safe_destination(&self.run_root, &root)?;
        std::fs::create_dir_all(&root).map_err(failure)?;
        let path = root.join("process-intent.json");
        if path.exists() {
            return Err(failure("previous process intent requires reconciliation"));
        }
        let observed = root.join("process-observed");
        if observed.exists() {
            std::fs::remove_file(observed).map_err(failure)?;
        }
        let bytes = serde_json::to_vec(&(name, step)).map_err(failure)?;
        use std::io::Write;
        let mut file = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&path)
            .map_err(failure)?;
        file.write_all(&bytes).map_err(failure)?;
        file.sync_all().map_err(failure)
    }

    pub(crate) fn end_process(&self) -> Result<(), ExecutorError> {
        std::fs::remove_file(self.exchange_root().join("process-intent.json")).map_err(failure)
    }

    pub(crate) fn acknowledge_process(&self) -> Result<(), ExecutorError> {
        let path = self.exchange_root().join("process-intent.json");
        let bytes = std::fs::read(path).map_err(failure)?;
        use std::io::Write;
        let mut file = std::fs::File::create(self.exchange_root().join("process-observed"))
            .map_err(failure)?;
        file.write_all(&bytes).map_err(failure)?;
        file.sync_all().map_err(failure)
    }

    pub(crate) async fn complete_process(
        &self,
        executor: &DockerExecutor<'_>,
    ) -> Result<(), ExecutorError> {
        self.acknowledge_process()?;
        self.recover_process(executor).await
    }

    async fn recover_process(&self, executor: &DockerExecutor<'_>) -> Result<(), ExecutorError> {
        let path = self.exchange_root().join("process-intent.json");
        let bytes = match std::fs::read(&path) {
            Ok(bytes) => bytes,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(failure(e)),
        };
        let (name, step): (String, String) = serde_json::from_slice(&bytes).map_err(failure)?;
        if !name.starts_with("v8-ci-")
            || name
                .bytes()
                .chain(step.bytes())
                .any(|b| !(b.is_ascii_alphanumeric() || b"-_.".contains(&b)))
        {
            return Err(failure("invalid process journal"));
        }
        let ExecutorContext::Docker(scoped) = self.scoped_executor(executor) else {
            unreachable!()
        };
        // A successful CLI response or a durably observed owned container
        // closes the late-create window. Only then can absence prove completion.
        let observed = std::fs::read(self.exchange_root().join("process-observed"))
            .is_ok_and(|observed| observed == bytes);
        if observed {
            let listed = executor
                .docker_control(
                    &[
                        "ps",
                        "--all",
                        "--no-trunc",
                        "--filter",
                        &format!("name=^/{name}$"),
                        "--format",
                        "{{.ID}}",
                    ],
                    None,
                )
                .await?;
            if listed.status != ProcessStatus::Exited(0) || listed.stdout.truncated {
                return Err(failure("process inventory unavailable"));
            }
            if listed.stdout.text.trim().is_empty() {
                return self.end_process();
            }
        }
        scoped.cleanup(&name, &step, None).await?;
        self.end_process()
    }
    pub async fn freeze_project(
        &mut self,
        executor: &DockerExecutor<'_>,
        primary: &Path,
        cancellation: CancellationToken,
    ) -> Result<
        (
            crate::infobase::bsp::SourceFormat,
            crate::infobase::bsp::BspMode,
        ),
        ExecutorError,
    > {
        let relative = primary
            .strip_prefix(&self.record.mappings[0].host)
            .map_err(failure)?
            .to_str()
            .ok_or_else(|| failure("non UTF-8 config"))?
            .replace('\\', "/");
        safe_relative(&relative)?;
        self.helper(
            executor,
            r#"cp -- "/volume/m0/$1" /exchange/frozen-primary
rm -f /exchange/frozen-local
local="/volume/m0/$(dirname -- "$1")/v8project.local.yaml"
if [ -f "$local" ]; then cp -- "$local" /exchange/frozen-local; fi
"#,
            &[relative.into()],
            true,
            cancellation.clone(),
        )
        .await?;
        let root = self.exchange_root();
        self.frozen_layers = Some(Arc::new(crate::runner::FrozenProjectLayers {
            primary: primary.to_path_buf(),
            primary_yaml: std::fs::read(root.join("frozen-primary")).map_err(failure)?,
            local_yaml: match std::fs::read(root.join("frozen-local")) {
                Ok(bytes) => Some(bytes),
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
                Err(e) => return Err(failure(e)),
            },
        }));
        let layers = self
            .frozen_layers
            .as_ref()
            .ok_or_else(|| failure("frozen project unavailable"))?;
        let layout = crate::runner::ProjectSourceLayout::from_layers(
            &layers.primary,
            &layers.primary_yaml,
            layers.local_yaml.as_deref(),
        )
        .map_err(failure)?;
        let module = match layout.format {
            crate::infobase::bsp::SourceFormat::Designer => {
                "CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl"
            }
            crate::infobase::bsp::SourceFormat::Edt => {
                "src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl"
            }
        };
        let module = layout.configuration_path.join(module);
        let (index, mapping) = self
            .record
            .mappings
            .iter()
            .enumerate()
            .filter(|(_, mapping)| {
                mapping.read_only && !mapping.file && module.starts_with(&mapping.host)
            })
            .max_by_key(|(_, mapping)| mapping.host.components().count())
            .ok_or_else(|| failure("configuration source outside snapshot mappings"))?;
        let relative_module = module
            .strip_prefix(&mapping.host)
            .map_err(failure)?
            .to_str()
            .ok_or_else(|| failure("non UTF-8 configuration source"))?
            .replace('\\', "/");
        safe_relative(&relative_module)?;
        self.helper(executor,
            r#"if [ -f "$1" ]; then printf bsp > /exchange/bsp; else printf plain > /exchange/bsp; fi"#,
            &[format!("/volume/m{index}/{relative_module}").into()], true, cancellation).await?;
        let bsp = std::fs::read(root.join("bsp")).map_err(failure)? == b"bsp";
        for name in ["frozen-primary", "frozen-local"] {
            let _ = std::fs::remove_file(root.join(name));
        }
        Ok((
            layout.format,
            if bsp {
                crate::infobase::bsp::BspMode::Bsp
            } else {
                crate::infobase::bsp::BspMode::Plain
            },
        ))
    }
    async fn preflight_inputs(
        &self,
        cancellation: CancellationToken,
        primary: Option<&Path>,
        additional_inputs: &[PathBuf],
    ) -> Result<(), ExecutorError> {
        std::fs::create_dir_all(self.exchange_root()).map_err(failure)?;
        for (index, mapping) in self
            .record
            .mappings
            .iter()
            .enumerate()
            .filter(|(_, m)| m.read_only)
        {
            let excluded = self
                .run_root
                .parent()
                .filter(|root| root.file_name().is_some_and(|n| n == "v8-ci"))
                .unwrap_or(&self.run_root);
            let excluded = vec![excluded.to_path_buf()];
            let mut output = None;
            let mut preserved = Vec::new();
            if index == 0 {
                let default_primary = mapping.host.join("v8project.yaml");
                if let Some(primary) = primary.or_else(|| {
                    default_primary
                        .is_file()
                        .then_some(default_primary.as_path())
                }) {
                    let (work, inputs) =
                        crate::runner::effective::snapshot_paths(primary).map_err(failure)?;
                    output = Some(work);
                    preserved = inputs;
                    preserved.extend(additional_inputs.iter().cloned());
                }
            }
            let root = mapping.host.clone();
            let token = cancellation.clone();
            let files = tokio::task::spawn_blocking(move || {
                snapshot_inventory_with_inputs(
                    &root,
                    &excluded,
                    output.as_deref(),
                    &preserved,
                    &token,
                    false,
                )
            })
            .await
            .map_err(failure)??;
            write_inventory(&self.exchange_root(), index, &files)?;
        }
        Ok(())
    }

    async fn snapshot_inputs(
        &self,
        executor: &DockerExecutor<'_>,
        cancellation: CancellationToken,
    ) -> Result<(), ExecutorError> {
        self.helper(
            executor,
            "mkdir -p /volume/m1",
            &[],
            true,
            cancellation.clone(),
        )
        .await?;
        for (index, mapping) in self
            .record
            .mappings
            .iter()
            .enumerate()
            .filter(|(_, m)| m.read_only)
        {
            if mapping.file {
                let expected_size = std::fs::metadata(&mapping.host).map_err(failure)?.len();
                self.input_helper(
                    executor,
                    "cp -- \"$1\" \"$2\"; test \"$(stat -c %s -- \"$2\")\" = \"$3\"",
                    &[
                        format!("/input{index}").into(),
                        format!("/volume/m{index}").into(),
                        expected_size.to_string().into(),
                    ],
                    true,
                    cancellation.clone(),
                )
                .await?;
                continue;
            }
            self.input_helper(
                executor,
                r#"mkdir -p "$2"
tar -C "$1" --null --verbatim-files-from -T "$3" -cf /volume/input.tar
tar -C "$2" -xf /volume/input.tar
rm /volume/input.tar
"#,
                &[
                    format!("/input{index}").into(),
                    format!("/volume/m{index}").into(),
                    format!("/exchange/input-{index}.files").into(),
                ],
                true,
                cancellation.clone(),
            )
            .await?;
        }
        Ok(())
    }

    pub(crate) async fn sync_private_inputs(
        &self,
        executor: &DockerExecutor<'_>,
        cancellation: CancellationToken,
    ) -> Result<(), ExecutorError> {
        let private_guard = tempfile::Builder::new()
            .prefix("private-")
            .tempdir_in(self.exchange_root())
            .map_err(failure)?;
        let private = private_guard.path();
        // Only config inputs created by EffectiveConfigBuilder, never a reverse
        // synchronization of the whole host run tree over EDT's newer outputs.
        let mut files = BTreeMap::new();
        collect_files(
            &self.run_root.join("steps/v8-prepare"),
            &self.run_root,
            &mut files,
            &|path| {
                path.components().any(|c| c.as_os_str() == "private")
                    && path.file_name().is_some_and(|n| {
                        n == "effective.yaml"
                            || n == "v8project.local.yaml"
                            || n == "va-params.json"
                    })
            },
            &|_| true,
            &cancellation,
            false,
        )?;
        for relative in files.keys() {
            let target = private.join(relative);
            if let Some(parent) = target.parent() {
                std::fs::create_dir_all(parent).map_err(failure)?;
            }
            std::fs::copy(self.run_root.join(relative), target).map_err(failure)?;
        }
        self.helper(
            executor,
            "cp -a -- \"$1/.\" /volume/m1/",
            &[format!(
                "/exchange/{}",
                private
                    .file_name()
                    .ok_or_else(|| failure("private input directory"))?
                    .to_string_lossy()
            )
            .into()],
            true,
            cancellation,
        )
        .await?;
        Ok(())
    }

    pub(crate) async fn sync_diagnostics(
        &self,
        executor: &DockerExecutor<'_>,
    ) -> Result<(), ExecutorError> {
        self.quiesce(executor).await?;
        // No inputs or runner commands can execute before Created is persisted.
        if self.record.state == PrepareWorkspaceState::Intent {
            return Ok(());
        }
        // Enumerate rather than import a fixed runner log list. The manifest is a
        // file, so ProcessPort's stdout capture limit cannot truncate diagnostics.
        self.helper(executor, r#"rm -rf /exchange/diagnostics
mkdir -p /exchange/diagnostics
: > /exchange/diagnostics.sha256
if test ! -e /volume/m1 && test ! -L /volume/m1; then exit 0; fi
test ! -L /volume/m1
cd /volume/m1
find . -type f -print0 | while IFS= read -r -d '' file; do
 case "$file" in
  */ibcmd-data/session-data/*) continue ;;
  *.log|*.log.*|*/logs/*|*/diagnostics/*|*/technology/*|*/result.exit|*/1cedtcli*|*/platform.out*|*/platform.stderr*)
   if [ "$(stat -c %h -- "$file")" != 1 ]; then exit 31; fi
   sha256sum --zero -- "$file" >> /exchange/diagnostics.sha256
   cp --parents -- "$file" /exchange/diagnostics/ ;;
 esac
done

"#, &[], true, CancellationToken::new()).await?;
        self.receive_files("diagnostics", "diagnostics.sha256", &self.redactions)?;
        Ok(())
    }

    fn receive_files(
        &self,
        directory: &str,
        manifest: &str,
        redactions: &RedactionSet,
    ) -> Result<(), ExecutorError> {
        let root = self.exchange_root().join(directory);
        let expected = read_checksum_manifest(&self.exchange_root().join(manifest))?;
        let actual = snapshot_inventory(&root, &[])?;
        if expected.len() != actual.len()
            || expected
                .iter()
                .any(|(path, hash)| actual.get(path).is_none_or(|entry| &entry.sha256 != hash))
        {
            return Err(failure("export manifest mismatch; workspace retained"));
        }
        for path in expected.keys() {
            let relative = safe_relative(path)?;
            let target = self.run_root.join(relative);
            ensure_safe_destination(&self.run_root, &target)?;
            let parent = target
                .parent()
                .ok_or_else(|| failure("missing output parent"))?;
            std::fs::create_dir_all(parent).map_err(failure)?;
            if directory == "database" {
                std::fs::copy(root.join(relative), &target).map_err(failure)?;
            } else {
                copy_redacted(&root.join(relative), &target, redactions)?;
            }
        }
        Ok(())
    }

    pub(crate) async fn export_database(
        &self,
        executor: &DockerExecutor<'_>,
        database: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ExecutorError> {
        let started = std::time::Instant::now();
        self.operation("Экспорт и проверка базы", None).await?;
        self.quiesce(executor).await?;
        let relative = database.strip_prefix(&self.run_root).map_err(failure)?;
        let path = relative
            .to_str()
            .ok_or_else(|| failure("non UTF-8 database path"))?
            .replace('\\', "/");
        safe_relative(&path)?;
        self.helper(
            executor,
            r#"test -f "/volume/m1/$1"
test ! -L "/volume/m1/$1"
test "$(stat -c %h -- "/volume/m1/$1")" = 1
mkdir -p /exchange/database
cd /volume/m1
sha256sum --zero -- "$1" > /exchange/database.sha256
cp --parents -- "$1" /exchange/database/
"#,
            &[path.into()],
            true,
            cancellation,
        )
        .await?;
        let result = self.receive_files("database", "database.sha256", &RedactionSet::default());
        let exported = self.exchange_root().join("database");
        ensure_safe_destination(&self.run_root, &exported)?;
        std::fs::remove_dir_all(exported).map_err(failure)?;
        result?;
        self.operation("Экспорт и проверка базы", Some(started))
            .await
    }
    pub async fn create(
        executor: &DockerExecutor<'_>,
        store: &mut RunStore,
        attempt: u32,
        cancellation: CancellationToken,
    ) -> Result<Self, ExecutorError> {
        Self::create_logged(executor, store, attempt, cancellation, None, None, &[]).await
    }

    pub(crate) async fn create_logged(
        executor: &DockerExecutor<'_>,
        store: &mut RunStore,
        attempt: u32,
        cancellation: CancellationToken,
        log: Option<crate::process::ProcessLogContext>,
        primary: Option<&Path>,
        additional_inputs: &[PathBuf],
    ) -> Result<Self, ExecutorError> {
        Self::create_logged_shared(
            executor,
            &mut RunStoreAccess::new(store),
            attempt,
            cancellation,
            log,
            primary,
            additional_inputs,
        )
        .await
    }

    pub(crate) async fn create_logged_shared(
        executor: &DockerExecutor<'_>,
        store: &mut RunStoreAccess<'_>,
        attempt: u32,
        cancellation: CancellationToken,
        log: Option<crate::process::ProcessLogContext>,
        primary: Option<&Path>,
        additional_inputs: &[PathBuf],
    ) -> Result<Self, ExecutorError> {
        let identity = executor
            .docker_identity()
            .ok_or(ExecutorError::MissingDockerIdentity)?;
        if identity.endpoint != DESKTOP_ENDPOINT {
            return Err(failure("requires local Docker Desktop Linux Engine"));
        }
        executor.verify_endpoint(cancellation.clone()).await?;
        let os = executor
            .docker_prepare_control(&["info", "--format", "{{.OSType}}"], log.clone())
            .await?;
        if os.status != ProcessStatus::Exited(0)
            || os.stdout.truncated
            || os.stdout.text.trim() != "linux"
        {
            return Err(failure("requires Docker OSType=linux"));
        }
        if store
            .with(|store| store.prepare_workspace().cloned())
            .is_some_and(|record| record.is_pending())
        {
            return Err(failure("previous prepare workspace still requires cleanup"));
        }
        let mut record =
            PrepareWorkspaceRecord::intent(&executor.layout.run_id, attempt, identity.clone());
        record.redactions_fingerprint = Some(
            store
                .with(|store| store.redactions())
                .recovery_fingerprint(&record.nonce),
        );
        record.mappings.push(PreparePathMap {
            host: executor.layout.project_root.clone(),
            container: "/workspace".into(),
            read_only: true,
            file: false,
        });
        record.mappings.push(PreparePathMap {
            host: executor.layout.run_root.clone(),
            container: "/v8-ci-run".into(),
            read_only: false,
            file: false,
        });
        for mount in &executor.mounts {
            record.mappings.push(PreparePathMap {
                host: mount.source.clone(),
                container: mount.target.clone(),
                read_only: mount.read_only,
                file: mount.source.is_file(),
            });
        }
        let mut workspace = Self {
            record,
            run_root: store.root().to_path_buf(),
            redactions: store.with(|store| store.redactions()),
            frozen_layers: None,
            log,
        };
        let started = std::time::Instant::now();
        workspace.operation("Проверка входных файлов", None).await?;
        // A preflight record owns helper processes but is not a volume-create intent.
        workspace.record.state = PrepareWorkspaceState::Preflight;
        store
            .with(|store| store.write_prepare_workspace(workspace.record.clone()))
            .map_err(store_error)?;
        if let Err(primary) = workspace
            .preflight_inputs(cancellation.clone(), primary, additional_inputs)
            .await
        {
            if let Err(cleanup) = Self::reconcile_logged_shared(executor, store, None).await {
                return Err(ExecutorError::CleanupAfterFailure {
                    primary: Box::new(primary),
                    cleanup: Box::new(cleanup),
                });
            }
            return Err(primary);
        }
        workspace
            .operation("Проверка входных файлов", Some(started))
            .await?;
        let started = std::time::Instant::now();
        workspace
            .operation("Создание Docker workspace", None)
            .await?;
        workspace.record.state = PrepareWorkspaceState::Intent;
        store
            .with(|store| store.write_prepare_workspace(workspace.record.clone()))
            .map_err(store_error)?;
        let name = &workspace.record.name;
        let output = executor
            .docker_prepare_control(
                &[
                    "volume",
                    "create",
                    "--label",
                    &format!("v8-ci.run={}", workspace.record.run_id),
                    "--label",
                    "v8-ci.step=v8.prepare",
                    "--label",
                    &format!("v8-ci.nonce={}", workspace.record.nonce),
                    name,
                ],
                workspace.log.clone(),
            )
            .await?;
        if output.status != ProcessStatus::Exited(0)
            || output.stdout.truncated
            || output.stdout.text.trim() != name
        {
            return Err(failure(
                "volume creation uncertain; durable intent retained",
            ));
        }
        workspace.verify_volume(executor).await?;
        workspace.record.state = PrepareWorkspaceState::Created;
        store
            .with(|store| store.write_prepare_workspace(workspace.record.clone()))
            .map_err(store_error)?;
        workspace
            .operation("Создание Docker workspace", Some(started))
            .await?;
        let started = std::time::Instant::now();
        workspace
            .operation("Копирование и проверка входов", None)
            .await?;
        workspace.snapshot_inputs(executor, cancellation).await?;
        workspace
            .operation("Копирование и проверка входов", Some(started))
            .await?;
        Ok(workspace)
    }

    pub fn scoped_executor<'a>(&self, executor: &DockerExecutor<'a>) -> ExecutorContext<'a> {
        let mut scoped = executor.clone();
        scoped.prepare_workspace = Some(Arc::new(self.clone()));
        ExecutorContext::Docker(scoped)
    }

    pub(crate) fn mount_args(&self) -> Vec<OsString> {
        let mut args = vec![OsString::from("--pull=never")];
        for (index, mapping) in self.record.mappings.iter().enumerate() {
            if index > 1 && !mapping.read_only {
                super::docker::push_mount(
                    &mut args,
                    &mapping.host,
                    mapping.container.as_str(),
                    false,
                );
            } else {
                args.extend([
                    OsString::from("--mount"),
                    OsString::from(format!(
                        "type=volume,src={},dst={},volume-subpath=m{index}{}",
                        self.record.name,
                        mapping.container,
                        if mapping.read_only { ",readonly" } else { "" }
                    )),
                ]);
            }
        }
        args.extend([
            "--label".into(),
            format!("v8-ci.nonce={}", self.record.nonce).into(),
        ]);
        args
    }

    async fn verify_volume(&self, executor: &DockerExecutor<'_>) -> Result<(), ExecutorError> {
        if executor.docker_identity() != Some(&self.record.docker_identity) {
            return Err(ExecutorError::DockerEndpointMismatch);
        }
        executor.verify_endpoint(CancellationToken::new()).await?;
        let output = executor.docker_prepare_control(&["volume", "inspect", "--format",
            "{{ index .Labels \"v8-ci.run\" }}|{{ index .Labels \"v8-ci.step\" }}|{{ index .Labels \"v8-ci.nonce\" }}", &self.record.name], self.log.clone()).await?;
        let expected = format!("{}|v8.prepare|{}", self.record.run_id, self.record.nonce);
        if output.status != ProcessStatus::Exited(0)
            || output.stdout.truncated
            || output.stdout.text.trim() != expected
        {
            return Err(failure("volume ownership could not be verified"));
        }
        Ok(())
    }

    /// No command still using the workspace may race export or deletion.
    async fn quiesce(&self, executor: &DockerExecutor<'_>) -> Result<(), ExecutorError> {
        let output = executor
            .docker_control(
                &[
                    "ps",
                    "-a",
                    "--no-trunc",
                    "--filter",
                    &format!("volume={}", self.record.name),
                    "--format",
                    "{{.ID}}",
                ],
                None,
            )
            .await?;
        if output.status != ProcessStatus::Exited(0) || output.stdout.truncated {
            return Err(failure("container inventory unavailable"));
        }
        for id in output.stdout.text.lines().filter(|line| !line.is_empty()) {
            if id.len() != 64 || !id.bytes().all(|b| b.is_ascii_hexdigit()) {
                return Err(failure("invalid container identity"));
            }
            let inspect = executor.docker_control(&["inspect", "--format", "{{ index .Config.Labels \"v8-ci.run\" }}|{{ index .Config.Labels \"v8-ci.nonce\" }}", id], None).await?;
            if inspect.status != ProcessStatus::Exited(0)
                || inspect.stdout.truncated
                || inspect.stdout.text.trim()
                    != format!("{}|{}", self.record.run_id, self.record.nonce)
            {
                return Err(failure("foreign container attached to prepare volume"));
            }
            let removed = executor.docker_control(&["rm", "-f", id], None).await?;
            if removed.status != ProcessStatus::Exited(0) {
                return Err(failure("prepare container did not stop"));
            }
        }
        let check = executor
            .docker_control(
                &[
                    "ps",
                    "-a",
                    "--filter",
                    &format!("volume={}", self.record.name),
                    "--format",
                    "{{.ID}}",
                ],
                None,
            )
            .await?;
        if check.status != ProcessStatus::Exited(0)
            || check.stdout.truncated
            || !check.stdout.text.trim().is_empty()
        {
            return Err(failure("workspace is not quiescent"));
        }
        Ok(())
    }

    pub async fn reconcile(
        executor: &DockerExecutor<'_>,
        store: &mut RunStore,
    ) -> Result<(), ExecutorError> {
        Self::reconcile_logged(executor, store, None).await
    }

    pub(crate) async fn reconcile_logged(
        executor: &DockerExecutor<'_>,
        store: &mut RunStore,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        Self::reconcile_logged_shared(executor, &mut RunStoreAccess::new(store), log).await
    }

    pub(crate) async fn reconcile_logged_shared(
        executor: &DockerExecutor<'_>,
        store: &mut RunStoreAccess<'_>,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        let Some(record) = store
            .with(|store| store.prepare_workspace().cloned())
            .filter(|r| r.is_pending())
        else {
            return Ok(());
        };
        if record.redactions_fingerprint.as_deref()
            != Some(
                store
                    .with(|store| store.redactions())
                    .recovery_fingerprint(&record.nonce)
                    .as_str(),
            )
        {
            return Err(failure(
                "prepare diagnostic secrets changed or cannot be verified; restore original configuration and credentials before cleanup",
            ));
        }
        let mut workspace = Self {
            record,
            run_root: store.root().to_path_buf(),
            redactions: store.with(|store| store.redactions()),
            frozen_layers: None,
            log,
        };
        let started = std::time::Instant::now();
        workspace
            .operation("Экспорт журналов и очистка workspace", None)
            .await?;
        if executor.docker_identity() != Some(&workspace.record.docker_identity) {
            return Err(ExecutorError::DockerEndpointMismatch);
        }
        executor.verify_endpoint(CancellationToken::new()).await?;
        workspace.recover_process(executor).await?;
        if workspace.record.state == PrepareWorkspaceState::Preflight {
            workspace.record.state = PrepareWorkspaceState::Removed;
            return store
                .with(|store| store.write_prepare_workspace(workspace.record))
                .map_err(store_error);
        }
        let deadline = tokio::time::Instant::now() + Duration::from_secs(30);
        loop {
            let listed = executor
                .docker_control(
                    &[
                        "volume",
                        "ls",
                        "--filter",
                        &format!("name={}", workspace.record.name),
                        "--format",
                        "{{.Name}}",
                    ],
                    None,
                )
                .await?;
            if listed.status != ProcessStatus::Exited(0) || listed.stdout.truncated {
                return Err(failure("volume inventory unavailable"));
            }
            if listed
                .stdout
                .text
                .lines()
                .any(|name| name == workspace.record.name)
            {
                break;
            }
            if workspace.record.state == PrepareWorkspaceState::Exported
                && workspace.record.diagnostics_exported
            {
                workspace.record.state = PrepareWorkspaceState::Removed;
                return store
                    .with(|store| store.write_prepare_workspace(workspace.record))
                    .map_err(store_error);
            }
            if workspace.record.state == PrepareWorkspaceState::Created {
                let message = "created prepare volume is missing; unexported diagnostics were lost";
                store
                    .with(|store| {
                        store.record_error(Some("v8.prepare"), "prepare.workspace-missing", message)
                    })
                    .map_err(store_error)?;
                workspace.record.state = PrepareWorkspaceState::Removed;
                store
                    .with(|store| store.write_prepare_workspace(workspace.record))
                    .map_err(store_error)?;
                return Err(failure(message));
            }
            if workspace.record.state != PrepareWorkspaceState::Intent
                || tokio::time::Instant::now() >= deadline
            {
                return Err(failure(
                    "volume creation/removal uncertain; workspace record retained",
                ));
            }
            tokio::time::sleep(Duration::from_millis(250)).await;
        }
        workspace.verify_volume(executor).await?;
        workspace.quiesce(executor).await?;
        workspace.sync_diagnostics(executor).await?;
        workspace.record.diagnostics_exported = true;
        workspace.record.state = PrepareWorkspaceState::Exported;
        store
            .with(|store| store.write_prepare_workspace(workspace.record.clone()))
            .map_err(store_error)?;
        let output = executor
            .docker_control(&["volume", "rm", &workspace.record.name], None)
            .await?;
        if output.status != ProcessStatus::Exited(0) {
            return Err(failure("volume removal failed"));
        }
        let output = executor
            .docker_control(
                &[
                    "volume",
                    "ls",
                    "--filter",
                    &format!("name={}", workspace.record.name),
                    "--format",
                    "{{.Name}}",
                ],
                None,
            )
            .await?;
        if output.status != ProcessStatus::Exited(0)
            || output.stdout.truncated
            || !output.stdout.text.trim().is_empty()
        {
            return Err(failure("volume removal not confirmed"));
        }
        workspace.record.state = PrepareWorkspaceState::Removed;
        store
            .with(|store| store.write_prepare_workspace(workspace.record.clone()))
            .map_err(store_error)?;
        let exchange = workspace.exchange_root();
        ensure_safe_destination(store.root(), &exchange)?;
        if exchange.exists() {
            std::fs::remove_dir_all(exchange).map_err(failure)?;
        }
        workspace
            .operation("Экспорт журналов и очистка workspace", Some(started))
            .await?;
        Ok(())
    }

    // Helpers use the same immutable image, frozen Docker context, ProcessPort and
    // bounded ownership-aware container cleanup as ordinary Docker commands.
    pub(crate) async fn helper(
        &self,
        executor: &DockerExecutor<'_>,
        script: &str,
        argv: &[OsString],
        volume: bool,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        Box::pin(self.helper_internal(executor, script, argv, volume, false, cancellation)).await
    }

    async fn input_helper(
        &self,
        executor: &DockerExecutor<'_>,
        script: &str,
        argv: &[OsString],
        volume: bool,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        Box::pin(self.helper_internal(executor, script, argv, volume, true, cancellation)).await
    }

    async fn helper_internal(
        &self,
        executor: &DockerExecutor<'_>,
        script: &str,
        argv: &[OsString],
        volume: bool,
        inputs: bool,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        executor.verify_endpoint(cancellation.clone()).await?;
        if volume {
            self.verify_volume(executor).await?;
        }
        let name = format!("{}-helper", self.record.name);
        let mut args: Vec<OsString> = [
            "run",
            "--pull=never",
            "--name",
            &name,
            "--label",
            &format!("v8-ci.run={}", self.record.run_id),
            "--label",
            "v8-ci.step=v8.prepare",
            "--label",
            &format!("v8-ci.nonce={}", self.record.nonce),
        ]
        .into_iter()
        .map(OsString::from)
        .collect();
        let exchange = self.exchange_root();
        std::fs::create_dir_all(&exchange).map_err(failure)?;
        super::docker::push_mount(&mut args, &exchange, "/exchange", false);
        if volume {
            args.extend([
                "--volume".into(),
                format!("{}:/volume:rw", self.record.name).into(),
            ]);
        }
        for (index, mapping) in self.record.mappings.iter().enumerate() {
            if inputs && mapping.read_only {
                super::docker::push_mount(
                    &mut args,
                    &mapping.host,
                    &format!("/input{index}"),
                    true,
                );
            }
        }
        args.extend([
            "--entrypoint".into(),
            "/bin/bash".into(),
            self.record.docker_identity.image_id.clone().into(),
            "-euo".into(),
            "pipefail".into(),
            "-c".into(),
            script.into(),
            "prepare-helper".into(),
        ]);
        args.extend_from_slice(argv);
        super::docker::prefix_context(&mut args, Some(&self.record.docker_identity));
        let mut request = super::docker::docker_process_request(
            executor.layout.docker_executable.clone(),
            args,
            executor.layout.project_root.clone(),
            BTreeMap::new(),
            Duration::from_secs(600),
            ProcessSensitivity::sensitive(self.redactions.clone()),
        )?;
        super::docker::pin_request_config(&mut request, executor.frozen_context.as_deref());
        self.begin_process(&name, "v8.prepare")?;
        let result = executor.port.run(request, cancellation).await;
        match result {
            Ok(output) => {
                self.complete_process(executor).await?;
                if output.status == ProcessStatus::Exited(0) {
                    Ok(output)
                } else {
                    Err(failure(format!(
                        "workspace helper failed ({:?}): {}",
                        output.status,
                        self.redactions.redact(&output.stderr.text)
                    )))
                }
            }
            Err(error) => {
                if super::docker::process_may_have_started(&error) {
                    let ExecutorContext::Docker(scoped) = self.scoped_executor(executor) else {
                        unreachable!()
                    };
                    scoped.cleanup(&name, "v8.prepare", None).await?;
                }
                self.end_process()?;
                Err(ExecutorError::Process(error))
            }
        }
    }

    pub(crate) fn exchange_root(&self) -> PathBuf {
        self.run_root.join(".docker-prepare")
    }
}

fn copy_redacted(
    source: &Path,
    target: &Path,
    redactions: &RedactionSet,
) -> Result<(), ExecutorError> {
    use std::io::Write;
    let mut input = std::fs::File::open(source).map_err(failure)?;
    let mut output = std::fs::File::create(target).map_err(failure)?;
    let mut redactor = crate::stage_log::StreamingRedactor::new(redactions.clone());
    let mut buffer = [0u8; 64 * 1024];
    loop {
        let count = input.read(&mut buffer).map_err(failure)?;
        if count == 0 {
            break;
        }
        output
            .write_all(redactor.push(&buffer[..count]).as_bytes())
            .map_err(failure)?;
    }
    output
        .write_all(redactor.finish().as_bytes())
        .map_err(failure)?;
    output.sync_all().map_err(failure)
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct FileFingerprint {
    pub size: u64,
    pub sha256: String,
}

/// Reuse the input walker and link checks with a consumer-specific inclusion rule.
pub(crate) fn snapshot_inventory_filtered(
    root: &Path,
    include: &dyn Fn(&Path) -> bool,
) -> Result<BTreeMap<String, FileFingerprint>, ExecutorError> {
    reject_link(root, &std::fs::symlink_metadata(root).map_err(failure)?)?;
    let root = super::canonical(root)?;
    let anchor = if root.is_file() {
        root.parent()
            .ok_or_else(|| failure("missing input parent"))?
    } else {
        &root
    };
    let mut files = BTreeMap::new();
    collect_files(
        &root,
        anchor,
        &mut files,
        include,
        include,
        &CancellationToken::new(),
        true,
    )?;
    Ok(files)
}

pub fn snapshot_inventory(
    root: &Path,
    excluded: &[PathBuf],
) -> Result<BTreeMap<String, FileFingerprint>, ExecutorError> {
    snapshot_inventory_with_inputs(root, excluded, None, &[], &CancellationToken::new(), true)
}

fn snapshot_inventory_with_inputs(
    root: &Path,
    excluded: &[PathBuf],
    output: Option<&Path>,
    preserved: &[PathBuf],
    cancellation: &CancellationToken,
    hash_contents: bool,
) -> Result<BTreeMap<String, FileFingerprint>, ExecutorError> {
    reject_link(root, &std::fs::symlink_metadata(root).map_err(failure)?)?;
    let root = super::canonical(root)?;
    let excluded = excluded
        .iter()
        .map(|p| super::canonical(p))
        .collect::<Result<Vec<_>, _>>()?;
    let output = output.map(super::canonical).transpose()?;
    let preserved = preserved
        .iter()
        .map(|p| super::canonical(p))
        .collect::<Result<Vec<_>, _>>()?
        .into_iter()
        .filter(|p| output.as_ref().is_some_and(|work| p.starts_with(work)))
        .collect::<Vec<_>>();
    let mut files = BTreeMap::new();
    let anchor = if root.is_file() {
        root.parent()
            .ok_or_else(|| failure("missing input parent"))?
    } else {
        &root
    };
    collect_files(
        &root,
        anchor,
        &mut files,
        &|_| true,
        &|path| {
            !excluded.iter().any(|e| path.starts_with(e))
                && (!output.as_ref().is_some_and(|work| path.starts_with(work))
                    || preserved
                        .iter()
                        .any(|p| path.starts_with(p) || p.starts_with(path)))
        },
        cancellation,
        hash_contents,
    )?;
    Ok(files)
}

fn collect_files(
    path: &Path,
    root: &Path,
    files: &mut BTreeMap<String, FileFingerprint>,
    accept: &dyn Fn(&Path) -> bool,
    visit: &dyn Fn(&Path) -> bool,
    cancellation: &CancellationToken,
    hash_contents: bool,
) -> Result<(), ExecutorError> {
    if cancellation.is_cancelled() {
        return Err(ExecutorError::Process(
            crate::process::ProcessError::Cancelled,
        ));
    }
    if !visit(path) || path.file_name().is_some_and(|n| n == ".git") {
        return Ok(());
    }
    let metadata = match std::fs::symlink_metadata(path) {
        Ok(m) => m,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(failure(e)),
    };
    reject_link(path, &metadata)?;
    if metadata.is_dir() {
        for entry in std::fs::read_dir(path).map_err(failure)? {
            collect_files(
                &entry.map_err(failure)?.path(),
                root,
                files,
                accept,
                visit,
                cancellation,
                hash_contents,
            )?;
        }
    } else if metadata.is_file() && accept(path) {
        let relative = path
            .strip_prefix(root)
            .map_err(failure)?
            .to_str()
            .ok_or_else(|| failure("non UTF-8 input"))?
            .replace('\\', "/");
        safe_relative(&relative)?;
        let mut digest = Sha256::new();
        if hash_contents {
            let mut file = std::fs::File::open(path).map_err(failure)?;
            let mut size = 0;
            let mut buf = vec![0u8; 65536];
            loop {
                if cancellation.is_cancelled() {
                    return Err(ExecutorError::Process(
                        crate::process::ProcessError::Cancelled,
                    ));
                }
                let len = file.read(&mut buf).map_err(failure)?;
                if len == 0 {
                    break;
                }
                digest.update(&buf[..len]);
                size += len as u64;
            }
            if size != metadata.len() {
                return Err(failure("input changed while hashing"));
            }
        }
        files.insert(
            relative,
            FileFingerprint {
                size: metadata.len(),
                sha256: if hash_contents {
                    format!("{:x}", digest.finalize())
                } else {
                    String::new()
                },
            },
        );
    }
    Ok(())
}

fn reject_link(path: &Path, metadata: &std::fs::Metadata) -> Result<(), ExecutorError> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if metadata.file_attributes() & 0x400 != 0 {
            return Err(failure(format!(
                "reparse input/output rejected: {}",
                path.display()
            )));
        }
    }
    if metadata.file_type().is_symlink() || !(metadata.is_file() || metadata.is_dir()) {
        return Err(failure(format!("unsafe input/output: {}", path.display())));
    }
    Ok(())
}

fn safe_relative(value: &str) -> Result<&Path, ExecutorError> {
    let path = Path::new(value);
    if value.is_empty()
        || value.chars().any(|c| c.is_control())
        || value.contains('\\')
        || path.is_absolute()
        || path.components().any(|c| {
            !matches!(
                c,
                std::path::Component::Normal(_) | std::path::Component::CurDir
            )
        })
    {
        return Err(failure("unsafe manifest path"));
    }
    Ok(path)
}

fn ensure_safe_destination(root: &Path, target: &Path) -> Result<(), ExecutorError> {
    let relative = target.strip_prefix(root).map_err(failure)?;
    let mut current = root.to_path_buf();
    for part in relative.components() {
        current.push(part);
        if let Ok(metadata) = std::fs::symlink_metadata(&current) {
            reject_link(&current, &metadata)?;
        }
    }
    Ok(())
}

fn write_inventory(
    root: &Path,
    index: usize,
    files: &BTreeMap<String, FileFingerprint>,
) -> Result<(), ExecutorError> {
    let mut list = Vec::new();
    for path in files.keys() {
        list.extend_from_slice(path.as_bytes());
        list.push(0);
    }
    std::fs::write(root.join(format!("input-{index}.files")), list).map_err(failure)?;
    Ok(())
}

fn read_checksum_manifest(path: &Path) -> Result<BTreeMap<String, String>, ExecutorError> {
    let bytes = std::fs::read(path).map_err(failure)?;
    let mut files = BTreeMap::new();
    for item in bytes.split(|b| *b == 0).filter(|item| !item.is_empty()) {
        if item.len() < 67 || &item[64..66] != b"  " {
            return Err(failure("invalid checksum manifest"));
        }
        let hash = std::str::from_utf8(&item[..64]).map_err(failure)?;
        if !hash.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(failure("invalid checksum"));
        }
        let raw = std::str::from_utf8(&item[66..]).map_err(failure)?;
        let relative = raw.strip_prefix("./").unwrap_or(raw);
        safe_relative(relative)?;
        if files.insert(relative.into(), hash.into()).is_some() {
            return Err(failure("duplicate manifest path"));
        }
    }
    Ok(files)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        config::{DockerExecutorConfig, HostPolicy},
        executor::{ExecutorLayout, RunnerIdentity},
        process::{CapturedOutput, ProcessError, ProcessPort, ProcessRequest},
    };
    use async_trait::async_trait;
    use std::sync::Mutex;

    #[derive(Default)]
    struct State {
        labels: Option<String>,
        creates: usize,
        removes: usize,
        intent_seen: bool,
        late: usize,
        wrong_endpoint: bool,
        bad_input: bool,
        bad_export: bool,
        frozen_yaml: Option<Vec<u8>>,
        bsp_source: Option<String>,
        slow_create: bool,
        logged_controls: Vec<String>,
    }
    struct Port {
        state: Mutex<State>,
        root: PathBuf,
    }
    fn output(text: &str) -> Result<ProcessOutput, ProcessError> {
        Ok(ProcessOutput {
            stdout: CapturedOutput {
                text: text.into(),
                truncated: false,
            },
            ..ProcessOutput::exited(0)
        })
    }
    #[async_trait]
    impl ProcessPort for Port {
        async fn run(
            &self,
            request: ProcessRequest,
            _: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            let args = request
                .args
                .iter()
                .map(|arg| arg.to_string_lossy().to_string())
                .collect::<Vec<_>>();
            let mut state = self.state.lock().unwrap();
            if request.log.is_some() {
                if let Some(index) = args.iter().position(|arg| arg == "volume") {
                    state
                        .logged_controls
                        .push(format!("volume {}", args[index + 1]));
                }
            }
            if args.iter().any(|arg| arg == "context") {
                return output(if state.wrong_endpoint {
                    "tcp://foreign"
                } else {
                    DESKTOP_ENDPOINT
                });
            }
            if args.iter().any(|arg| arg == "info") {
                return output("linux");
            }
            if let Some(index) = args.iter().position(|arg| arg == "volume") {
                match args[index + 1].as_str() {
                    "create" => {
                        if state.slow_create && request.timeout < Duration::from_secs(8) {
                            return Err(ProcessError::Timeout);
                        }
                        state.creates += 1;
                        let json: serde_json::Value = serde_json::from_slice(
                            &std::fs::read(self.root.join("run.json")).unwrap(),
                        )
                        .unwrap();
                        state.intent_seen = json["prepare_workspace"]["state"] == "intent";
                        let record: PrepareWorkspaceRecord =
                            serde_json::from_value(json["prepare_workspace"].clone()).unwrap();
                        state.labels =
                            Some(format!("{}|v8.prepare|{}", record.run_id, record.nonce));
                        return output(args.last().unwrap());
                    }
                    "inspect" => {
                        return match &state.labels {
                            Some(labels) => output(labels),
                            None => Ok(ProcessOutput::exited(1)),
                        };
                    }
                    "ls" => {
                        if state.late > 0 {
                            state.late -= 1;
                            return output("");
                        }
                        let name = args
                            .iter()
                            .find_map(|arg| arg.strip_prefix("name="))
                            .unwrap();
                        return output(if state.labels.is_some() { name } else { "" });
                    }
                    "rm" => {
                        state.removes += 1;
                        state.labels = None;
                        return output("");
                    }
                    _ => panic!("unexpected control: {args:?}"),
                }
            }
            if args.iter().any(|arg| arg == "ps") {
                return output("");
            }
            if args.iter().any(|arg| arg == "run") {
                if args
                    .iter()
                    .any(|arg| arg.contains("cp -- \"/volume/m0/$1\""))
                {
                    let exchange = self.root.join(".docker-prepare");
                    std::fs::create_dir_all(&exchange).unwrap();
                    std::fs::write(
                        exchange.join("frozen-primary"),
                        state.frozen_yaml.as_ref().unwrap(),
                    )
                    .unwrap();
                } else if args.iter().any(|arg| arg.contains("printf bsp")) {
                    let bsp = args.last() == state.bsp_source.as_ref();
                    std::fs::write(
                        self.root.join(".docker-prepare/bsp"),
                        if bsp { "bsp" } else { "plain" },
                    )
                    .unwrap();
                } else if args.iter().any(|arg| arg.contains("diagnostics.sha256")) {
                    if state.bad_export {
                        return Ok(ProcessOutput::exited(9));
                    }
                    let exchange = self.root.join(".docker-prepare");
                    std::fs::create_dir_all(exchange.join("diagnostics")).unwrap();
                    std::fs::write(exchange.join("diagnostics.sha256"), b"").unwrap();
                } else if state.bad_input {
                    return Ok(ProcessOutput::exited(8));
                }
                return output("");
            }
            panic!("unexpected request: {args:?}");
        }
    }

    fn executor<'a>(port: &'a Port, project: &Path) -> DockerExecutor<'a> {
        DockerExecutor {
            config: DockerExecutorConfig {
                image: "sha256:test".into(),
                env: BTreeMap::new(),
                extra_hosts: BTreeMap::new(),
                mounts: vec![],
            },
            policy: HostPolicy {
                sonar_mounts: Vec::new(),
                allowed_env: Default::default(),
                mount_roots: vec![project.into()],
                approved_shared_lock_roots: Default::default(),
                allure_recovery: None,
                continuation: Default::default(),
            },
            layout: ExecutorLayout {
                project_root: project.into(),
                run_root: port.root.clone(),
                docker_executable: project.join("docker.exe"),
                runner_executable: "v8-runner".into(),
                run_id: "run-test".into(),
            },
            port,
            identity: RunnerIdentity {
                executable: None,
                image_id: Some("sha256:test".into()),
                version: semver::Version::new(0, 11, 2),
            },
            docker_identity: Some(DockerIdentity {
                context: "desktop-linux".into(),
                endpoint: DESKTOP_ENDPOINT.into(),
                image_id: "sha256:test".into(),
            }),
            frozen_context: None,
            mounts: vec![],
            prepare_workspace: None,
        }
    }

    #[tokio::test]
    async fn freeze_project_detects_bsp_in_external_source_mount() {
        for (format_name, module, expected_format) in [
            (
                "DESIGNER",
                "CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl",
                crate::infobase::bsp::SourceFormat::Designer,
            ),
            (
                "EDT",
                "src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl",
                crate::infobase::bsp::SourceFormat::Edt,
            ),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let project = temp.path().join("project");
            std::fs::create_dir(&project).unwrap();
            let store = RunStore::create(&project, RedactionSet::default()).unwrap();
            let port = Port {
                root: store.root().into(),
                state: Mutex::new(State {
                    labels: Some("run-test|v8.prepare|fixture".into()),
                    frozen_yaml: Some(
                        format!("format: {format_name}\nsource-set: [{{type: CONFIGURATION, path: ../shared/cf}}]\n").into_bytes(),
                    ),
                    bsp_source: Some(
                        format!("/volume/m2/cf/{module}"),
                    ),
                    ..State::default()
                }),
            };
            let docker = executor(&port, &project);
            let mut record = PrepareWorkspaceRecord::intent(
                "run-test",
                1,
                docker.docker_identity().unwrap().clone(),
            );
            record.nonce = "fixture".into();
            for (host, container, read_only) in [
                (project.clone(), "/workspace", true),
                (store.root().to_path_buf(), "/v8-ci-run", false),
                (temp.path().join("shared"), "/external", true),
            ] {
                record.mappings.push(PreparePathMap {
                    host,
                    container: container.into(),
                    read_only,
                    file: false,
                });
            }
            let mut workspace = DockerPrepareWorkspace {
                record,
                run_root: store.root().into(),
                redactions: RedactionSet::default(),
                frozen_layers: None,
                log: None,
            };
            let (format, bsp) = workspace
                .freeze_project(
                    &docker,
                    &project.join("v8project.yaml"),
                    CancellationToken::new(),
                )
                .await
                .unwrap();
            assert_eq!(format, expected_format);
            assert_eq!(bsp, crate::infobase::bsp::BspMode::Bsp);
            workspace.record.mappings.truncate(2);
            assert!(
                workspace
                    .freeze_project(
                        &docker,
                        &project.join("v8project.yaml"),
                        CancellationToken::new()
                    )
                    .await
                    .is_err()
            );
        }
    }

    #[tokio::test]
    async fn docker_prepare_intent_precedes_create() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let path = store.root().join("workspace-timing.log");
        let writer = crate::stage_log::StageLogWriter::open(path.clone(), RedactionSet::default())
            .await
            .unwrap();
        let log = crate::process::ProcessLogContext {
            stage_id: "v8.prepare".into(),
            process_id: "prepare".into(),
            command: "prepare".into(),
            stage: writer.handle(),
            redactions: RedactionSet::default(),
        };
        DockerPrepareWorkspace::create_logged(
            &docker,
            &mut store,
            1,
            CancellationToken::new(),
            Some(log.clone()),
            None,
            &[],
        )
        .await
        .unwrap();
        assert!(port.state.lock().unwrap().intent_seen);
        {
            let state = port.state.lock().unwrap();
            assert!(
                state
                    .logged_controls
                    .iter()
                    .any(|command| command == "volume create")
            );
            assert!(
                state
                    .logged_controls
                    .iter()
                    .any(|command| command == "volume inspect")
            );
        }
        DockerPrepareWorkspace::reconcile_logged(&docker, &mut store, Some(log))
            .await
            .unwrap();
        writer.finish("успешно").await.unwrap();
        let text = std::fs::read_to_string(path).unwrap();
        for operation in [
            "Проверка входных файлов",
            "Создание Docker workspace",
            "Копирование и проверка входов",
            "Экспорт журналов и очистка workspace",
        ] {
            assert!(text.contains(&format!("{operation}: начало")));
            assert!(text.contains(&format!("{operation}: завершено; длительность=")));
        }
    }

    #[tokio::test]
    async fn docker_prepare_creation_allows_slow_docker_response() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State {
                slow_create: true,
                ..Default::default()
            }),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
        assert_eq!(port.state.lock().unwrap().creates, 1);
    }

    #[tokio::test]
    async fn docker_prepare_intent_cleanup_does_not_export_uninitialized_workspace() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State {
                bad_export: true,
                ..Default::default()
            }),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let record = PrepareWorkspaceRecord::intent(
            "run-test",
            1,
            docker.docker_identity().unwrap().clone(),
        );
        port.state.lock().unwrap().labels =
            Some(format!("{}|v8.prepare|{}", record.run_id, record.nonce));
        store.write_prepare_workspace(record).unwrap();
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert_eq!(
            store.prepare_workspace().unwrap().state,
            PrepareWorkspaceState::Removed
        );
        assert_eq!(port.state.lock().unwrap().removes, 1);
    }

    #[tokio::test]
    async fn docker_prepare_foreign_volume_is_never_deleted() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
        port.state.lock().unwrap().labels = Some("foreign|v8.prepare|other".into());
        assert!(
            DockerPrepareWorkspace::reconcile(&docker, &mut store)
                .await
                .is_err()
        );
        assert_eq!(port.state.lock().unwrap().removes, 0);
    }

    #[tokio::test]
    async fn docker_prepare_endpoint_change_stays_pending() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
        port.state.lock().unwrap().wrong_endpoint = true;
        assert!(
            DockerPrepareWorkspace::reconcile(&docker, &mut store)
                .await
                .is_err()
        );
        assert!(store.prepare_workspace().unwrap().is_pending());
        assert_eq!(port.state.lock().unwrap().removes, 0);
    }

    #[tokio::test]
    async fn docker_prepare_copy_failure_retains_owned_volume_until_cleanup() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State {
                bad_input: true,
                ..Default::default()
            }),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        assert!(
            DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
                .await
                .is_err()
        );
        assert_eq!(port.state.lock().unwrap().creates, 1);
        assert!(store.prepare_workspace().unwrap().is_pending());
        port.state.lock().unwrap().bad_input = false;
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert!(!store.prepare_workspace().unwrap().is_pending());
        assert_eq!(port.state.lock().unwrap().removes, 1);
    }

    #[tokio::test]
    async fn docker_prepare_log_export_failure_keeps_volume_until_reexport() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
        port.state.lock().unwrap().bad_export = true;
        assert!(
            DockerPrepareWorkspace::reconcile(&docker, &mut store)
                .await
                .is_err()
        );
        assert_eq!(port.state.lock().unwrap().removes, 0);
        port.state.lock().unwrap().bad_export = false;
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert_eq!(
            store.prepare_workspace().unwrap().state,
            PrepareWorkspaceState::Removed
        );
    }

    #[tokio::test]
    async fn docker_prepare_recovery_requires_original_secrets() {
        let temp = tempfile::tempdir().unwrap();
        let original =
            RedactionSet::from_secrets([crate::config::SecretString::new("original-password")]);
        let mut store = RunStore::create(temp.path(), original.clone()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
        for changed in [
            RedactionSet::default(),
            RedactionSet::from_secrets([crate::config::SecretString::new("rotated-password")]),
        ] {
            store.set_redactions(changed);
            assert!(
                DockerPrepareWorkspace::reconcile(&docker, &mut store)
                    .await
                    .is_err()
            );
            assert!(store.prepare_workspace().unwrap().is_pending());
            assert_eq!(port.state.lock().unwrap().removes, 0);
        }
        store.set_redactions(original);
        let original_record = store.prepare_workspace().unwrap().clone();
        let mut legacy = original_record.clone();
        legacy.redactions_fingerprint = None;
        store.write_prepare_workspace(legacy).unwrap();
        assert!(
            DockerPrepareWorkspace::reconcile(&docker, &mut store)
                .await
                .is_err()
        );
        assert_eq!(port.state.lock().unwrap().removes, 0);
        store.write_prepare_workspace(original_record).unwrap();
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert_eq!(port.state.lock().unwrap().removes, 1);
    }

    #[tokio::test]
    async fn docker_prepare_exported_absent_volume_is_recovered() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let mut record = PrepareWorkspaceRecord::intent(
            "run-test",
            1,
            docker.docker_identity().unwrap().clone(),
        );
        record.state = PrepareWorkspaceState::Exported;
        record.diagnostics_exported = true;
        store.write_prepare_workspace(record).unwrap();
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert_eq!(
            store.prepare_workspace().unwrap().state,
            PrepareWorkspaceState::Removed
        );
    }

    #[tokio::test(start_paused = true)]
    async fn docker_prepare_late_create_is_reconciled() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let record = PrepareWorkspaceRecord::intent(
            "run-test",
            1,
            docker.docker_identity().unwrap().clone(),
        );
        {
            let mut state = port.state.lock().unwrap();
            state.late = 3;
            state.labels = Some(format!("{}|v8.prepare|{}", record.run_id, record.nonce));
        }
        store.write_prepare_workspace(record).unwrap();
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        assert_eq!(port.state.lock().unwrap().late, 0);
        assert_eq!(port.state.lock().unwrap().removes, 1);
    }
    #[tokio::test]
    async fn docker_prepare_created_absent_reports_loss_and_releases_gate() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let mut record = PrepareWorkspaceRecord::intent(
            "run-test",
            1,
            docker.docker_identity().unwrap().clone(),
        );
        record.state = PrepareWorkspaceState::Created;
        store.write_prepare_workspace(record).unwrap();
        assert!(
            DockerPrepareWorkspace::reconcile(&docker, &mut store)
                .await
                .is_err()
        );
        assert!(!store.prepare_workspace().unwrap().is_pending());
        assert!(!store.prepare_workspace().unwrap().diagnostics_exported);
        DockerPrepareWorkspace::reconcile(&docker, &mut store)
            .await
            .unwrap();
        let json: serde_json::Value =
            serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
        assert!(
            json["errors"]
                .as_array()
                .unwrap()
                .iter()
                .any(|e| e["code"] == "prepare.workspace-missing")
        );
        assert_eq!(
            store
                .finish_with_retention(crate::domain::AppExitCode::Success, false)
                .unwrap(),
            crate::domain::AppExitCode::Infra
        );
    }

    #[tokio::test(start_paused = true)]
    async fn docker_prepare_process_journal_recovery_distinguishes_observed_absence() {
        let temp = tempfile::tempdir().unwrap();
        let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let workspace = DockerPrepareWorkspace {
            record: PrepareWorkspaceRecord::intent(
                "run-test",
                1,
                docker.docker_identity().unwrap().clone(),
            ),
            run_root: store.root().into(),
            redactions: RedactionSet::default(),
            frozen_layers: None,
            log: None,
        };
        workspace
            .begin_process("v8-ci-owned", "v8.prepare")
            .unwrap();
        assert!(workspace.recover_process(&docker).await.is_err());
        assert!(
            workspace
                .exchange_root()
                .join("process-intent.json")
                .exists()
        );
        workspace.acknowledge_process().unwrap();
        workspace.recover_process(&docker).await.unwrap();
        assert!(
            !workspace
                .exchange_root()
                .join("process-intent.json")
                .exists()
        );
    }

    #[tokio::test]
    async fn docker_prepare_preflight_excludes_runner_outputs_preserves_explicit_inputs() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        std::fs::create_dir_all(temp.path().join("build/source")).unwrap();
        std::fs::create_dir_all(temp.path().join("build/old-workspace")).unwrap();
        std::fs::write(
            temp.path().join("v8project.yaml"),
            "workPath: build\nsource-set:\n  - path: build/source\n  - path: .\n",
        )
        .unwrap();
        std::fs::write(
            temp.path().join("build/source/dirty.bsl"),
            b"unsaved-source",
        )
        .unwrap();
        std::fs::write(
            temp.path().join("build/old-workspace/stale.1CD"),
            b"old-base",
        )
        .unwrap();
        let workspace = DockerPrepareWorkspace {
            record: {
                let mut record = PrepareWorkspaceRecord::intent(
                    "test",
                    1,
                    docker.docker_identity().unwrap().clone(),
                );
                record.mappings.push(PreparePathMap {
                    host: temp.path().into(),
                    container: "/workspace".into(),
                    read_only: true,
                    file: false,
                });
                record
            },
            run_root: store.root().into(),
            redactions: RedactionSet::default(),
            frozen_layers: None,
            log: None,
        };
        workspace
            .preflight_inputs(CancellationToken::new(), None, &[])
            .await
            .unwrap();
        let manifest =
            std::fs::read_to_string(workspace.exchange_root().join("input-0.files")).unwrap();
        assert!(manifest.contains("build/source/dirty.bsl"));
        assert!(
            !workspace.exchange_root().join("input-0.sha256").exists(),
            "input hashing must not run before copy"
        );
        assert!(
            !manifest.contains("stale.1CD"),
            "runner outputs must not enter project snapshot: {manifest}"
        );
        assert!(
            !manifest.contains("run.json"),
            "current run must never be snapshotted"
        );
        let _ = &mut store;
    }

    #[tokio::test]
    async fn docker_prepare_preflight_preserves_seed_and_migration_inputs_inside_work_path() {
        let temp = tempfile::tempdir().unwrap();
        let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let seed = temp.path().join("build/seeds/base.1CD");
        let close_epf = temp.path().join("build/tools/close.epf");
        std::fs::create_dir_all(seed.parent().unwrap()).unwrap();
        std::fs::create_dir_all(close_epf.parent().unwrap()).unwrap();
        std::fs::write(&seed, b"seed").unwrap();
        std::fs::write(&close_epf, b"close").unwrap();
        std::fs::write(
            temp.path().join("v8project.yaml"),
            "workPath: build\nsource-set:\n  - path: .\n",
        )
        .unwrap();
        let workspace = DockerPrepareWorkspace {
            record: {
                let mut record = PrepareWorkspaceRecord::intent(
                    "test",
                    1,
                    docker.docker_identity().unwrap().clone(),
                );
                record.mappings.push(PreparePathMap {
                    host: temp.path().into(),
                    container: "/workspace".into(),
                    read_only: true,
                    file: false,
                });
                record
            },
            run_root: store.root().into(),
            redactions: RedactionSet::default(),
            frozen_layers: None,
            log: None,
        };
        workspace
            .preflight_inputs(
                CancellationToken::new(),
                Some(&temp.path().join("v8project.yaml")),
                &[seed, close_epf],
            )
            .await
            .unwrap();
        let manifest =
            std::fs::read_to_string(workspace.exchange_root().join("input-0.files")).unwrap();
        assert!(manifest.contains("build/seeds/base.1CD"));
        assert!(manifest.contains("build/tools/close.epf"));
    }

    #[tokio::test(flavor = "current_thread")]
    async fn docker_prepare_preflight_allows_cancellation_while_listing() {
        let temp = tempfile::tempdir().unwrap();
        let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        for index in 0..3000 {
            std::fs::write(temp.path().join(format!("source-{index}")), b"source").unwrap();
        }
        let workspace = DockerPrepareWorkspace {
            record: {
                let mut record = PrepareWorkspaceRecord::intent(
                    "test",
                    1,
                    docker.docker_identity().unwrap().clone(),
                );
                record.mappings.push(PreparePathMap {
                    host: temp.path().into(),
                    container: "/workspace".into(),
                    read_only: true,
                    file: false,
                });
                record
            },
            run_root: store.root().into(),
            redactions: RedactionSet::default(),
            frozen_layers: None,
            log: None,
        };
        let token = CancellationToken::new();
        let cancel = token.clone();
        let timer = tokio::spawn(async move {
            tokio::time::sleep(std::time::Duration::from_millis(1)).await;
            cancel.cancel();
        });
        let result = workspace.preflight_inputs(token, None, &[]).await;
        timer.await.unwrap();
        assert!(
            matches!(
                result,
                Err(ExecutorError::Process(
                    crate::process::ProcessError::Cancelled
                ))
            ),
            "{result:?}"
        );
        assert!(!workspace.exchange_root().join("input-0.sha256").exists());
    }

    #[test]
    #[ignore = "read-only inventory of an explicitly supplied real project"]
    fn docker_prepare_real_project_inventory() {
        let root =
            PathBuf::from(std::env::var_os("V8_CI_INVENTORY_PROJECT").expect("project required"));
        let primary = root.join("v8project.yaml");
        let (work, inputs) = crate::runner::effective::snapshot_paths(&primary).unwrap();
        let started = std::time::Instant::now();
        let files = snapshot_inventory_with_inputs(
            &root,
            &[root.join("build/v8-ci")],
            Some(&work),
            &inputs,
            &CancellationToken::new(),
            false,
        )
        .unwrap();
        assert!(!files.keys().any(|p| p.starts_with("build/")));
        println!(
            "REAL PROJECT: files={} bytes={} elapsed_ms={}",
            files.len(),
            files.values().map(|f| f.size).sum::<u64>(),
            started.elapsed().as_millis()
        );
    }

    #[cfg(windows)]
    #[test]
    fn docker_prepare_excludes_verbatim_run_path() {
        let temp = tempfile::tempdir().unwrap();
        let plain = PathBuf::from(temp.path().to_string_lossy().trim_start_matches(r"\\?\"));
        std::fs::create_dir_all(plain.join("build/v8-ci/old")).unwrap();
        std::fs::write(plain.join("source.bsl"), b"source").unwrap();
        std::fs::write(plain.join("build/v8-ci/old/run.json"), b"old").unwrap();
        let excluded = plain.join("build/v8-ci").canonicalize().unwrap();
        let files = snapshot_inventory(&plain, &[excluded]).unwrap();
        assert_eq!(
            files.len(),
            1,
            "normal and verbatim Windows paths must exclude the same tree"
        );
    }

    #[test]
    fn docker_prepare_large_diagnostic_redacts_across_chunks_without_truncation() {
        let temp = tempfile::tempdir().unwrap();
        let input = temp.path().join("in");
        let output = temp.path().join("out");
        let mut bytes = vec![b'x'; 65530];
        bytes.extend_from_slice(b"boundary-secret");
        bytes.extend(vec![b'y'; 2_000_000]);
        std::fs::write(&input, &bytes).unwrap();
        let redactions =
            RedactionSet::from_secrets([crate::config::SecretString::new("boundary-secret")]);
        copy_redacted(&input, &output, &redactions).unwrap();
        let expected = String::from_utf8(bytes)
            .unwrap()
            .replace("boundary-secret", "[REDACTED]");
        assert_eq!(std::fs::read(output).unwrap(), expected.as_bytes());
    }
    #[test]
    fn docker_prepare_deep_source_tree_fits_windows_stack() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().to_path_buf();
        let mut nested = root.clone();
        for _ in 0..24 {
            nested.push("d");
        }
        std::fs::create_dir_all(&nested).unwrap();
        std::fs::write(nested.join("file"), b"deep").unwrap();
        std::thread::Builder::new()
            .stack_size(512 * 1024)
            .spawn(move || {
                let files = snapshot_inventory(&root, &[]).unwrap();
                assert_eq!(files.len(), 1);
            })
            .unwrap()
            .join()
            .unwrap();
    }
    #[tokio::test]
    async fn docker_prepare_five_seed_variants_stay_in_volume() {
        use crate::config::{InfobaseSource, SeedLocator};
        use crate::infobase::file::SeedOperations;
        use crate::infobase::{InfobaseProvider, StagedInfobase};
        struct Seeds(Mutex<Vec<String>>);
        #[async_trait]
        impl SeedOperations for Seeds {
            async fn initialize_empty(
                &self,
                target: &Path,
                _: CancellationToken,
            ) -> Result<(), String> {
                assert!(!target.exists());
                self.0.lock().unwrap().push("empty".into());
                Ok(())
            }
            async fn restore_dump(
                &self,
                source: &SeedLocator,
                target: &Path,
                _: CancellationToken,
            ) -> Result<(), String> {
                assert!(!target.exists());
                self.0.lock().unwrap().push(
                    match source {
                        SeedLocator::Host(_) => "host-dt",
                        SeedLocator::Image(_) => "image-dt",
                    }
                    .into(),
                );
                Ok(())
            }
            async fn copy_image_onecd(
                &self,
                _: &camino::Utf8PathBuf,
                _: &Path,
                _: CancellationToken,
            ) -> Result<(), String> {
                panic!("1CD is copied by the scoped executor")
            }
        }
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let port = Port {
            state: Mutex::new(State::default()),
            root: store.root().into(),
        };
        let docker = executor(&port, temp.path());
        let workspace =
            DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
                .await
                .unwrap();
        let scoped = workspace.scoped_executor(&docker);
        let seeds = Arc::new(Seeds(Mutex::new(vec![])));
        let provider = crate::infobase::docker_file::DockerFileInfobaseProvider {
            executor: &scoped,
            workspace: &workspace,
            operations: seeds.clone(),
            project_root: temp.path(),
            redactions: RedactionSet::default(),
        };
        for source in [
            InfobaseSource::Empty,
            InfobaseSource::DumpDt(SeedLocator::Host(temp.path().join("seed.dt"))),
            InfobaseSource::DumpDt(SeedLocator::Image("/seed.dt".into())),
            InfobaseSource::File1Cd(SeedLocator::Host(temp.path().join("seed.1CD"))),
            InfobaseSource::File1Cd(SeedLocator::Image("/seed.1CD".into())),
        ] {
            if let InfobaseSource::File1Cd(SeedLocator::Host(path)) = &source {
                std::fs::write(path, b"seed").unwrap();
            }
            let staged = provider
                .stage(&mut store, &source, CancellationToken::new())
                .await
                .unwrap();
            let StagedInfobase::File(file) = staged else {
                panic!("file provider")
            };
            assert!(!file.database().exists(), "host base exists before export");
        }
        assert_eq!(*seeds.0.lock().unwrap(), ["empty", "host-dt", "image-dt"]);
    }
}
