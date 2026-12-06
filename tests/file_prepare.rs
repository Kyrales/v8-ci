use async_trait::async_trait;
use camino::Utf8PathBuf;
use std::ffi::OsString;
use std::fs;
use std::path::Path;
use std::sync::{Arc, Mutex};
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{InfobaseSource, RedactionSet, SeedLocator};
use v8_ci::infobase::bsp::{BspMode, SourceFormat, SourceSet, detect_bsp};
use v8_ci::infobase::designer::DesignerRestoreCommand;
use v8_ci::infobase::file::{FileExecutionScope, FileInfobaseProvider, SeedOperations};
use v8_ci::infobase::{InfobaseProvider, PreparedInfobase, StagedInfobase};
use v8_ci::run_store::RunStore;
use v8_ci::runner::CommandOutcome;
use v8_ci::steps::prepare::{PrepareError, PrepareOperations, PrepareRequest, PrepareStep};

#[derive(Default)]
struct FakeSeeds {
    calls: Mutex<Vec<String>>,
    fail: Mutex<bool>,
}

#[async_trait]
impl SeedOperations for FakeSeeds {
    async fn initialize_empty(
        &self,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        self.stage("empty", target, cancellation)
    }

    async fn restore_dump(
        &self,
        source: &SeedLocator,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        self.stage(&format!("restore:{source:?}"), target, cancellation)
    }

    async fn copy_image_onecd(
        &self,
        source: &Utf8PathBuf,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        self.stage(&format!("image-copy:{source}"), target, cancellation)
    }
}

impl FakeSeeds {
    fn stage(
        &self,
        call: &str,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        if cancellation.is_cancelled() {
            return Err("cancelled".to_owned());
        }
        self.calls.lock().unwrap().push(call.to_owned());
        if *self.fail.lock().unwrap() {
            fs::create_dir_all(target.parent().unwrap()).map_err(|error| error.to_string())?;
            fs::write(target, b"partial").map_err(|error| error.to_string())?;
            return Err("injected copy failure".to_owned());
        }
        fs::create_dir_all(target.parent().unwrap()).map_err(|error| error.to_string())?;
        fs::write(target, call).map_err(|error| error.to_string())
    }
}

fn store() -> (TempDir, RunStore) {
    let root = tempfile::tempdir().unwrap();
    let store = RunStore::create(root.path(), RedactionSet::default()).unwrap();
    (root, store)
}

fn file_path(value: &StagedInfobase) -> &Path {
    match value {
        StagedInfobase::File(file) => file.database(),
        StagedInfobase::Server(_) => unreachable!(),
    }
}

fn prepared_path(value: &PreparedInfobase) -> &Path {
    match value {
        PreparedInfobase::File(file) => file.database(),
        PreparedInfobase::Server(_) => unreachable!(),
    }
}

#[tokio::test]
async fn prepares_once_and_clones_for_each_test_without_mutating_seed() {
    let (_root, mut store) = store();
    let seed_dir = tempfile::tempdir().unwrap();
    let seed = seed_dir.path().join("1Cv8.1CD");
    fs::write(&seed, b"immutable seed").unwrap();
    let operations = Arc::new(FakeSeeds::default());
    let provider = FileInfobaseProvider::new(FileExecutionScope::Local, operations);

    let staged = provider
        .stage(
            &mut store,
            &InfobaseSource::File1Cd(SeedLocator::Host(seed.clone())),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert!(file_path(&staged).starts_with(store.root()));
    let prepared = provider
        .publish_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let yax = provider
        .materialize_for_test(&mut store, &prepared, "yaxunit", CancellationToken::new())
        .await
        .unwrap();
    let va = provider
        .materialize_for_test(&mut store, &prepared, "va", CancellationToken::new())
        .await
        .unwrap();

    assert_ne!(prepared_path(&yax), prepared_path(&va));
    fs::write(prepared_path(&yax), b"changed by test").unwrap();
    assert_eq!(fs::read(prepared_path(&va)).unwrap(), b"immutable seed");
    assert_eq!(fs::read(seed).unwrap(), b"immutable seed");
    assert!(prepared_path(&prepared).starts_with(store.root()));
    let PreparedInfobase::File(yax) = &yax else {
        unreachable!();
    };
    assert_eq!(yax.lease().payloads().len(), 2);
}

#[tokio::test]
async fn empty_dump_and_image_seeds_are_staged_below_the_run_root() {
    let (_root, mut store) = store();
    let operations = Arc::new(FakeSeeds::default());
    let docker = FileInfobaseProvider::new(FileExecutionScope::Docker, operations.clone());
    let host_dump = tempfile::NamedTempFile::new().unwrap();
    for source in [
        InfobaseSource::Empty,
        InfobaseSource::DumpDt(SeedLocator::Host(host_dump.path().to_path_buf())),
        InfobaseSource::File1Cd(SeedLocator::Image(Utf8PathBuf::from("/seed/base.1cd"))),
        InfobaseSource::DumpDt(SeedLocator::Image(Utf8PathBuf::from("/seed/base.dt"))),
    ] {
        let staged = docker
            .stage(&mut store, &source, CancellationToken::new())
            .await
            .unwrap();
        assert!(file_path(&staged).starts_with(store.root()));
    }
    assert_eq!(
        *operations.calls.lock().unwrap(),
        [
            "empty",
            &format!("restore:Host({:?})", host_dump.path()),
            "image-copy:/seed/base.1cd",
            "restore:Image(\"/seed/base.dt\")"
        ]
    );
}

#[tokio::test]
async fn local_rejects_image_seed_and_failure_or_cancellation_never_publishes() {
    let (_root, mut store) = store();
    let operations = Arc::new(FakeSeeds::default());
    let provider = FileInfobaseProvider::new(FileExecutionScope::Local, operations.clone());
    let image = InfobaseSource::File1Cd(SeedLocator::Image(Utf8PathBuf::from("/seed/base.1cd")));
    assert!(
        provider
            .stage(&mut store, &image, CancellationToken::new())
            .await
            .is_err()
    );
    assert!(!store.root().join("prepared/1Cv8.1CD").exists());

    *operations.fail.lock().unwrap() = true;
    assert!(
        provider
            .stage(&mut store, &InfobaseSource::Empty, CancellationToken::new())
            .await
            .is_err()
    );
    let cleanup = store.cleanup_infobases().unwrap();
    assert_eq!(cleanup.removed.len(), 1);
    let cancelled = CancellationToken::new();
    cancelled.cancel();
    assert!(
        provider
            .stage(&mut store, &InfobaseSource::Empty, cancelled)
            .await
            .is_err()
    );
    assert!(!store.root().join("prepared/1Cv8.1CD").exists());
}

#[test]
fn run_store_rejects_an_outside_writable_database_path() {
    use v8_ci::run_store::DatabasePayloadKind;
    let (_root, mut store) = store();
    let outside = tempfile::tempdir().unwrap();
    assert!(
        store
            .register_infobase(
                DatabasePayloadKind::StagingOneCd,
                &outside.path().join("1Cv8.1CD")
            )
            .is_err()
    );
}

#[test]
fn detects_bsp_only_at_fixed_edt_and_designer_paths_and_rejects_ambiguity() {
    let root = tempfile::tempdir().unwrap();
    let edt = root.path().join("edt");
    let designer = root.path().join("designer");
    let edt_module = edt.join("src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl");
    let designer_module =
        designer.join("CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl");
    fs::create_dir_all(edt_module.parent().unwrap()).unwrap();
    fs::create_dir_all(designer_module.parent().unwrap()).unwrap();
    fs::write(edt_module, "procedure x() endprocedure").unwrap();
    fs::write(designer_module, "procedure x() endprocedure").unwrap();

    assert_eq!(
        detect_bsp(&SourceSet::configuration(&edt, SourceFormat::Edt)).unwrap(),
        BspMode::Bsp
    );
    assert_eq!(
        detect_bsp(&SourceSet::configuration(&designer, SourceFormat::Designer)).unwrap(),
        BspMode::Bsp
    );
    assert_eq!(
        detect_bsp(&SourceSet::configuration(root.path(), SourceFormat::Edt)).unwrap(),
        BspMode::Plain
    );
    assert!(matches!(
        detect_bsp(&SourceSet::configurations([
            (&edt, SourceFormat::Edt),
            (&designer, SourceFormat::Designer),
        ])),
        Err(PrepareError::AmbiguousConfigurationSource { count: 2 })
    ));
}

#[test]
fn designer_restore_is_sensitive_and_uses_direct_argv() {
    let command = DesignerRestoreCommand::new(
        "1cv8",
        Utf8PathBuf::from("/seed/base.dt"),
        Utf8PathBuf::from("/run/staging/prepare"),
        std::time::Duration::from_secs(300),
    );
    assert_eq!(
        command.args(),
        [
            "DESIGNER",
            "/F",
            "/run/staging/prepare",
            "/RestoreIB",
            "/seed/base.dt",
            "/DisableStartupMessages",
            "/DisableStartupDialogs",
        ]
        .map(OsString::from)
    );
    assert!(command.is_sensitive());
}

#[derive(Default)]
struct FakePrepare {
    outcome: Mutex<Option<CommandOutcome>>,
    after_fails: Mutex<bool>,
    argv: Mutex<Vec<OsString>>,
}

#[async_trait]
impl PrepareOperations for FakePrepare {
    async fn build(
        &self,
        _store: &mut RunStore,
        _staged: &StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        if cancellation.is_cancelled() {
            return Ok(CommandOutcome::Cancelled);
        }
        Ok(CommandOutcome::Succeeded)
    }

    async fn migrate(
        &self,
        _store: &mut v8_ci::run_store::RunStoreAccess<'_>,
        argv: &[OsString],
        _cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        *self.argv.lock().unwrap() = argv.to_vec();
        Ok(self
            .outcome
            .lock()
            .unwrap()
            .unwrap_or(CommandOutcome::Succeeded))
    }

    async fn run_after(
        &self,
        _spec: &v8_ci::config::ExecSpec,
        _cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        Ok(if *self.after_fails.lock().unwrap() {
            CommandOutcome::InfraFailed
        } else {
            CommandOutcome::Succeeded
        })
    }
}

fn prepare_request(root: &Path, source_set: SourceSet) -> PrepareRequest {
    PrepareRequest {
        bsp_mode: None,
        source: InfobaseSource::Empty,
        source_set,
        effective_config: Utf8PathBuf::from("/work/effective.yaml"),
        close_epf: Some(Utf8PathBuf::from(
            "/project/tools/epf/ЗакрытьПредприятие.epf",
        )),
        executor_step_root: Utf8PathBuf::from("/work/steps/prepare"),
        host_step_root: root.join("steps/prepare"),
        migration_timeout: std::time::Duration::from_secs(42),
        use_hw_licenses: false,
        after: Vec::new(),
    }
}

#[tokio::test]
async fn migration_uses_exact_argv_and_bsp_marker_before_publication() {
    let (_root, mut store) = store();
    let source = tempfile::tempdir().unwrap();
    let module = source
        .path()
        .join("src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl");
    fs::create_dir_all(module.parent().unwrap()).unwrap();
    fs::write(module, "bsp").unwrap();
    let request = prepare_request(
        store.root(),
        SourceSet::configuration(source.path(), SourceFormat::Edt),
    );
    fs::create_dir_all(&request.host_step_root).unwrap();
    fs::write(request.host_step_root.join("result.exit"), b"0").unwrap();
    let operations = Arc::new(FakeSeeds::default());
    let provider = FileInfobaseProvider::new(FileExecutionScope::Local, operations);
    let prepare = FakePrepare::default();

    PrepareStep::new(&provider, &prepare)
        .execute(&mut store, &request, CancellationToken::new())
        .await
        .unwrap();

    assert_eq!(
        *prepare.argv.lock().unwrap(),
        [
            "v8-runner",
            "--config",
            "/work/effective.yaml",
            "--json-message",
            "--no-color",
            "launch",
            "thin",
            "--wait-for-exit",
            "--wait-timeout-ms",
            "42000",
            "--c",
            "ЗапуститьОбновлениеИнформационнойБазы;ЗавершитьРаботуСистемы;exitCodePath=/work/steps/prepare/result.exit",
            "--execute",
            "/project/tools/epf/ЗакрытьПредприятие.epf",
            "--output",
            "/work/steps/prepare/platform.out.log",
            "--stderr-output",
            "/work/steps/prepare/platform.stderr.log",
        ]
        .map(OsString::from)
    );
    assert!(store.root().join("prepared/1Cv8.1CD").is_file());
}

#[tokio::test]
async fn bsp_marker_accepts_only_zero_with_optional_single_utf8_bom() {
    let cases: &[(&[u8], bool)] = &[
        (b"0", true),
        (b"\xEF\xBB\xBF0", true),
        (b"", false),
        (b"\xEF\xBB\xBF", false),
        (b"1", false),
        (b"\xEF\xBB\xBF1", false),
        (b"00", false),
        (b"-0", false),
        (b"+0", false),
        (b" 0", false),
        (b"0 ", false),
        (b"0\n", false),
        (b"0\r\n", false),
        (b"\xEF\xBB\xBF\xEF\xBB\xBF0", false),
        (b"0\xEF\xBB\xBF", false),
        (b"\xFF\xFE0\0", false),
        (b"\xFE\xFF\0\x30", false),
        (b"0\0", false),
        (b"\xEF\xBB0", false),
    ];
    for &(contents, accepted) in cases {
        let (_root, mut store) = store();
        let mut request = prepare_request(
            store.root(),
            SourceSet::configuration(store.root(), SourceFormat::Edt),
        );
        request.bsp_mode = Some(BspMode::Bsp);
        fs::create_dir_all(&request.host_step_root).unwrap();
        fs::write(request.host_step_root.join("result.exit"), contents).unwrap();
        let provider =
            FileInfobaseProvider::new(FileExecutionScope::Local, Arc::new(FakeSeeds::default()));
        let prepare = FakePrepare::default();
        let result = PrepareStep::new(&provider, &prepare)
            .execute(&mut store, &request, CancellationToken::new())
            .await;
        if accepted {
            assert!(result.is_ok(), "marker {contents:?}: {result:?}");
        } else {
            assert!(
                matches!(result, Err(PrepareError::MigrationMarker { .. })),
                "marker {contents:?}: {result:?}"
            );
        }
        assert_eq!(
            store.root().join("prepared/1Cv8.1CD").exists(),
            accepted,
            "marker {contents:?}"
        );
    }
}

#[tokio::test]
async fn failed_wait_missing_or_bad_bsp_marker_and_failed_after_never_publish() {
    for failure in ["wait", "missing-marker", "bad-marker", "after"] {
        let (_root, mut store) = store();
        let source = tempfile::tempdir().unwrap();
        let module = source
            .path()
            .join("src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl");
        fs::create_dir_all(module.parent().unwrap()).unwrap();
        fs::write(module, "bsp").unwrap();
        let mut request = prepare_request(
            store.root(),
            SourceSet::configuration(source.path(), SourceFormat::Edt),
        );
        fs::create_dir_all(&request.host_step_root).unwrap();
        if failure != "missing-marker" {
            fs::write(
                request.host_step_root.join("result.exit"),
                if failure == "bad-marker" { b"1" } else { b"0" },
            )
            .unwrap();
        }
        if failure == "after" {
            request.after.push(v8_ci::config::ExecSpec {
                command: "after".into(),
                args: Vec::new(),
                cwd: store.root().to_path_buf(),
                env: Default::default(),
                timeout: None,
            });
        }
        let provider =
            FileInfobaseProvider::new(FileExecutionScope::Local, Arc::new(FakeSeeds::default()));
        let prepare = FakePrepare::default();
        if failure == "wait" {
            *prepare.outcome.lock().unwrap() = Some(CommandOutcome::InfraFailed);
        }
        if failure == "after" {
            *prepare.after_fails.lock().unwrap() = true;
        }

        assert!(
            PrepareStep::new(&provider, &prepare)
                .execute(&mut store, &request, CancellationToken::new())
                .await
                .is_err()
        );
        assert!(!store.root().join("prepared/1Cv8.1CD").exists());
    }
}

#[tokio::test]
async fn shared_group_materialization_uses_distinct_prepared_copies() {
    let (_root, mut store) = store();
    let provider =
        FileInfobaseProvider::new(FileExecutionScope::Local, Arc::new(FakeSeeds::default()));
    let staged = provider
        .stage(&mut store, &InfobaseSource::Empty, CancellationToken::new())
        .await
        .unwrap();
    let prepared = provider
        .publish_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut a = shared.access();
    let mut b = shared.access();
    let (first, second) = tokio::join!(
        provider.materialize_for_test_shared(
            &mut a,
            &prepared,
            "v8.test.va.1/attempt-1",
            CancellationToken::new()
        ),
        provider.materialize_for_test_shared(
            &mut b,
            &prepared,
            "v8.test.va.2/attempt-1",
            CancellationToken::new()
        )
    );
    let first = first.unwrap();
    let second = second.unwrap();
    assert!(prepared_path(&first).ends_with("steps/v8.test.va.1/attempt-1/infobase/1Cv8.1CD"));
    assert!(prepared_path(&second).ends_with("steps/v8.test.va.2/attempt-1/infobase/1Cv8.1CD"));
    fs::write(prepared_path(&first), b"first-only").unwrap();
    assert_ne!(fs::read(prepared_path(&second)).unwrap(), b"first-only");
    assert_ne!(fs::read(prepared_path(&prepared)).unwrap(), b"first-only");
}

#[test]
fn waiting_copy_can_be_cancelled_before_allocating_its_database() {
    tokio::runtime::Builder::new_current_thread()
        .max_blocking_threads(1)
        .enable_all()
        .build()
        .unwrap()
        .block_on(async {
            let (_root, mut store) = store();
            let provider = FileInfobaseProvider::new(
                FileExecutionScope::Local,
                Arc::new(FakeSeeds::default()),
            );
            let staged = provider
                .stage(&mut store, &InfobaseSource::Empty, CancellationToken::new())
                .await
                .unwrap();
            let prepared = provider
                .publish_prepared(&mut store, staged, CancellationToken::new())
                .await
                .unwrap();

            let (release, blocked) = std::sync::mpsc::channel();
            let blocker = tokio::task::spawn_blocking(move || blocked.recv());
            let root = store.root().to_path_buf();
            let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
            let mut first = shared.access();
            let mut second = shared.access();
            let cancellation = CancellationToken::new();
            let mut running = provider.materialize_for_test_shared(
                &mut first,
                &prepared,
                "v8.test.va.1/attempt-1",
                CancellationToken::new(),
            );
            let mut waiting = provider.materialize_for_test_shared(
                &mut second,
                &prepared,
                "v8.test.va.2/attempt-1",
                cancellation.clone(),
            );
            std::future::poll_fn(|cx| {
                assert!(running.as_mut().poll(cx).is_pending());
                assert!(waiting.as_mut().poll(cx).is_pending());
                std::task::Poll::Ready(())
            })
            .await;
            let second_allocated = root.join("steps/v8.test.va.2/attempt-1/infobase").exists();
            cancellation.cancel();
            release.send(()).unwrap();
            blocker.await.unwrap().unwrap();
            assert!(running.await.is_ok());
            assert!(matches!(
                waiting.await,
                Err(v8_ci::infobase::InfobaseError::Cancelled)
            ));
            assert!(!second_allocated);
            assert!(!root.join("steps/v8.test.va.2/attempt-1/infobase").exists());
        });
}
