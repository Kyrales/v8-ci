use super::{IntegrationError, provenance, reject_reparse_chain};
use crate::infobase::lock::DatabaseLockLease;
use base64::{Engine as _, engine::general_purpose::STANDARD};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File};
use std::io;
use std::num::NonZeroUsize;
use std::path::{Path, PathBuf};
use uuid::Uuid;

const BATCH_SIZE: usize = 100;
const MAX_SNAPSHOT_FILES: usize = 32_768;
const MAX_SNAPSHOT_BYTES: u64 = 2 * 1024 * 1024 * 1024;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum AllureMutation {
    CreateProject,
    CleanResults,
    SendBatch(NonZeroUsize),
    GenerateReport,
}

impl AllureMutation {
    pub(crate) fn phase(self) -> String {
        match self {
            Self::CreateProject => "create-project".to_owned(),
            Self::CleanResults => "clean-results".to_owned(),
            Self::SendBatch(index) => format!("send-results/{index}"),
            Self::GenerateReport => "generate-report".to_owned(),
        }
    }

    pub(crate) fn parse(phase: &str) -> Option<Self> {
        match phase {
            "create-project" => Some(Self::CreateProject),
            "clean-results" => Some(Self::CleanResults),
            "generate-report" => Some(Self::GenerateReport),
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

    fn file(path: &Path) -> io::Result<Self> {
        let mut file = File::open(path)?;
        let mut sha256 = Sha256::new();
        let size = io::copy(&mut file, &mut sha256)?;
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
    pending: BTreeMap<Uuid, Uuid>,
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

    pub(super) fn begin(&mut self, owner: Uuid, operation: Uuid) -> Result<(), IntegrationError> {
        self.mutations
            .entry(self.scope.clone())
            .or_default()
            .pending
            .insert(operation, owner);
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
            .filter(|state| state.pending.get(&operation) == Some(&owner))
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
            .is_some_and(|state| state.pending.get(&operation) == Some(&owner))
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
            .is_some_and(|state| state.pending.get(&operation) == Some(&owner))
        {
            // The operator confirmed a saved report. Preserve a newer writer's revision.
            return self.finish(owner, operation, self.revision() == previous);
        }
        Ok(())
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
) -> Result<(PublicationPlan, Vec<Vec<UploadFile>>), IntegrationError> {
    let root = root.canonicalize()?;
    let mut entries = Vec::new();
    let mut upload = Vec::new();
    let mut names = BTreeSet::new();
    let properties_path = provenance::properties_name();
    for path in files.iter().filter(|path| !provenance::is_properties(path)) {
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
        let fingerprint = ResultFingerprint::file(path)?;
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
        for entry in fs::read_dir(&directory)? {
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
            bytes += metadata.len().min(MAX_SNAPSHOT_BYTES + 1);
            if entries > MAX_SNAPSHOT_FILES || bytes > MAX_SNAPSHOT_BYTES {
                return Err(IntegrationError::Allure(
                    "Allure results inventory exceeds the verification limit",
                ));
            }
            if metadata.is_dir() && (key == "history" || key.starts_with("history/")) {
                snapshot.history.insert(key, None);
                pending.push(path);
            } else if metadata.is_file() && directory == results {
                snapshot.files.insert(name, ResultFingerprint::file(&path)?);
            } else if metadata.is_file() {
                snapshot
                    .history
                    .insert(key, Some(ResultFingerprint::file(&path)?));
            } else {
                return Err(IntegrationError::Allure(
                    "unexpected object in Allure results",
                ));
            }
        }
    }
    Ok(Some(snapshot))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::infobase::lock::{DatabaseLockKey, LockOwner, acquire};
    use std::time::Duration;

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
        let prepare = |files: &[PathBuf]| {
            prepare_upload(
                &staged,
                files,
                b"v8ci.run.partial=true",
                "scope".into(),
                owner,
                true,
                Some(ProjectResults::default()),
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
        let baseline = read_results(directory.path(), "ci-test").unwrap();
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
        assert!(
            !checkpoint.matches_results(&plan, read_results(directory.path(), "ci-test").unwrap())
        );
        fs::write(results.join("test.json"), b"valid").unwrap();
        assert!(
            checkpoint.matches_results(&plan, read_results(directory.path(), "ci-test").unwrap())
        );
        fs::write(results.join("test.json"), b"other").unwrap();
        assert!(
            !checkpoint.matches_results(&plan, read_results(directory.path(), "ci-test").unwrap())
        );
        fs::write(results.join("test.json"), b"valid").unwrap();
        fs::write(results.join("foreign.json"), b"x").unwrap();
        assert!(
            !checkpoint.matches_results(&plan, read_results(directory.path(), "ci-test").unwrap())
        );
        fs::create_dir(results.join("unexpected")).unwrap();
        assert!(read_results(directory.path(), "ci-test").is_err());
        assert!(read_results(directory.path(), "..").is_err());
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
        assert!(journal.revision().is_none());
        journal.reconcile(own, operation, false, None).unwrap();
        journal.begin(own, operation).unwrap();
        assert!(journal.require_idle().is_err());
        assert!(journal.finish(foreign, operation, false).is_err());
        drop(lease);
        let lease = acquire(directory.path(), &key, &owner, Duration::from_secs(1)).unwrap();
        let mut journal = ProjectJournal::open(&lease, "scope".into()).unwrap();
        assert!(journal.require_idle().is_err());
        journal.finish(own, operation, true).unwrap();
        let owned_revision = journal.revision();
        assert_eq!(owned_revision.unwrap().owner, own);
        let denied = Uuid::new_v4();
        journal.begin(foreign, denied).unwrap();
        journal.finish(foreign, denied, false).unwrap();
        assert_eq!(journal.revision(), owned_revision);
        let ambiguous = Uuid::new_v4();
        journal.begin(foreign, ambiguous).unwrap();
        journal.begin(own, operation).unwrap();
        journal.finish(own, operation, true).unwrap();
        assert!(journal.require_idle().is_err());
        journal.finish(foreign, ambiguous, true).unwrap();
        assert_ne!(journal.revision(), owned_revision);
        let previous = journal.revision();
        let interrupted = Uuid::new_v4();
        let replacement = Uuid::new_v4();
        journal.begin(own, interrupted).unwrap();
        journal.begin(foreign, replacement).unwrap();
        journal.finish(foreign, replacement, true).unwrap();
        journal.reconcile(own, interrupted, true, previous).unwrap();
        assert!(journal.require_idle().is_ok());
        assert_eq!(journal.revision().unwrap().operation, replacement);
        assert!(
            journal
                .reconcile(own, operation, false, owned_revision)
                .is_err()
        );
        lease.clear_dirty().unwrap();
        assert!(ProjectJournal::open(&lease, "scope".into()).unwrap().revision().is_none());
        lease.mark_dirty("invalid journal").unwrap();
        assert!(ProjectJournal::open(&lease, "scope".into()).is_err());
    }
}
