use super::*;

pub(super) async fn evaluate(
    store: &mut RunStoreAccess<'_>,
    node: &PlanNode,
    gate: &crate::domain::GatewayPlan,
    writer: StageLogWriter,
) -> Result<StepExecutionOutcome, SchedulerError> {
    let id = node.id();
    let states = store.with(|store| store.state_snapshot());
    if gate
        .inputs
        .iter()
        .any(|id| matches!(states.get(id), Some(StepState::Cancelled { .. })))
    {
        let outcome = StepExecutionOutcome::Cancelled;
        finish_stage(store, id, &outcome, writer, None).await?;
        return Ok(outcome);
    }
    let decision = crate::domain::GatewayDecision::evaluate(gate, &states)
        .ok_or_else(|| RunStoreError::InvalidGatewayDecision { step: id.clone() })?;
    let branch = match decision.branch {
        crate::domain::GatewayBranch::Yes => "Да",
        crate::domain::GatewayBranch::No => "Нет",
    };
    let inputs = decision
        .inputs
        .iter()
        .map(|(id, state)| format!("{id}={state:?}"))
        .collect::<Vec<_>>()
        .join(", ");
    let targets = decision
        .targets
        .iter()
        .map(StepId::as_str)
        .collect::<Vec<_>>()
        .join(", ");
    store.with(|store| store.prepare_gateway_terminal(id, decision))?;
    writer
        .handle()
        .message(
            "ШЛЮЗ",
            format!("Выход «{branch}». Входы: {inputs}. Цели: {targets}"),
        )
        .await?;
    writer.finish("succeeded").await?;
    store.with(|store| store.complete_stage_log(id))?;
    store.with(|store| store.transition(id, StepState::Succeeded))?;
    store.with(|store| store.clear_stage_log_terminal(id))?;
    Ok(StepExecutionOutcome::Succeeded)
}
