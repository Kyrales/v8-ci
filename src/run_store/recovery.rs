use super::*;
use crate::cli::ReconciliationOutcome;
use crate::executor::DockerIdentity;
use crate::integrations::ReportPublication;
use crate::integrations::allure::recovery::{
    AllureMutation, ProjectRevision, PublicationCheckpoint, PublicationPlan,
};

pub(crate) const RECOVERY_RESULT_PATH: &str = "results/publications/report.publish/result.json";
pub(crate) const RECOVERY_HTML_PATH: &str = "results/publications/report.publish/report.html";
const ALLURE_PLAN_PATH: &str = "allure-publication-plan.json";

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(crate) struct GraphRecovery {
    pub(crate) exit: AppExitCode,
    pub(crate) report: Option<RecoveryPublication>,
    pub(crate) cleanup: Option<StepId>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(crate) result_sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(crate) result_staging: Option<Uuid>,
    #[serde(default, skip_serializing_if = "BTreeSet::is_empty")]
    pub(crate) reconciled_containers: BTreeSet<Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(crate) initial_handoff: Option<InitialHandoff>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(crate) reconciliation: Option<PublicationReconciliation>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub(crate) publication_checkpoint: Option<PublicationCheckpoint>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub(crate) struct PublicationReconciliation {
    pub(crate) operation: Uuid,
    pub(crate) phase: String,
    pub(crate) outcome: ReconciliationOutcome,
    report_url_sha256: Option<String>,
    #[serde(default)]
    pub(crate) previous_revision: Option<ProjectRevision>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(crate) struct InitialHandoff {
    pub(crate) target: String,
    pub(crate) manifest: crate::continuation::HandoffManifestV1,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub(crate) enum RecoveryPublication {
    Sending {
        operation: Uuid,
        project: String,
        phase: String,
        unix_ms: u64,
    },
    Generated(ReportPublication),
    Complete,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(super) struct CleanupBlocker {
    step: StepId,
    attempt: u32,
    consumer: Option<String>,
    docker_test: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    prepare_workspace_nonce: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(crate) struct ContainerObservation {
    pub(crate) stage: StepId,
    pub(crate) attempt: u32,
    pub(crate) operation: Uuid,
    pub(crate) id: String,
    pub(crate) name: String,
    pub(crate) docker: DockerIdentity,
    #[serde(default)]
    pub(crate) step_label: String,
    #[serde(default)]
    pub(crate) confirmed: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub(crate) confirmation_write_failed: bool,
}

fn recovery_result_staging_path(staging: Uuid) -> PathBuf {
    Path::new("staging")
        .join(staging.to_string())
        .join("report.json")
}

impl RunRecord {
    pub(super) fn blocks_graph_cleanup(&self) -> bool {
        match &self.graph_recovery {
            Some(recovery) => recovery.cleanup.is_none(),
            None => {
                !self.cleanup_blockers.is_empty()
                    || self
                        .container_observations
                        .iter()
                        .any(|entry| !entry.confirmed || entry.confirmation_write_failed)
            }
        }
    }
}

impl RunStore {
    pub(crate) fn mark_final_segment_without_export(
        &mut self,
        generation: u64,
    ) -> Result<(), RunStoreError> {
        self.record.final_segment_without_export = Some(generation);
        self.persist()
    }

    pub(crate) fn reopen_failed_final_segment(
        &mut self,
        generations: &crate::continuation::GenerationStore,
    ) -> Result<(), RunStoreError> {
        if let Some(generation) = self.record.final_segment_without_export
            && matches!(self.record.lifecycle, RunLifecycle::CleanupPending)
            && self.record.graph_recovery.is_some()
        {
            generations
                .reopen_failed_final_segment(generation)
                .map_err(|_| RunStoreError::InvalidGeneration)?;
            self.record.handoff_targets.remove(&generation);
            self.record.final_segment_without_export = None;
            self.persist()?;
        }
        Ok(())
    }

    pub(crate) fn handoff_target(&self, generation: u64) -> Option<&StepId> {
        self.record.handoff_targets.get(&generation)
    }

    pub(crate) fn remember_handoff_target(
        &mut self,
        generation: u64,
        step: &StepId,
    ) -> Result<(), RunStoreError> {
        if let Some(expected) = self.handoff_target(generation) {
            return if expected == step {
                Ok(())
            } else {
                Err(RunStoreError::InvalidGeneration)
            };
        }
        self.record.handoff_targets.insert(generation, step.clone());
        self.persist()
    }

    pub(crate) fn remember_handoff(
        &mut self,
        manifest: &crate::continuation::HandoffManifestV1,
    ) -> Result<(), RunStoreError> {
        let digest = manifest_digest(manifest)?;
        if let Some(expected) = self.record.handoff_manifests.get(&manifest.generation) {
            return if expected == &digest {
                Ok(())
            } else {
                Err(RunStoreError::InvalidGeneration)
            };
        }
        self.record
            .handoff_manifests
            .insert(manifest.generation, digest);
        self.persist()
    }

    pub(crate) fn remember_initial_handoff(
        &mut self,
        manifest: &crate::continuation::HandoffManifestV1,
        target: &str,
    ) -> Result<(), RunStoreError> {
        if let Some(recovery) = self.record.graph_recovery.as_mut() {
            recovery.initial_handoff = Some(InitialHandoff {
                target: target.to_owned(),
                manifest: manifest.clone(),
            });
        }
        self.remember_handoff(manifest)
    }

    pub(crate) fn verify_handoff(
        &self,
        manifest: &crate::continuation::HandoffManifestV1,
    ) -> Result<(), RunStoreError> {
        match self.record.handoff_manifests.get(&manifest.generation) {
            Some(expected) if *expected == manifest_digest(manifest)? => Ok(()),
            None if self.record.handoff_manifests.is_empty()
                && self.record.graph_recovery.is_none() =>
            {
                Ok(())
            }
            _ => Err(RunStoreError::InvalidGeneration),
        }
    }

    pub(crate) fn has_handoff_manifest(&self, generation: u64) -> bool {
        self.record.handoff_manifests.contains_key(&generation)
    }

    pub(crate) fn begin_recovery_cleanup(
        &mut self,
        step: &StepId,
        enabled: bool,
    ) -> Result<(), RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending)
            || self.workspace_pending()
            || self.record.server_barrier.is_some()
            || !self.record.server_group_barriers.is_empty()
        {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        self.verify_reservation()?;
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        recovery.cleanup = Some(step.clone());
        self.record.lifecycle = RunLifecycle::Terminalizing {
            requested: recovery.exit,
            retain: !enabled || self.record.cleanup_intent == CleanupIntent::NotSelected,
        };
        self.persist()
    }

    pub(crate) fn finish_recovery_cleanup(
        &mut self,
        step: &StepId,
    ) -> Result<AppExitCode, RunStoreError> {
        self.record
            .graph_recovery
            .as_ref()
            .filter(|recovery| recovery.cleanup.as_ref() == Some(step))
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        let (exit, retain) = match self.record.lifecycle {
            RunLifecycle::Terminal { exit, .. } => return Ok(exit),
            RunLifecycle::Terminalizing { requested, retain } => (requested, retain),
            _ => return Err(RunStoreError::GraphRecoveryRequired),
        };
        if retain {
            self.record.cleanup = Some(CleanupOutcome::retained(&self.record.database_payloads));
        } else {
            if !self.record.database_payloads.is_empty()
                && !self.cleanup_infobases_unchecked()?.remaining.is_empty()
            {
                return Err(RunStoreError::GraphRecoveryRequired);
            }
            self.release_reservation()?;
            if self.record.cleanup.is_none() {
                self.record.cleanup = Some(CleanupOutcome::from_entries(Vec::new(), false));
            }
        }
        self.record.terminal_exit = Some(exit);
        self.record.duration_ms = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
            .saturating_sub(self.record.started_unix_ms);
        self.record.lifecycle = RunLifecycle::Terminal {
            exit,
            retained: retain,
        };
        self.persist()?;
        Ok(exit)
    }

    pub(crate) fn resume_recovery_result(&mut self) -> Result<bool, RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending)
            || self.record.graph_recovery.is_none()
        {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        self.recover_publication()?;
        let recovery = self.record.graph_recovery.as_ref().unwrap();
        let destination = ArtifactDestination::new(Path::new(RECOVERY_RESULT_PATH))?;
        if let Some(expected) = &recovery.result_sha256 {
            if self.has_verified_recovery_result(expected)? {
                self.recovery_report(RecoveryPublication::Complete)?;
                return Ok(true);
            }
            let staging = recovery
                .result_staging
                .ok_or(RunStoreError::GraphRecoveryRequired)?;
            let relative = recovery_result_staging_path(staging);
            let expected = expected.clone();
            self.publish_artifact_unchecked(
                &self.root.join(relative),
                &destination,
                Some(&expected),
            )?;
            self.recovery_report(RecoveryPublication::Complete)?;
            return Ok(true);
        }
        Ok(false)
    }

    fn has_verified_recovery_result(&self, expected: &str) -> Result<bool, RunStoreError> {
        Ok(self
            .record
            .artifacts
            .get(RECOVERY_RESULT_PATH)
            .is_some_and(|entry| entry.sha256 == expected)
            && self.registered_artifact_path(RECOVERY_RESULT_PATH)?.is_some())
    }

    pub(crate) fn verify_completed_recovery_result(&self) -> Result<(), RunStoreError> {
        let expected = self
            .graph_recovery()
            .and_then(|recovery| recovery.result_sha256.as_deref())
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        if !self.has_verified_recovery_result(expected)? {
            return Err(RunStoreError::InvalidArtifactSource {
                path: PathBuf::from(RECOVERY_RESULT_PATH),
            });
        }
        Ok(())
    }

    pub(crate) fn publish_recovery_result(
        &mut self,
        value: &serde_json::Value,
    ) -> Result<(), RunStoreError> {
        if self.resume_recovery_result()? {
            return Ok(());
        }
        let destination = ArtifactDestination::new(Path::new(RECOVERY_RESULT_PATH))?;
        let staging = Uuid::new_v4();
        let relative = recovery_result_staging_path(staging);
        ensure_parent_dirs(&self.dir, &self.root, &relative)?;
        atomic_json(&self.dir, &self.root, &relative, value)?;
        let digest = hash_file(&self.dir, &relative)?;
        let recovery = self.record.graph_recovery.as_mut().unwrap();
        recovery.result_sha256 = Some(digest.clone());
        recovery.result_staging = Some(staging);
        self.persist()?;
        self.publish_artifact_unchecked(&self.root.join(relative), &destination, Some(&digest))?;
        self.recovery_report(RecoveryPublication::Complete)
    }

    pub(crate) fn redact_recovery_publication(&self, publication: &mut ReportPublication) {
        if let ReportPublication::Published {
            project_id,
            report_url,
            files,
            ..
        } = publication
        {
            *project_id = self.redactions.redact(project_id);
            *report_url = self.redactions.redact(report_url);
            for file in files {
                *file = self.redactions.redact(file);
            }
        }
    }

    pub(crate) fn save_full_recovery_report(&self, report: &serde_json::Value) -> Result<(), RunStoreError> {
        atomic_json(&self.dir, &self.root, Path::new("recovery-report.full.json"), report)
    }

    pub(crate) fn projected_recovery_export(
        &self,
        html_size: Option<u64>,
        result: &serde_json::Value,
    ) -> Result<(Vec<ArtifactMetadata>, Vec<u8>), RunStoreError> {
        let result_size = serde_json::to_vec_pretty(result)?.len() as u64;
        let metadata = |relative_path: &str, size| ArtifactMetadata {
            relative_path: relative_path.to_owned(),
            size,
            sha256: "0".repeat(64),
        };
        let mut artifacts = vec![metadata(RECOVERY_RESULT_PATH, result_size)];
        if let Some(size) = html_size {
            artifacts.push(metadata(RECOVERY_HTML_PATH, size));
        }
        let mut record = self.record.clone();
        let recovery = record.graph_recovery.as_mut().ok_or(RunStoreError::GraphRecoveryRequired)?;
        recovery.report = Some(RecoveryPublication::Complete);
        recovery.result_sha256 = Some("0".repeat(64));
        recovery.result_staging = Some(Uuid::nil());
        record.version = u64::MAX;
        // A subsequent ExportOnly invocation also reads the new receipt.
        record.handoff_manifests.insert(u64::MAX, "0".repeat(64));
        for artifact in &artifacts {
            record.artifacts.insert(artifact.relative_path.clone(), artifact.clone());
        }
        Ok((artifacts, serde_json::to_vec_pretty(&record)?))
    }

    pub(crate) fn publish_recovery_html(&mut self, bytes: &[u8]) -> Result<(), RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending)
            || !self.record.graph_recovery.as_ref().is_some_and(|recovery| {
                matches!(recovery.report, Some(RecoveryPublication::Generated(_)))
            })
        {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        let relative = Path::new("staging")
            .join(Uuid::new_v4().to_string())
            .join("report.html");
        ensure_parent_dirs(&self.dir, &self.root, &relative)?;
        let mut options = CapOpenOptions::new();
        options
            .write(true)
            .create_new(true)
            .follow(FollowSymlinks::No);
        let mut file = self
            .dir
            .open_with(&relative, &options)
            .map_err(|error| io_error("stage partial report HTML", &relative, error))?;
        file.write_all(bytes)
            .map_err(|error| io_error("write partial report HTML", &relative, error))?;
        drop(file);
        let destination = ArtifactDestination::new(Path::new(RECOVERY_HTML_PATH))?;
        self.publish_artifact_unchecked(&self.root.join(relative), &destination, None)?;
        Ok(())
    }

    pub(crate) fn recovery_artifact_bytes(
        &self,
        artifact: &ArtifactMetadata,
    ) -> Result<Vec<u8>, RunStoreError> {
        let relative = safe_relative(Path::new(&artifact.relative_path))?;
        reject_reparse_chain(&self.dir, &relative)?;
        let mut options = CapOpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let input = self
            .dir
            .open_with(&relative, &options)
            .map_err(|error| io_error("open recovery artifact", &relative, error))?;
        let mut bytes = Vec::new();
        input
            .take(artifact.size.saturating_add(1))
            .read_to_end(&mut bytes)
            .map_err(|error| io_error("read recovery artifact", &relative, error))?;
        if bytes.len() as u64 != artifact.size
            || format!("{:x}", Sha256::digest(&bytes)) != artifact.sha256
        {
            return Err(RunStoreError::InvalidArtifactSource { path: relative });
        }
        Ok(bytes)
    }
    pub(crate) fn record_cleanup_blocker(
        &mut self,
        step: &StepId,
        attempt: u32,
        consumer: Option<&str>,
        docker_test: bool,
        prepare: bool,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record graph cleanup blocker")?;
        let prepare_workspace_nonce = self
            .prepare_workspace()
            .filter(|workspace| prepare && workspace.is_pending() && workspace.attempt == attempt)
            .map(|workspace| workspace.nonce.clone());
        self.record.cleanup_blockers.push(CleanupBlocker {
            step: step.clone(),
            attempt,
            consumer: consumer.map(str::to_owned),
            docker_test,
            prepare_workspace_nonce,
        });
        self.persist()
    }

    pub(crate) fn observe_test_container(
        &mut self,
        observation: ContainerObservation,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record Docker test container")?;
        if self.docker_identity() != Some(&observation.docker)
            || observation.attempt == 0
            || self.record.states.get(observation.stage.as_str()) != Some(&StepState::Running)
            || self
                .record
                .container_observations
                .iter()
                .any(|entry| entry.operation == observation.operation)
        {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        self.record.container_observations.push(observation);
        if let Err(error) = self.persist() {
            self.record.container_observations.pop();
            return Err(error);
        }
        Ok(())
    }

    pub(crate) fn confirm_test_container(&mut self, operation: Uuid) -> Result<(), RunStoreError> {
        let Some(index) = self
            .record
            .container_observations
            .iter()
            .position(|entry| entry.operation == operation)
        else {
            return Ok(());
        };
        self.record.container_observations[index].confirmed = true;
        if let Err(error) = self.persist() {
            // A later scheduler write can save this proof together with the blocker.
            self.record.container_observations[index].confirmation_write_failed = true;
            return Err(error);
        }
        Ok(())
    }

    pub(crate) fn record_observed_container_id(
        &mut self,
        operation: Uuid,
        name: &str,
        id: &str,
    ) -> Result<(), RunStoreError> {
        let entry = self
            .record
            .container_observations
            .iter_mut()
            .find(|entry| {
                entry.operation == operation
                    && entry.name == name
                    && entry.id.is_empty()
                    && !entry.confirmed
            })
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        entry.id = id.to_owned();
        self.persist()
    }

    pub(crate) fn recovery_containers(&self) -> Result<Vec<ContainerObservation>, RunStoreError> {
        let blockers = &self.record.cleanup_blockers;
        if blockers.is_empty()
            || blockers
                .iter()
                .any(|blocker| !blocker.docker_test && !self.matches_prepare_workspace(blocker))
            || self.record.container_observations.iter().any(|entry| {
                (!entry.confirmed || entry.confirmation_write_failed)
                    && !blockers.iter().any(|blocker| {
                        blocker.step == entry.stage && blocker.attempt == entry.attempt
                    })
            })
            || self.record.va_unsafe_groups.iter().any(|group| {
                !blockers
                    .iter()
                    .any(|blocker| blocker.consumer.as_ref() == Some(group))
            })
            || self.record.attempt_history.iter().any(|(step, attempts)| {
                attempts.iter().any(|attempt| {
                    attempt.reason.as_ref().is_some_and(|reason| {
                        matches!(
                            reason.code.as_str(),
                            "test.cleanup-uncertain" | "runner.cleanup-uncertain"
                        ) && !blockers.iter().any(|blocker| {
                            blocker.step.as_str() == step && blocker.attempt == attempt.attempt
                        })
                    })
                })
            })
            || self.record.errors.iter().any(|error| {
                error.code == "test.cleanup-uncertain"
                    && !error.step.as_ref().is_some_and(|step| {
                        blockers.iter().any(|blocker| blocker.step.as_str() == step)
                    })
            })
        {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        let observed = blockers
            .iter()
            .filter(|blocker| blocker.docker_test)
            .map(|blocker| {
                let mut observed = self.record.container_observations.iter().filter(|entry| {
                    entry.stage == blocker.step
                        && entry.attempt == blocker.attempt
                        && (!entry.confirmed || entry.confirmation_write_failed)
                });
                let first = observed
                    .next()
                    .ok_or(RunStoreError::GraphRecoveryRequired)?;
                if observed.next().is_some() || self.docker_identity() != Some(&first.docker) {
                    return Err(RunStoreError::GraphRecoveryRequired);
                }
                Ok(first.clone())
            })
            .collect::<Result<Vec<_>, _>>()?;
        Ok(observed
            .into_iter()
            .filter(|entry| {
                !entry.confirmed && !self.graph_recovery().is_some_and(|recovery| {
                    recovery.reconciled_containers.contains(&entry.operation)
                })
            })
            .collect())
    }

    pub(crate) fn record_reconciled_container(
        &mut self,
        operation: Uuid,
    ) -> Result<(), RunStoreError> {
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        recovery.reconciled_containers.insert(operation);
        self.persist()
    }

    fn matches_prepare_workspace(&self, blocker: &CleanupBlocker) -> bool {
        self.prepare_workspace().is_some_and(|workspace| {
            blocker.prepare_workspace_nonce.as_ref() == Some(&workspace.nonce)
                && workspace.attempt == blocker.attempt
                && self
                    .identity()
                    .is_some_and(|identity| identity.run_id == workspace.run_id)
                && self.docker_identity() == Some(&workspace.docker_identity)
        })
    }

    pub(crate) fn recovery_report(
        &mut self,
        mut report: RecoveryPublication,
    ) -> Result<(), RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending) {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        if let RecoveryPublication::Sending { project, .. } = &mut report {
            *project = self.redactions.redact(project);
        }
        if let RecoveryPublication::Generated(publication) = &mut report {
            self.redact_recovery_publication(publication);
        }
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        if matches!(report, RecoveryPublication::Sending { .. }) {
            recovery.reconciliation = None;
            if let Some(checkpoint) = &mut recovery.publication_checkpoint {
                checkpoint.touched = true;
            }
        }
        recovery.report = Some(report);
        self.persist()
    }

    pub(crate) fn reconcile_recovery_publication(
        &mut self,
        operation: Uuid,
        phase: &str,
        outcome: ReconciliationOutcome,
        mut publication: Option<ReportPublication>,
    ) -> Result<(), RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending) {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        if (phase == "generate-report" && outcome == ReconciliationOutcome::Applied)
            != matches!(publication, Some(ReportPublication::Published { .. }))
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        if let Some(result) = &mut publication {
            self.redact_recovery_publication(result);
        }
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        let report_url_sha256 = match &publication {
            Some(ReportPublication::Published { report_url, .. }) =>
                Some(format!("{:x}", Sha256::digest(report_url.as_bytes()))),
            _ => None,
        };
        let decision = PublicationReconciliation {
            operation,
            phase: phase.to_owned(),
            outcome,
            report_url_sha256,
            previous_revision: recovery.reconciliation.as_ref().map_or_else(
                || recovery.publication_checkpoint.as_ref().and_then(|checkpoint| checkpoint.revision),
                |saved| saved.previous_revision,
            ),
        };
        if let Some(saved) = &recovery.reconciliation {
            return if *saved == decision {
                Ok(())
            } else {
                Err(RunStoreError::InvalidExternalPublication)
            };
        }
        if !matches!(&recovery.report, Some(RecoveryPublication::Sending {
            operation: current, phase: current_phase, ..
        }) if *current == operation && current_phase == phase)
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        if outcome == ReconciliationOutcome::Unknown {
            return Ok(());
        }
        if outcome == ReconciliationOutcome::Applied
            && phase != "generate-report"
            && let Some(checkpoint) = &mut recovery.publication_checkpoint
            && !AllureMutation::parse(phase).is_some_and(|phase| checkpoint.confirm(phase))
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        if outcome == ReconciliationOutcome::Applied
            && let Some(checkpoint) = &mut recovery.publication_checkpoint
            && checkpoint.plan.guarded
        {
            checkpoint.revision = Some(ProjectRevision { owner: checkpoint.plan.owner, operation });
        }
        if let Some(publication) = publication {
            recovery.report = Some(RecoveryPublication::Generated(publication));
        } else if outcome == ReconciliationOutcome::NoEffect
            && let Some(checkpoint) = &mut recovery.publication_checkpoint
            && !checkpoint.plan.guarded
            && !checkpoint.changed_results()
            && matches!(
                AllureMutation::parse(phase),
                Some(AllureMutation::CreateProject | AllureMutation::CleanResults)
            )
        {
            checkpoint.touched = false;
            recovery.report = None;
        }
        recovery.reconciliation = Some(decision);
        self.persist()
    }

    pub(crate) fn plan_recovery_publication(
        &mut self,
        plan: &PublicationPlan,
        revision: Option<ProjectRevision>,
    ) -> Result<(), RunStoreError> {
        if !matches!(self.record.lifecycle, RunLifecycle::CleanupPending) {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        if recovery.publication_checkpoint.is_some() || recovery.report.is_some() {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        atomic_json(&self.dir, &self.root, Path::new(ALLURE_PLAN_PATH), plan)?;
        recovery.publication_checkpoint = Some(PublicationCheckpoint {
            plan: plan.reference()?,
            created: false,
            cleaned: false,
            batches: 0,
            touched: false,
            revision,
        });
        self.persist()
    }

    pub(crate) fn load_recovery_publication_plan(&self) -> Result<Option<PublicationPlan>, RunStoreError> {
        let Some(checkpoint) = self.graph_recovery().and_then(|recovery| recovery.publication_checkpoint.as_ref()) else {
            return Ok(None);
        };
        let plan: PublicationPlan = read_json(&self.dir, Path::new(ALLURE_PLAN_PATH))?;
        if plan.reference()? != checkpoint.plan {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        Ok(Some(plan))
    }

    pub(crate) fn observe_recovery_mutation(
        &mut self,
        operation: Uuid,
        phase: AllureMutation,
        confirmed: bool,
        publication: Option<&ReportPublication>,
    ) -> Result<(), RunStoreError> {
        let mut publication = publication.cloned();
        if let Some(result) = &mut publication {
            self.redact_recovery_publication(result);
        }
        let recovery = self
            .record
            .graph_recovery
            .as_mut()
            .ok_or(RunStoreError::GraphRecoveryRequired)?;
        if !matches!(&recovery.report, Some(RecoveryPublication::Sending {
            operation: saved, phase: name, ..
        }) if *saved == operation && *name == phase.phase())
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        let checkpoint = recovery
            .publication_checkpoint
            .as_mut()
            .ok_or(RunStoreError::InvalidExternalPublication)?;
        if confirmed && phase != AllureMutation::GenerateReport && !checkpoint.confirm(phase) {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        if confirmed && checkpoint.plan.guarded {
            checkpoint.revision = Some(ProjectRevision { owner: checkpoint.plan.owner, operation });
        }
        if !confirmed && !checkpoint.plan.guarded && !checkpoint.changed_results() {
            recovery.publication_checkpoint = None;
        }
        recovery.report = publication.map(RecoveryPublication::Generated);
        self.persist()
    }

    pub(crate) fn recovery_attempt_is_usable(&self, step: &str, attempt: u32) -> bool {
        self.latest_completed_attempt(step) == Some(attempt)
            && !self
                .record
                .cleanup_blockers
                .iter()
                .any(|blocker| blocker.step.as_str() == step && blocker.attempt == attempt)
    }
}

fn manifest_digest(
    manifest: &crate::continuation::HandoffManifestV1,
) -> Result<String, RunStoreError> {
    Ok(format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(manifest)?)
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn prepare_blocker_records_only_the_workspace_from_its_own_attempt() {
        use crate::executor::docker_prepare::PrepareWorkspaceRecord;
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let docker = DockerIdentity {
            context: "ci".into(),
            endpoint: "unix:///var/run/docker.sock".into(),
            image_id: "sha256:image".into(),
        };
        let workspace = PrepareWorkspaceRecord::intent("run", 2, docker);
        let nonce = workspace.nonce.clone();
        store.write_prepare_workspace(workspace).unwrap();
        let stage = StepId::new("prepare");
        store
            .record_cleanup_blocker(&stage, 1, None, false, true)
            .unwrap();
        store
            .record_cleanup_blocker(&stage, 2, None, false, true)
            .unwrap();
        store
            .record_cleanup_blocker(&stage, 2, None, false, false)
            .unwrap();
        assert_eq!(
            store.record.cleanup_blockers[0].prepare_workspace_nonce,
            None
        );
        assert_eq!(
            store.record.cleanup_blockers[1].prepare_workspace_nonce,
            Some(nonce)
        );
        assert_eq!(
            store.record.cleanup_blockers[2].prepare_workspace_nonce,
            None
        );
        assert!(store.recovery_containers().is_err());
    }

    #[test]
    fn generated_report_is_redacted_before_it_is_saved() {
        let temp = tempfile::tempdir().unwrap();
        let redactions = RedactionSet::from_secrets([crate::config::SecretString::new("hidden-value")]);
        let mut store = RunStore::create(temp.path(), redactions).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        store.recovery_report(RecoveryPublication::Generated(ReportPublication::Published {
            project_id: "tests".into(),
            report_url: "https://reports.invalid/hidden-value/report".into(),
            files: vec!["hidden-value.json".into()],
            emailable: crate::integrations::EmailableReport::Unavailable {
                reason: crate::integrations::EmailableUnavailableReason::Cancelled,
            },
        })).unwrap();
        let saved = std::fs::read_to_string(store.root().join(RUN_FILE)).unwrap();
        assert!(!saved.contains("hidden-value"));
        assert!(saved.contains("https://reports.invalid/[REDACTED]/report"));
    }

    #[test]
    fn recovery_result_masks_external_values_and_preserves_wire_schema() {
        let temp = tempfile::tempdir().unwrap();
        let redactions = RedactionSet::from_secrets(
            ["publication", "published", "cancelled", "secret\"value"]
                .map(crate::config::SecretString::new),
        );
        let mut store = RunStore::create(temp.path(), redactions).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        let mut publication = ReportPublication::Published {
            project_id: "publication".into(),
            report_url: "https://reports.invalid/published".into(),
            files: vec!["secret\"value.json".into()],
            emailable: crate::integrations::EmailableReport::Unavailable {
                reason: crate::integrations::EmailableUnavailableReason::Cancelled,
            },
        };
        store.redact_recovery_publication(&mut publication);
        store
            .publish_recovery_result(&serde_json::json!({"partial": true, "publication": publication}))
            .unwrap();
        let result: serde_json::Value = serde_json::from_slice(
            &std::fs::read(store.root().join(RECOVERY_RESULT_PATH)).unwrap(),
        ).unwrap();
        assert_eq!(result, serde_json::json!({
            "partial": true,
            "publication": {
                "outcome": "published",
                "project_id": "[REDACTED]",
                "report_url": "https://reports.invalid/[REDACTED]",
                "files": ["[REDACTED].json"],
                "emailable": {"state": "unavailable", "reason": "cancelled"}
            }
        }));
        store.verify_completed_recovery_result().unwrap();
    }

    #[test]
    fn recovery_keeps_exact_result_after_interrupt_before_completion() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        let result = serde_json::json!({"partial": true, "emailable": "oversized"});
        store.publish_recovery_result(&result).unwrap();
        let path = store
            .root()
            .join("results/publications/report.publish/result.json");
        let expected = std::fs::read(&path).unwrap();
        store.record.graph_recovery.as_mut().unwrap().report = None;
        store.persist().unwrap();
        store
            .publish_recovery_result(
                &serde_json::json!({"partial": true, "emailable": "cancelled"}),
            )
            .unwrap();
        assert_eq!(std::fs::read(&path).unwrap(), expected);
        assert!(matches!(
            store.graph_recovery().unwrap().report,
            Some(RecoveryPublication::Complete)
        ));
        store.verify_completed_recovery_result().unwrap();

        std::fs::write(&path, b"tampered").unwrap();
        assert!(store.verify_completed_recovery_result().is_err());
        store.record.graph_recovery.as_mut().unwrap().report = None;
        assert!(store.publish_recovery_result(&result).is_err());
        assert_eq!(std::fs::read(path).unwrap(), b"tampered");
    }

    #[test]
    fn recovery_publishes_only_the_staged_result_after_interrupt() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        let staged = Uuid::new_v4();
        let relative = recovery_result_staging_path(staged);
        ensure_parent_dirs(&store.dir, &store.root, &relative).unwrap();
        let expected = br#"{"partial":true,"emailable":"oversized"}"#;
        let path = store.root.join(&relative);
        let recovery = store.record.graph_recovery.as_mut().unwrap();
        recovery.result_staging = Some(staged);
        recovery.result_sha256 = Some(format!("{:x}", Sha256::digest(expected)));
        store.persist().unwrap();
        let replacement = serde_json::json!({"partial": true, "emailable": "cancelled"});
        assert!(store.publish_recovery_result(&replacement).is_err());
        std::fs::write(&path, b"tampered").unwrap();
        assert!(store.publish_recovery_result(&replacement).is_err());
        std::fs::write(path, expected).unwrap();
        store.publish_recovery_result(&replacement).unwrap();
        assert_eq!(
            std::fs::read(store.root.join("results/publications/report.publish/result.json")).unwrap(),
            expected
        );
    }

    #[test]
    fn reconciliation_matches_operation_and_phase() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        let operation = Uuid::new_v4();
        store
            .recovery_report(RecoveryPublication::Sending {
                operation,
                phase: "send-results/2".into(),
                project: "tests".into(),
                unix_ms: 0,
            })
            .unwrap();
        use ReconciliationOutcome::{Applied, NoEffect, Unknown};
        assert!(
            store
                .reconcile_recovery_publication(Uuid::new_v4(), "send-results/2", Applied, None)
                .is_err()
        );
        assert!(
            store
                .reconcile_recovery_publication(operation, "send-results/1", Applied, None)
                .is_err()
        );
        store
            .reconcile_recovery_publication(operation, "send-results/2", Unknown, None)
            .unwrap();
        assert!(store.graph_recovery().unwrap().reconciliation.is_none());
        store
            .reconcile_recovery_publication(operation, "send-results/2", NoEffect, None)
            .unwrap();
        let saved: super::super::RunRecord = read_json(&store.dir, Path::new(RUN_FILE)).unwrap();
        assert_eq!(
            saved
                .graph_recovery
                .unwrap()
                .reconciliation
                .as_ref()
                .unwrap()
                .outcome,
            NoEffect
        );
        store
            .reconcile_recovery_publication(operation, "send-results/2", NoEffect, None)
            .unwrap();
        assert!(
            store
                .reconcile_recovery_publication(operation, "send-results/2", Applied, None)
                .is_err()
        );
    }

    #[test]
    fn pending_remote_publication_survives_reopen() {
        let value = RecoveryPublication::Sending {
            operation: Uuid::new_v4(),
            project: "tests".into(),
            phase: "send-results/2".into(),
            unix_ms: 1_798_199_999_999,
        };
        let bytes = serde_json::to_vec(&value).unwrap();
        let restored: RecoveryPublication = serde_json::from_slice(&bytes).unwrap();
        assert!(matches!(
            restored,
            RecoveryPublication::Sending {
                unix_ms: 1_798_199_999_999,
                ..
            }
        ));
    }

    #[test]
    fn recovery_requires_evidence_for_every_blocked_attempt() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let docker = DockerIdentity {
            context: "ci".into(),
            endpoint: "unix:///var/run/docker.sock".into(),
            image_id: "sha256:image".into(),
        };
        store.record.docker_identity = Some(docker.clone());
        let first = StepId::new("v8.test.va.1");
        let second = StepId::new("v8.test.va.2");
        for stage in [&first, &second] {
            store
                .record
                .states
                .insert(stage.as_str().into(), StepState::Pending);
            store.transition(stage, StepState::Ready).unwrap();
            store.transition(stage, StepState::Running).unwrap();
            store
                .record_cleanup_blocker(stage, 2, Some(stage.as_str()), true, false)
                .unwrap();
            store.mark_consumer_unsafe(stage.as_str()).unwrap();
        }
        let observer = |stage: &StepId, attempt| ContainerObservation {
            stage: stage.clone(),
            attempt,
            operation: Uuid::new_v4(),
            id: "a".repeat(64),
            name: format!("container-{}", stage.as_str().replace('.', "-")),
            docker: docker.clone(),
            step_label: String::new(),
            confirmed: false,
            confirmation_write_failed: false,
        };
        store.observe_test_container(observer(&first, 2)).unwrap();
        let earlier = observer(&second, 1);
        let earlier_operation = earlier.operation;
        store.observe_test_container(earlier).unwrap();
        assert!(store.recovery_containers().is_err());
        store.confirm_test_container(earlier_operation).unwrap();
        store.observe_test_container(observer(&second, 2)).unwrap();
        let observations = store.recovery_containers().unwrap();
        assert_eq!(observations.len(), 2);
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        store.record_reconciled_container(observations[0].operation).unwrap();
        let pending = store.recovery_containers().unwrap();
        assert_eq!(pending.len(), 1);
        assert_eq!(pending[0].operation, observations[1].operation);
        store.record_reconciled_container(observations[1].operation).unwrap();
        assert!(store.recovery_containers().unwrap().is_empty());
        store.record.container_observations.retain(|entry| entry.operation != observations[0].operation);
        assert!(store.recovery_containers().is_err());
    }

    #[test]
    fn authorized_cleanup_resumes_and_preserves_partial_report() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let path = store.root().join("prepared/1Cv8.1CD");
        store
            .allocate_file_infobase(DatabasePayloadKind::PreparedOneCd, &path)
            .unwrap();
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, b"database").unwrap();
        store.defer_graph_cleanup(AppExitCode::Cancelled).unwrap();
        assert!(!managed_clean_record_is_eligible(store.root(), u128::MAX).unwrap());
        store
            .publish_recovery_result(&serde_json::json!({"partial": true}))
            .unwrap();
        let cleanup = StepId::new("v8.cleanup");
        store.begin_recovery_cleanup(&cleanup, true).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert_eq!(
            store.finish_recovery_cleanup(&cleanup).unwrap(),
            AppExitCode::Cancelled
        );
        assert_eq!(
            store.finish_recovery_cleanup(&cleanup).unwrap(),
            AppExitCode::Cancelled
        );
        assert!(!path.exists());
        assert!(
            store
                .registered_artifact_path("results/publications/report.publish/result.json")
                .unwrap()
                .is_some()
        );
        assert_eq!(store.lifecycle_name(), "terminal");
    }

    #[test]
    fn scheduler_write_preserves_docker_confirmation_without_a_container_id() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let docker = DockerIdentity {
            context: "ci".into(),
            endpoint: "unix:///var/run/docker.sock".into(),
            image_id: "sha256:image".into(),
        };
        store.record.docker_identity = Some(docker.clone());
        let stage = StepId::new("v8.test.va.3");
        store.record.states.insert(stage.as_str().into(), StepState::Running);
        let operation = Uuid::new_v4();
        let observation = ContainerObservation {
            stage: stage.clone(),
            attempt: 1,
            operation,
            id: String::new(),
            name: "test-container".into(),
            docker,
            step_label: String::new(),
            confirmed: false,
            confirmation_write_failed: false,
        };
        let record = store.root().join(RUN_FILE);
        let backup = store.root().join("run-backup.json");
        std::fs::rename(&record, &backup).unwrap();
        std::fs::create_dir(&record).unwrap();
        assert!(store.observe_test_container(observation.clone()).is_err());
        assert!(store.record.container_observations.is_empty());
        assert!(!store.graph_cleanup_was_interrupted());
        std::fs::remove_dir(&record).unwrap();
        std::fs::rename(&backup, &record).unwrap();
        store.observe_test_container(observation).unwrap();
        std::fs::rename(&record, &backup).unwrap();
        std::fs::create_dir(&record).unwrap();
        assert!(store.confirm_test_container(operation).is_err());
        assert!(store.graph_cleanup_was_interrupted());
        std::fs::remove_dir(&record).unwrap();
        std::fs::rename(backup, &record).unwrap();
        store.record_cleanup_blocker(&stage, 1, None, true, false).unwrap();
        store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
        store.record = serde_json::from_slice(&std::fs::read(record).unwrap()).unwrap();
        assert!(store.recovery_containers().unwrap().is_empty());
        store.record.container_observations[0].confirmation_write_failed = false;
        assert!(store.recovery_containers().is_err());
    }

    #[test]
    fn interrupted_container_operation_protects_resources_before_worker_finishes() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let docker = DockerIdentity {
            context: "ci".into(),
            endpoint: "unix:///var/run/docker.sock".into(),
            image_id: "sha256:image".into(),
        };
        store.record.docker_identity = Some(docker.clone());
        let stage = StepId::new("v8.test.va.3");
        store
            .record
            .states
            .insert(stage.as_str().into(), StepState::Running);
        let operation = Uuid::new_v4();
        store
            .observe_test_container(ContainerObservation {
                stage,
                attempt: 1,
                operation,
                id: String::new(),
                name: "test-container".into(),
                docker,
                step_label: String::new(),
                confirmed: false,
                confirmation_write_failed: false,
            })
            .unwrap();
        assert!(store.graph_cleanup_was_interrupted());
        assert!(store.cleanup_abandoned_run().is_err());
        assert!(!managed_clean_record_is_eligible(store.root(), u128::MAX).unwrap());
        store
            .record_observed_container_id(operation, "test-container", &"ab".repeat(32))
            .unwrap();
        assert!(store.graph_cleanup_was_interrupted());
        store.confirm_test_container(operation).unwrap();
        assert!(!store.graph_cleanup_was_interrupted());
    }
}
