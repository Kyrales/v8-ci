use super::*;
use crate::domain::GatewayInputState;

pub(super) fn excluded(
    store: &RunStore,
    plan: &Plan,
    controller: &StepId,
    branch: GatewayBranch,
    via: &[StepId],
    outcomes: &BTreeMap<StepId, StepExecutionOutcome>,
) -> StepExecutionOutcome {
    let cause = match store.gateway_decision(controller) {
        Some(decision) => {
            let mut message = format!(
                "Шлюз {controller} выбрал «{}». Ветка «{}» пропущена.",
                branch_name(decision.branch),
                branch_name(branch)
            );
            if decision.branch == GatewayBranch::No
                && let Some(StepPayload::Gateway(gate)) = plan.node(controller).map(PlanNode::payload)
            {
                let failed = gate.checked.iter().filter_map(|input| {
                    let (status, priority) = match decision.inputs.get(input)? {
                        GatewayInputState::TestFailed => ("завершился ошибкой проверки", 0),
                        GatewayInputState::InfraFailed => ("завершился технической ошибкой", 0),
                        GatewayInputState::Skipped => ("пропущен", 1),
                        GatewayInputState::Cancelled => ("отменён", 1),
                        GatewayInputState::Succeeded => return None,
                    };
                    Some((input, status, priority))
                });
                if let Some((input, status, _)) = failed.min_by_key(|(_, _, priority)| *priority) {
                    message.push_str(&format!(" Учитываемый этап {input} {status}."));
                    if let Some(StepExecutionOutcome::Skipped { cause }) = outcomes.get(input) {
                        message.push_str(&format!(" Причина пропуска: {}", cause.message));
                    }
                }
            }
            for id in via {
                if let Some(StepExecutionOutcome::Skipped { cause }) = outcomes.get(id)
                    && cause.code == ReasonCode::Gateway
                {
                    message.push_str(&format!(" Обходной этап {id} пропущен. Причина пропуска: {}", cause.message));
                }
            }
            StateReason::new(ReasonCode::Gateway, message)
        }
        None => match outcomes.get(controller) {
            // Nested gateways never chose a branch. Keep the decision that excluded their path.
            Some(StepExecutionOutcome::Skipped { cause }) if cause.code == ReasonCode::Gateway => {
                cause.clone()
            }
            _ => StateReason::new(
                ReasonCode::Gateway,
                format!("Шлюз {controller} не выбрал выход «{}».", branch_name(branch)),
            ),
        },
    };
    StepExecutionOutcome::Skipped { cause }
}

fn branch_name(branch: GatewayBranch) -> &'static str {
    match branch {
        GatewayBranch::Yes => "Да",
        GatewayBranch::No => "Нет",
    }
}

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
    let branch = branch_name(decision.branch);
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
