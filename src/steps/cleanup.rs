use crate::run_store::RunStore;
use crate::scheduler::StepExecutionOutcome;

pub fn retain(store: &RunStore) -> StepExecutionOutcome {
    match store.verify_reservation() {
        Ok(()) => StepExecutionOutcome::Succeeded,
        Err(error) => StepExecutionOutcome::infra("cleanup.reservation", error.to_string()),
    }
}

pub fn execute(store: &mut RunStore) -> StepExecutionOutcome {
    if let Err(error) = store.verify_reservation() {
        return StepExecutionOutcome::infra("cleanup.reservation", error.to_string());
    }
    match store.cleanup_infobases() {
        Ok(outcome) if outcome.remaining.is_empty() => match store.release_reservation() {
            Ok(()) => StepExecutionOutcome::Succeeded,
            Err(error) => {
                StepExecutionOutcome::infra("cleanup.release-reservation", error.to_string())
            }
        },
        Ok(outcome) => StepExecutionOutcome::infra(
            "cleanup.remaining",
            format!(
                "{} database payloads remain after cleanup",
                outcome.remaining.len()
            ),
        ),
        Err(error) => StepExecutionOutcome::infra("cleanup.failed", error.to_string()),
    }
}
