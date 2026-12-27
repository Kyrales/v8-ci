use super::{IntegrationError, provenance, reject_reparse_chain};
use crate::infobase::lock::DatabaseLockLease;
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File};
use std::io::{self, Read};
use std::num::NonZeroUsize;
use std::path::{Path, PathBuf};
use uuid::Uuid;
use crate::cli::ReconciliationOutcome;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

const BATCH_SIZE: usize = 100;
const MAX_SNAPSHOT_FILES: usize = 32_768;
const MAX_SNAPSHOT_BYTES: u64 = 2 * 1024 * 1024 * 1024;

pub(super) struct ScanBudget {
    cancellation: CancellationToken,
    deadline: Instant,
}

impl ScanBudget {
    pub(super) fn new(cancellation: &CancellationToken, deadline: Instant) -> Self {
        Self {
            cancellation: cancellation.clone(),
            deadline,
        }
    }

    pub(super) fn check(&self) -> Result<(), IntegrationError> {
        if self.cancellation.is_cancelled() {
            return Err(IntegrationError::Cancelled);
        }
        if Instant::now() >= self.deadline {
            return Err(IntegrationError::Deadline);
        }
        Ok(())
    }
}

pub(super) async fn scan<T: Send + 'static>(
    cancellation: &CancellationToken,
    deadline: Instant,
    work: impl FnOnce(&ScanBudget) -> Result<T, IntegrationError> + Send + 'static,
) -> Result<T, IntegrationError> {
    let budget = ScanBudget::new(cancellation, deadline);
    // Keep awaiting the worker so the caller retains the project lease until
    // an outstanding filesystem operation returns.
    tokio::task::spawn_blocking(move || {
        budget.check()?;
        let result = work(&budget)?;
        budget.check()?;
        Ok(result)
    })
    .await
    .map_err(|_| IntegrationError::Allure("Allure file verification worker failed"))?
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum AllureMutation {
    CreateProject,
    CleanResults,
    SendBatch(NonZeroUsize),
    GenerateReport,
    DeleteProject,
}

impl AllureMutation {
    pub(crate) fn phase(self) -> String {
        match self {
            Self::CreateProject => "create-project".to_owned(),
            Self::CleanResults => "clean-results".to_owned(),
            Self::SendBatch(index) => format!("send-results/{index}"),
            Self::GenerateReport => "generate-report".to_owned(),
            Self::DeleteProject => "delete-project".to_owned(),
        }
    }

    pub(crate) fn parse(phase: &str) -> Option<Self> {
        match phase {
            "create-project" => Some(Self::CreateProject),
            "clean-results" => Some(Self::CleanResults),
            "generate-report" => Some(Self::GenerateReport),
            "delete-project" => Some(Self::DeleteProject),
            _ => phase
                .strip_prefix("send-results/")?
                .parse()
                .ok()
                .map(Self::SendBatch),
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct ResultFingerprint {
    size: u64,
    sha256: String,
}

impl ResultFingerprint {
    fn bytes(bytes: &[u8]) -> Self {
        Self {
            size: bytes.len() as u64,
            sha256: format!("{:x}", Sha256::digest(bytes)),
        }
    }

    fn file(path: &Path, budget: &ScanBudget, max_size: u64) -> Result<Self, IntegrationError> {
        budget.check()?;
        let mut file = File::open(path)?;
        let mut sha256 = Sha256::new();
        let mut size = 0;
        let mut buffer = [0; 64 * 1024];
        loop {
            budget.check()?;
            let count = file.read(&mut buffer)?;
            if count == 0 {
                break;
            }
            size += count as u64;
            if size > max_size {
                return Err(IntegrationError::Allure(
                    "Allure results inventory exceeds the verification limit",
                ));
            }
            sha256.update(&buffer[..count]);
        }
        budget.check()?;
        Ok(Self {
            size,
            sha256: format!("{:x}", sha256.finalize()),
        })
    }
}

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
pub(crate) struct ProjectResults {
    files: BTreeMap<String, ResultFingerprint>,
    history: BTreeMap<String, Option<ResultFingerprint>>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct FileEntry {
    name: String,
    fingerprint: ResultFingerprint,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(crate) struct PublicationPlan {
    pub(crate) scope: String,
    pub(crate) owner: Uuid,
    pub(crate) guarded: bool,
    pub(crate) baseline: Option<ProjectResults>,
    files: Vec<FileEntry>,
    properties_base64: String,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(crate) struct PublicationPlanRef {
    pub(crate) scope: String,
    pub(crate) owner: Uuid,
    pub(crate) guarded: bool,
    file_count: usize,
    sha256: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(crate) struct PublicationCheckpoint {
    pub(crate) plan: PublicationPlanRef,
    pub(crate) created: bool,
    pub(crate) cleaned: bool,
    pub(crate) batches: usize,
    #[serde(default)]
    pub(crate) touched: bool,
    pub(crate) revision: Option<ProjectRevision>,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(crate) struct ProjectRevision {
    pub(crate) owner: Uuid,
    pub(crate) operation: Uuid,
}

#[derive(Default, Serialize, Deserialize)]
struct ProjectMutations {
    last_applied: Option<ProjectRevision>,
    pending: BTreeMap<Uuid, PendingMutation>,
}

#[derive(Serialize, Deserialize)]
#[serde(untagged)]
enum PendingMutation {
    Typed {
        owner: Uuid,
        phase: String,
        managed: bool,
    },
    Legacy(Uuid),
}

impl PendingMutation {
    fn belongs_to_managed_run(&self, owner: Uuid) -> bool {
        match self {
            Self::Typed {
                owner: saved,
                managed,
                ..
            } => *managed && *saved == owner,
            Self::Legacy(saved) => *saved == owner,
        }
    }

    fn owner(&self) -> Uuid {
        match self {
            Self::Typed { owner, .. } | Self::Legacy(owner) => *owner,
        }
    }
}

pub(super) struct ProjectJournal<'a> {
    lease: &'a DatabaseLockLease,
    scope: String,
    mutations: BTreeMap<String, ProjectMutations>,
}

impl<'a> ProjectJournal<'a> {
    pub(super) fn open(
        lease: &'a DatabaseLockLease,
        scope: String,
    ) -> Result<Self, IntegrationError> {
        let mutations = lease
            .read_dirty(64 * 1024)?
            .map(|bytes| serde_json::from_slice(&bytes))
            .transpose()?
            .unwrap_or_default();
        Ok(Self {
            lease,
            scope,
            mutations,
        })
    }

    pub(super) fn revision(&self) -> Option<ProjectRevision> {
        self.mutations
            .get(&self.scope)
            .and_then(|state| state.last_applied)
    }

    pub(super) fn begin(
        &mut self,
        owner: Uuid,
        operation: Uuid,
        phase: AllureMutation,
        managed: bool,
    ) -> Result<(), IntegrationError> {
        self.require_idle()?;
        self.mutations
            .entry(self.scope.clone())
            .or_default()
            .pending
            .insert(
                operation,
                PendingMutation::Typed {
                    owner,
                    phase: phase.phase(),
                    managed,
                },
            );
        self.persist()
    }

    pub(super) fn require_idle(&self) -> Result<(), IntegrationError> {
        if self
            .mutations
            .get(&self.scope)
            .is_some_and(|state| !state.pending.is_empty())
        {
            return Err(IntegrationError::Allure(
                "Allure project has an unresolved mutation",
            ));
        }
        Ok(())
    }

    pub(super) fn finish(
        &mut self,
        owner: Uuid,
        operation: Uuid,
        applied: bool,
    ) -> Result<(), IntegrationError> {
        let state = self
            .mutations
            .get_mut(&self.scope)
            .filter(|state| {
                state
                    .pending
                    .get(&operation)
                    .is_some_and(|request| request.owner() == owner)
            })
            .ok_or(IntegrationError::Allure(
                "Allure project mutation no longer matches the saved request",
            ))?;
        state.pending.remove(&operation);
        if applied {
            state.last_applied = Some(ProjectRevision { owner, operation });
        }
        self.persist()
    }

    pub(super) fn reconcile(
        &mut self,
        owner: Uuid,
        operation: Uuid,
        applied: bool,
        previous: Option<ProjectRevision>,
    ) -> Result<(), IntegrationError> {
        if self
            .mutations
            .get(&self.scope)
            .and_then(|state| state.pending.get(&operation))
            .is_some_and(|request| request.belongs_to_managed_run(owner))
        {
            // A reconciled request from an older publication cannot restore
            // ownership superseded by a newer publication.
            return self.finish(owner, operation, applied && self.revision() == previous);
        }
        let expected = if applied {
            Some(ProjectRevision { owner, operation })
        } else {
            previous
        };
        if self.revision() == expected {
            return Ok(());
        }
        Err(IntegrationError::Allure(
            "Allure project mutation no longer matches the saved request",
        ))
    }

    pub(super) fn finish_reconciled_report(
        &mut self,
        owner: Uuid,
        operation: Uuid,
        previous: Option<ProjectRevision>,
    ) -> Result<(), IntegrationError> {
        if self
            .mutations
            .get(&self.scope)
            .and_then(|state| state.pending.get(&operation))
            .is_some_and(|request| request.belongs_to_managed_run(owner))
        {
            // The operator confirmed a saved report. Preserve a newer writer's revision.
            return self.finish(owner, operation, self.revision() == previous);
        }
        Ok(())
    }

    pub(super) fn pending_requests(&self) -> serde_json::Value {
        self.mutations
            .get(&self.scope)
            .into_iter()
            .flat_map(|state| &state.pending)
            .map(|(operation, request)| match request {
                PendingMutation::Typed {
                    owner,
                    phase,
                    managed,
                } => serde_json::json!({"operation": operation, "owner": owner, "phase": phase,
                        "kind": if *managed { "managed-run" } else { "project" }}),
                PendingMutation::Legacy(_) => {
                    serde_json::json!({"operation": operation, "kind": "legacy"})
                }
            })
            .collect::<Vec<_>>()
            .into()
    }

    pub(super) fn reconcile_project(
        &mut self,
        owner: Uuid,
        operation: Uuid,
        phase: AllureMutation,
        outcome: ReconciliationOutcome,
    ) -> Result<(), IntegrationError> {
        let request = self
            .mutations
            .get(&self.scope)
            .and_then(|state| state.pending.get(&operation));
        if !matches!(request, Some(PendingMutation::Typed { owner: saved, phase: saved_phase, managed: false })
            if *saved == owner && *saved_phase == phase.phase())
        {
            return Err(IntegrationError::Allure(
                "no matching unresolved Allure project operation",
            ));
        }
        match outcome {
            ReconciliationOutcome::Unknown => Ok(()),
            ReconciliationOutcome::NoEffect => self.finish(owner, operation, false),
            ReconciliationOutcome::Applied => self.finish(owner, operation, true),
        }
    }

    fn persist(&self) -> Result<(), IntegrationError> {
        let json = serde_json::to_string(&self.mutations)?;
        if json.len() > 64 * 1024 {
            return Err(IntegrationError::Allure(
                "Allure mutation journal exceeded its size limit",
            ));
        }
        self.lease.mark_dirty(&json)?;
        Ok(())
    }
}

impl PublicationCheckpoint {
    pub(crate) fn confirm(&mut self, phase: AllureMutation) -> bool {
        match phase {
            AllureMutation::CreateProject if !self.created && !self.cleaned => self.created = true,
            AllureMutation::CleanResults if !self.cleaned => self.cleaned = true,
            AllureMutation::SendBatch(index)
                if self.cleaned
                    && self.batches.checked_add(1) == Some(index.get())
                    && index.get() <= self.plan.file_count.div_ceil(BATCH_SIZE) =>
            {
                self.batches = index.get();
            }
            _ => return false,
        }
        true
    }

    pub(crate) fn changed_results(&self) -> bool {
        self.created || self.cleaned
    }

    pub(crate) fn matches_results(
        &self,
        plan: &PublicationPlan,
        results: Option<ProjectResults>,
    ) -> bool {
        if self.batches > plan.files.len().div_ceil(BATCH_SIZE)
            || (!self.cleaned && self.batches != 0)
        {
            return false;
        }
        if self.cleaned {
            let history = plan
                .baseline
                .as_ref()
                .map_or_else(BTreeMap::new, |baseline| baseline.history.clone());
            let files = plan
                .files
                .iter()
                .take(self.batches.saturating_mul(BATCH_SIZE))
                .map(|file| (file.name.clone(), file.fingerprint.clone()))
                .collect();
            results == Some(ProjectResults { files, history })
        } else if self.created {
            results == Some(ProjectResults::default())
        } else {
            results == plan.baseline
        }
    }
}

impl PublicationPlan {
    pub(crate) fn reference(&self) -> Result<PublicationPlanRef, serde_json::Error> {
        Ok(PublicationPlanRef {
            scope: self.scope.clone(),
            owner: self.owner,
            guarded: self.guarded,
            file_count: self.files.len(),
            sha256: format!("{:x}", Sha256::digest(serde_json::to_vec(self)?)),
        })
    }

    pub(crate) fn properties(&self) -> Result<Vec<u8>, IntegrationError> {
        STANDARD
            .decode(&self.properties_base64)
            .map_err(|_| IntegrationError::Allure("invalid saved Allure properties"))
    }

    pub(crate) fn names(&self) -> Vec<String> {
        self.files.iter().map(|file| file.name.clone()).collect()
    }
}

pub(super) enum UploadBody {
    File(PathBuf),
    Properties,
}

pub(super) struct UploadFile {
    pub(super) name: String,
    pub(super) size: u64,
    pub(super) body: UploadBody,
}

pub(super) fn prepare_upload(
    root: &Path,
    files: &[PathBuf],
    properties: &[u8],
    scope: String,
    owner: Uuid,
    guarded: bool,
    baseline: Option<ProjectResults>,
    budget: &ScanBudget,
) -> Result<(PublicationPlan, Vec<Vec<UploadFile>>), IntegrationError> {
    let root = root.canonicalize()?;
    let mut entries = Vec::new();
    let mut upload = Vec::new();
    let mut names = BTreeSet::new();
    let properties_path = provenance::properties_name();
    for path in files.iter().filter(|path| !provenance::is_properties(path)) {
        budget.check()?;
        let relative = path
            .strip_prefix(&root)
            .map_err(|_| IntegrationError::UnsafeResult(path.clone()))?;
        let name = match relative.file_name().and_then(|name| name.to_str()) {
            Some("junit.xml") => {
                let relative = relative
                    .components()
                    .map(|part| part.as_os_str().to_string_lossy())
                    .collect::<Vec<_>>()
                    .join("/");
                format!("junit-{:x}.xml", Sha256::digest(relative.as_bytes()))
            }
            Some(name) if stable_server_name(name) => name.to_owned(),
            _ => return Err(IntegrationError::UnsafeResult(relative.to_path_buf())),
        };
        if !names.insert(name.to_ascii_lowercase()) {
            return Err(IntegrationError::DuplicateResult(name));
        }
        let fingerprint = ResultFingerprint::file(path, budget, MAX_SNAPSHOT_BYTES)?;
        upload.push(UploadFile {
            name: name.clone(),
            size: fingerprint.size,
            body: UploadBody::File(path.clone()),
        });
        entries.push(FileEntry { name, fingerprint });
    }
    if !names.insert(properties_path.to_ascii_lowercase()) {
        return Err(IntegrationError::DuplicateResult(properties_path.into()));
    }
    let fingerprint = ResultFingerprint::bytes(properties);
    upload.push(UploadFile {
        name: properties_path.into(),
        size: fingerprint.size,
        body: UploadBody::Properties,
    });
    entries.push(FileEntry {
        name: properties_path.into(),
        fingerprint,
    });
    if guarded {
        check_snapshot_limits(baseline.as_ref(), &entries)?;
    }
    let mut upload = upload.into_iter();
    let batches = std::iter::from_fn(|| {
        let batch: Vec<_> = upload.by_ref().take(BATCH_SIZE).collect();
        (!batch.is_empty()).then_some(batch)
    })
    .collect();
    Ok((
        PublicationPlan {
            scope,
            owner,
            guarded,
            baseline,
            files: entries,
            properties_base64: STANDARD.encode(properties),
        },
        batches,
    ))
}

fn check_snapshot_limits(
    baseline: Option<&ProjectResults>,
    files: &[FileEntry],
) -> Result<(), IntegrationError> {
    let history = baseline
        .into_iter()
        .flat_map(|results| results.history.values());
    if history.clone().count().saturating_add(files.len()) > MAX_SNAPSHOT_FILES {
        return Err(IntegrationError::Allure(
            "Allure results inventory exceeds the verification limit",
        ));
    }
    let within_limit = history
        .flatten()
        .map(|file| file.size)
        .chain(files.iter().map(|entry| entry.fingerprint.size))
        .try_fold(MAX_SNAPSHOT_BYTES, u64::checked_sub)
        .is_some();
    if !within_limit {
        return Err(IntegrationError::Allure(
            "Allure results inventory exceeds the verification limit",
        ));
    }
    Ok(())
}

fn stable_server_name(name: &str) -> bool {
    !name.is_empty()
        && name == name.trim_matches(['.', '_'])
        && name
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

pub(super) fn read_results(
    root: &Path,
    project: &str,
    budget: &ScanBudget,
) -> Result<Option<ProjectResults>, IntegrationError> {
    if !provenance::valid_project_id(project) || project == "default" {
        return Err(IntegrationError::Allure(
            "Allure project has no supported raw-results location",
        ));
    }
    crate::run_store::reject_absolute_reparse_chain(root)
        .map_err(|_| IntegrationError::UnsafeResult(root.to_path_buf()))?;
    let project_root = root.join(project);
    match fs::symlink_metadata(&project_root) {
        Ok(_) => {}
        Err(error) if error.kind() == io::ErrorKind::NotFound && root.is_dir() => return Ok(None),
        Err(error) => return Err(error.into()),
    }
    let results = project_root.join("results");
    reject_reparse_chain(root, &results)?;
    let mut snapshot = ProjectResults::default();
    let mut entries = 0;
    let mut bytes = 0;
    let mut pending = vec![results.clone()];
    while let Some(directory) = pending.pop() {
        budget.check()?;
        for entry in fs::read_dir(&directory)? {
            budget.check()?;
            let entry = entry?;
            let path = entry.path();
            reject_reparse_chain(root, &path)?;
            let name = entry
                .file_name()
                .into_string()
                .map_err(|_| IntegrationError::Allure("invalid Allure results filename"))?;
            let key = path
                .strip_prefix(&results)
                .expect("child of the results directory")
                .components()
                .map(|part| part.as_os_str().to_string_lossy())
                .collect::<Vec<_>>()
                .join("/");
            let metadata = fs::symlink_metadata(&path)?;
            entries += 1;
            if entries > MAX_SNAPSHOT_FILES {
                return Err(IntegrationError::Allure(
                    "Allure results inventory exceeds the verification limit",
                ));
            }
            if metadata.is_dir() && (key == "history" || key.starts_with("history/")) {
                snapshot.history.insert(key, None);
                pending.push(path);
            } else if metadata.is_file() {
                let fingerprint =
                    ResultFingerprint::file(&path, budget, MAX_SNAPSHOT_BYTES - bytes)?;
                bytes += fingerprint.size;
                if directory == results {
                    snapshot.files.insert(name, fingerprint);
                } else {
                    snapshot.history.insert(key, Some(fingerprint));
                }
            } else {
                return Err(IntegrationError::Allure(
                    "unexpected object in Allure results",
                ));
            }
        }
    }
    budget.check()?;
    Ok(Some(snapshot))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::infobase::lock::{DatabaseLockKey, LockOwner, acquire};
    use std::time::Duration;

    #[test]
    fn planned_snapshot_counts_retained_history_and_generated_properties() {
        let mut baseline = ProjectResults::default();
        baseline.files.insert(
            "to-be-cleaned".into(),
            ResultFingerprint {
                size: MAX_SNAPSHOT_BYTES,
                sha256: String::new(),
            },
        );
        baseline.history.insert("history".into(), None);
        baseline.history.insert(
            "history/history.json".into(),
            Some(ResultFingerprint {
                size: MAX_SNAPSHOT_BYTES - 1,
                sha256: String::new(),
            }),
        );
        let mut files = vec![FileEntry {
            name: "environment.properties".into(),
            fingerprint: ResultFingerprint::bytes(b"x"),
        }];
        assert!(check_snapshot_limits(Some(&baseline), &files).is_ok());
        files[0].fingerprint.size += 1;
        assert!(check_snapshot_limits(Some(&baseline), &files).is_err());
        files[0].fingerprint.size = 1;
        for index in 0..MAX_SNAPSHOT_FILES - 3 {
            baseline.history.insert(format!("history/{index}"), None);
        }
        assert!(check_snapshot_limits(Some(&baseline), &files).is_ok());
        baseline.history.insert("history/extra".into(), None);
        assert!(check_snapshot_limits(Some(&baseline), &files).is_err());
    }

    #[tokio::test]
    async fn filesystem_scan_observes_cancellation_and_deadline() {
        let cancellation = CancellationToken::new();
        let past = Instant::now();
        assert!(matches!(
            scan(&cancellation, past, |_| panic!("expired scan started")).await as Result<(), _>,
            Err(IntegrationError::Deadline)
        ));
        let cancel_during_work = cancellation.clone();
        assert!(matches!(
            scan(
                &cancellation,
                Instant::now() + Duration::from_secs(30),
                move |budget| {
                    cancel_during_work.cancel();
                    budget.check()
                }
            )
            .await,
            Err(IntegrationError::Cancelled)
        ));
    }

    #[test]
    fn recovery_publication_plan_caps_batches_and_verifies_bytes() {
        let directory = tempfile::tempdir().unwrap();
        let staged = directory.path().join("stage");
        fs::create_dir(&staged).unwrap();
        for index in 0..100 {
            fs::write(staged.join(format!("{index}.json")), index.to_string()).unwrap();
        }
        let candidates = (0..100)
            .map(|index| staged.join(format!("{index}.json")))
            .collect::<Vec<_>>();
        let files = super::super::collect_result_files(&staged, &candidates).unwrap();
        let owner = Uuid::new_v4();
        let budget = ScanBudget::new(
            &CancellationToken::new(),
            Instant::now() + Duration::from_secs(30),
        );
        let prepare = |files: &[PathBuf]| {
            prepare_upload(
                &staged,
                files,
                b"v8ci.run.partial=true",
                "scope".into(),
                owner,
                true,
                Some(ProjectResults::default()),
                &budget,
            )
        };
        let (plan, batches) = prepare(&files).unwrap();
        assert_eq!(batches.iter().map(Vec::len).collect::<Vec<_>>(), [100, 1]);
        assert_eq!(batches[1][0].name, "environment.properties");
        assert_eq!(plan, prepare(&files).unwrap().0);
        fs::write(&files[0], b"changed").unwrap();
        assert_ne!(plan, prepare(&files).unwrap().0);
        let mut duplicate = files.clone();
        duplicate.push(files[0].clone());
        assert!(matches!(
            prepare(&duplicate),
            Err(IntegrationError::DuplicateResult(_))
        ));
    }

    #[test]
    fn allure_recovery_rejects_foreign_or_unverifiable_results() {
        let directory = tempfile::tempdir().unwrap();
        let results = directory.path().join("ci-test/results");
        fs::create_dir_all(results.join("history")).unwrap();
        fs::write(results.join("history/history.json"), b"previous history").unwrap();
        let budget = ScanBudget::new(
            &CancellationToken::new(),
            Instant::now() + Duration::from_secs(30),
        );
        let baseline = read_results(directory.path(), "ci-test", &budget).unwrap();
        let plan = PublicationPlan {
            scope: "scope".into(),
            owner: Uuid::new_v4(),
            guarded: true,
            baseline,
            files: vec![FileEntry {
                name: "test.json".into(),
                fingerprint: ResultFingerprint::bytes(b"valid"),
            }],
            properties_base64: String::new(),
        };
        let mut checkpoint = PublicationCheckpoint {
            plan: plan.reference().unwrap(),
            created: false,
            cleaned: true,
            batches: 1,
            touched: true,
            revision: None,
        };
        assert!(!checkpoint.matches_results(
            &plan,
            read_results(directory.path(), "ci-test", &budget).unwrap()
        ));
        fs::write(results.join("test.json"), b"valid").unwrap();
        assert!(checkpoint.matches_results(
            &plan,
            read_results(directory.path(), "ci-test", &budget).unwrap()
        ));
        fs::write(results.join("test.json"), b"other").unwrap();
        assert!(!checkpoint.matches_results(
            &plan,
            read_results(directory.path(), "ci-test", &budget).unwrap()
        ));
        fs::write(results.join("test.json"), b"valid").unwrap();
        fs::write(results.join("foreign.json"), b"x").unwrap();
        assert!(!checkpoint.matches_results(
            &plan,
            read_results(directory.path(), "ci-test", &budget).unwrap()
        ));
        fs::create_dir(results.join("unexpected")).unwrap();
        assert!(read_results(directory.path(), "ci-test", &budget).is_err());
        assert!(read_results(directory.path(), "..", &budget).is_err());
        assert!(!checkpoint.confirm(AllureMutation::SendBatch(NonZeroUsize::new(2).unwrap())));

        let key = DatabaseLockKey::new("allure", "ci-test").unwrap();
        let owner = LockOwner {
            run_id: "test".into(),
            host: "test".into(),
        };
        let lease = acquire(directory.path(), &key, &owner, Duration::from_secs(1)).unwrap();
        let mut journal = ProjectJournal::open(&lease, "scope".into()).unwrap();
        let own = checkpoint.plan.owner;
        let foreign = Uuid::new_v4();
        let operation = Uuid::new_v4();
        let phase = AllureMutation::CleanResults;
        let delete = AllureMutation::DeleteProject;
        assert!(journal.revision().is_none());
        journal.reconcile(own, operation, false, None).unwrap();
        journal.begin(own, operation, phase, true).unwrap();
        assert!(
            journal
                .begin(foreign, Uuid::new_v4(), delete, false)
                .is_err()
        );
        assert!(
            journal
                .reconcile_project(own, operation, phase, ReconciliationOutcome::Applied)
                .is_err()
        );
        drop(lease);
        let lease = acquire(directory.path(), &key, &owner, Duration::from_secs(1)).unwrap();
        let mut journal = ProjectJournal::open(&lease, "scope".into()).unwrap();
        assert!(journal.require_idle().is_err());
        journal.finish(own, operation, true).unwrap();
        let owned_revision = journal.revision();
        assert_eq!(owned_revision.unwrap().owner, own);
        let denied = Uuid::new_v4();
        journal.begin(foreign, denied, phase, false).unwrap();
        assert!(journal.begin(own, Uuid::new_v4(), phase, true).is_err());
        assert!(journal.begin(own, Uuid::new_v4(), phase, false).is_err());
        assert_eq!(journal.pending_requests()[0]["kind"], "project");
        assert!(
            journal
                .reconcile_project(foreign, denied, delete, ReconciliationOutcome::NoEffect)
                .is_err()
        );
        assert!(
            journal
                .reconcile_project(own, denied, phase, ReconciliationOutcome::NoEffect)
                .is_err()
        );
        journal
            .reconcile_project(foreign, denied, phase, ReconciliationOutcome::Unknown)
            .unwrap();
        assert!(journal.require_idle().is_err());
        journal
            .reconcile_project(foreign, denied, phase, ReconciliationOutcome::NoEffect)
            .unwrap();
        assert_eq!(journal.revision(), owned_revision);
        let deleted = Uuid::new_v4();
        journal.begin(foreign, deleted, delete, false).unwrap();
        journal
            .reconcile_project(foreign, deleted, delete, ReconciliationOutcome::Applied)
            .unwrap();
        assert!(journal.require_idle().is_ok());
        assert_eq!(journal.revision().unwrap().operation, deleted);
        assert!(
            journal
                .reconcile(own, operation, false, owned_revision)
                .is_err()
        );
        let legacy = serde_json::json!({"scope":{"last_applied":null,"pending":{deleted.to_string():foreign}}});
        lease.mark_dirty(&legacy.to_string()).unwrap();
        let mut journal = ProjectJournal::open(&lease, "scope".into()).unwrap();
        assert_eq!(journal.pending_requests()[0]["kind"], "legacy");
        assert!(
            journal
                .reconcile_project(foreign, deleted, delete, ReconciliationOutcome::Applied)
                .is_err()
        );
        lease.clear_dirty().unwrap();
        assert!(ProjectJournal::open(&lease, "scope".into()).unwrap().revision().is_none());
        lease.mark_dirty("invalid journal").unwrap();
        assert!(ProjectJournal::open(&lease, "scope".into()).is_err());
    }
}
