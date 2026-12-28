use crate::config::{PipelineDefinition, RawStepSpec};
use crate::domain::{PlannerError, StepId};
use std::collections::{BTreeMap, BTreeSet};

pub(super) fn expand_needs(
    definition: &PipelineDefinition,
) -> Result<BTreeMap<String, Vec<String>>, PlannerError> {
    let mut ids = BTreeSet::new();
    let mut blocks: BTreeMap<&str, (Vec<String>, &[String])> = BTreeMap::new();
    let mut steps = Vec::new();
    for spec in &definition.steps {
        let RawStepSpec::Extended(step) = spec else {
            return Err(PlannerError::InvalidExecution);
        };
        let id = step.id.as_deref().ok_or(PlannerError::InvalidExecution)?;
        if !ids.insert(id) {
            return Err(PlannerError::DuplicateIdentity {
                id: StepId::new(id),
            });
        }
        let needs = step.needs.value().map(Vec::as_slice).unwrap_or_default();
        if let Some(block) = step.block.as_deref() {
            if step.step != "v8.test.va" {
                return Err(PlannerError::InvalidVaGroup);
            }
            let (members, predecessors) = blocks.entry(block).or_insert((Vec::new(), needs));
            if *predecessors != needs {
                return Err(PlannerError::VaNeedsMismatch);
            }
            members.push(id.to_owned());
        }
        steps.push((id, needs));
    }

    let mut members = BTreeSet::new();
    for (block, (steps, _)) in &blocks {
        if ids.contains(block) {
            return Err(PlannerError::DuplicateIdentity {
                id: StepId::new(*block),
            });
        }
        members.extend(steps.iter().map(String::as_str));
    }
    let edges: BTreeMap<String, Vec<String>> = steps
        .into_iter()
        .map(|(id, needs)| {
            let mut parents = Vec::new();
            for name in needs {
                if let Some((group, _)) = blocks.get(name.as_str()) {
                    parents.extend(group.iter().cloned());
                } else if ids.contains(name.as_str()) && !members.contains(name.as_str()) {
                    parents.push(name.clone());
                } else {
                    return Err(PlannerError::MissingNodeReference {
                        consumer: StepId::new(id),
                        missing: StepId::new(name.as_str()),
                    });
                }
            }
            let mut seen = BTreeSet::new();
            parents.retain(|name| seen.insert(name.clone()));
            Ok((id.to_owned(), parents))
        })
        .collect::<Result<_, _>>()?;

    let mut visited = BTreeSet::new();
    while visited.len() < edges.len() {
        let before = visited.len();
        for (id, parents) in &edges {
            if parents.iter().all(|parent| visited.contains(parent)) {
                visited.insert(id);
            }
        }
        if visited.len() == before {
            return Err(PlannerError::Cycle);
        }
    }
    Ok(edges)
}

#[cfg(test)]
mod tests {
    use crate::config::{PipelineDefinition, decode_pipeline};
    use serde_yaml::Value;

    fn definition(source: &str) -> PipelineDefinition {
        let doc: Value = serde_yaml::from_str(source).unwrap();
        decode_pipeline(doc["pipelines"]["ci"].clone()).unwrap()
    }

    #[test]
    fn block_edges() {
        let source = include_str!("../../tests/fixtures/config/pipeline-blocks.yaml");
        let edges = super::expand_needs(&definition(source)).unwrap();
        assert_eq!(edges["smoke"], ["syntax"]);
        assert_eq!(edges["report"], ["smoke", "sales", "buy"]);
        for invalid in [
            source.replace("needs: [basic, business]", "needs: [sales]"),
            source.replace(
                "needs: [prep], database: demo_syntax",
                "needs: [basic], database: demo_syntax",
            ),
            source.replace(
                "needs: [unit], tag: Закупки",
                "needs: [syntax], tag: Закупки",
            ),
            source.replace("id: unit, step:", "id: business, step:"),
        ] {
            assert!(super::expand_needs(&definition(&invalid)).is_err());
        }
    }
}

pub(super) fn layout<E>(
    max_parallel: usize,
    pipeline: &crate::config::PipelineConfig<E>,
    definition: &PipelineDefinition,
) -> Result<super::Layout, PlannerError> {
    use super::{Layout, LayoutNode, ShapePayload};
    use crate::config::{PipelineExecutionMode, StepKind, StepSpec};
    use crate::domain::{Dependency, DependencyOrigin, StepOrdinal, VaGroup};

    let edges = expand_needs(definition)?;
    super::validate_payloads(pipeline)?;
    super::validate_v2_pipeline(pipeline, false)?;
    super::reject_duplicate_built_ins(pipeline)?;
    let specs = definition
        .steps
        .iter()
        .map(|step| match step {
            RawStepSpec::Extended(raw) => raw.as_ref(),
            RawStepSpec::Short(_) => unreachable!("checked by expand_needs"),
        })
        .collect::<Vec<_>>();
    let ids = specs
        .iter()
        .map(|step| StepId::new(step.id.as_deref().unwrap()))
        .collect::<Vec<_>>();
    let (gateways, owners) = super::gateway::compile(&specs, pipeline.steps.iter().zip(&ids).filter_map(|(spec, id)| {
        match spec {
            StepSpec::Gateway(gate) => Some((id.clone(), gate.clone())),
            _ => None,
        }
    }))?;
    let canonical = specs
        .iter()
        .zip(&ids)
        .map(|(step, id)| (step.step.as_str(), id))
        .collect::<BTreeMap<_, _>>();
    let controllers = owners.iter().map(|(target, (controller, _))| (target, controller)).collect();
    let branch_paths = if gateways.is_empty() {
        BTreeMap::new()
    } else {
        let explicit = edges.iter().map(|(id, parents)| (
            StepId::new(id), parents.iter().map(StepId::new).collect(),
        )).collect();
        gateways.iter().flat_map(|(id, gate)| {
            [crate::domain::GatewayBranch::Yes, crate::domain::GatewayBranch::No].map(|branch| (
                (id.clone(), branch),
                Dependency::gateway_branch_reachable(gate.targets(branch), &explicit, &controllers),
            ))
        }).collect()
    };
    let tests = specs
        .iter()
        .zip(&ids)
        .filter(|(step, _)| StepKind::from_identity(&step.step).is_some_and(StepKind::is_test))
        .map(|(_, id)| id.clone())
        .collect::<Vec<_>>();
    let mut groups: BTreeMap<&str, Vec<StepId>> = BTreeMap::new();
    let consumers = ids.iter().map(|id| {
        (id.as_str(), edges.iter().filter(|(_, parents)| parents.iter().any(|parent| parent == id.as_str()))
            .map(|(consumer, _)| consumer.as_str()).collect::<Vec<_>>())
    }).collect::<BTreeMap<_, _>>();
    let mut membership = BTreeMap::new();
    let mut previous = None::<(&str, &str)>;
    for (step, id) in specs.iter().zip(&ids) {
        if step.step != "v8.test.va" {
            previous = None;
            continue;
        }
        let name = id.as_str();
        let same_edges = |other: &str| {
            edges[other].iter().collect::<BTreeSet<_>>() == edges[name].iter().collect::<BTreeSet<_>>()
                && consumers[other] == consumers[name]
                && owners.get(&StepId::new(other)) == owners.get(id)
                && gateways.values().all(|gate| gate.checked.contains(id) == gate.checked.contains(&StepId::new(other)))
        };
        let block = step.block.as_deref().unwrap_or_else(|| {
            previous.filter(|(other, _)| same_edges(other)).map_or(name, |(_, group)| group)
        });
        groups.entry(block).or_default().push(id.clone());
        membership.insert(name.to_owned(), block);
        previous = step.block.is_none().then_some((name, block));
    }

    let mut nodes = Vec::new();
    let mut va_index = 0;
    for (position, (spec, id)) in pipeline
        .steps
        .iter()
        .zip(ids.iter().cloned())
        .enumerate()
    {
        let ordinal = StepOrdinal::new(
            nodes
                .len()
                .try_into()
                .map_err(|_| PlannerError::TooManySteps)?,
        );
        let mut group = None;
        let (payload, mut dependencies) = match spec {
            StepSpec::BuiltIn {
                step, va_selection, ..
            } => {
                if *step == StepKind::Va {
                    group = Some(VaGroup {
                        index: va_index,
                        selection: va_selection.clone(),
                        database: None,
                    });
                    va_index += 1;
                }
                (
                    ShapePayload::BuiltIn { kind: *step },
                    super::dependencies_for(
                        2,
                        true,
                        *step,
                        &id,
                        canonical.contains_key("v8.prepare"),
                        canonical.contains_key("v8.make.cf"),
                        &tests,
                        &nodes,
                    )?,
                )
            }
            StepSpec::Exec(_) => (ShapePayload::Exec, Vec::new()),
            StepSpec::Gateway(_) => (ShapePayload::Gateway(gateways[&id].clone()), Vec::new()),
        };
        let owner = owners.get(&id);
        for dependency in &mut dependencies {
            if owner.is_some() && let Dependency::AllSelectedTestsSucceeded { tests } = dependency {
                *dependency = Dependency::all_selected_tests_terminal(tests.clone());
            }
            if let Dependency::Artifact { producer, .. } = dependency
                && let Some(actual) = canonical.get(producer.as_str())
            {
                *producer = (*actual).clone();
            }
        }
        let mut node = LayoutNode::new(id.clone(), ordinal, payload, dependencies)
            .with_group_metadata(None, group, Some(position));
        let parents = edges[id.as_str()]
            .iter()
            .map(|name| StepId::new(name.as_str()))
            .collect::<Vec<_>>();
        if !parents.is_empty() {
            node.add_dependency(
                Dependency::pipeline_terminal(parents),
                DependencyOrigin::ExplicitNeeds,
            );
        }
        if let Some((controller, branch)) = owner {
            let via = if matches!(node.step, ShapePayload::Gateway(_)) {
                Vec::new()
            } else {
                Dependency::gateway_join_inputs(
                    node.step.built_in_kind(),
                    &node.edges,
                    &branch_paths[&(controller.clone(), branch.opposite())],
                )
            };
            node.add_dependency(Dependency::Gateway { controller: controller.clone(), branch: *branch, via }, DependencyOrigin::Gateway);
        }
        nodes.push(node);
        if let Some(block) = membership.get(id.as_str()).copied()
            && groups[block].last() == Some(&id)
        {
            let ordinal = StepOrdinal::new(
                nodes
                    .len()
                    .try_into()
                    .map_err(|_| PlannerError::TooManySteps)?,
            );
            nodes.push(LayoutNode::new(
                StepId::new(format!("v8.test.va.barrier.{block}")),
                ordinal,
                ShapePayload::VaBarrier,
                vec![Dependency::all_selected_tests_terminal(
                    groups[block].clone(),
                )],
            ));
        }
    }
    super::add_exec_barriers(&mut nodes);
    let mut layout = Layout::try_new(nodes, PipelineExecutionMode::Graph, max_parallel)?;
    if !gateways.is_empty() {
        validate_outgoing_routes(&layout.nodes, &membership)?;
    }
    layout.execution.expanded = true;
    Ok(layout)
}

fn validate_outgoing_routes(
    nodes: &[super::LayoutNode],
    va_blocks: &BTreeMap<String, &str>,
) -> Result<(), PlannerError> {
    let stage_id = |id: &StepId| {
        va_blocks.get(id.as_str()).copied().unwrap_or(id.as_str()).to_owned()
    };
    let stages = nodes.iter().filter(|node| node.source_position.is_some());
    let visible_ids = stages.clone().map(|node| &node.id).collect::<BTreeSet<_>>();
    let gateways = stages.clone()
        .filter_map(|node| {
            let super::ShapePayload::Gateway(gate) = &node.step else { return None };
            Some((stage_id(&node.id), gate.inputs.iter().map(stage_id).collect::<BTreeSet<_>>()))
        })
        .collect::<BTreeMap<_, _>>();
    let mut inputs = BTreeMap::<String, BTreeSet<String>>::new();
    for node in stages {
        let target = stage_id(&node.id);
        let parents = node.edges.iter()
            .flat_map(|edge| edge.dependency.referenced_ids())
            .filter(|parent| visible_ids.contains(parent))
            .map(stage_id)
            .filter(|parent| *parent != target);
        inputs.entry(target.clone()).or_default().extend(parents);
    }

    let mut outputs = BTreeMap::<&str, Vec<&str>>::new();
    for (target, parents) in &inputs {
        // A dependency already reached through another predecessor is not a separate flow.
        // Each declared gateway input is a direct connection regardless of other inputs.
        let mut indirect = BTreeSet::new();
        let mut pending = parents.iter().flat_map(|parent| &inputs[parent]).collect::<Vec<_>>();
        while let Some(ancestor) = pending.pop() {
            if indirect.insert(ancestor) {
                pending.extend(&inputs[ancestor]);
            }
        }
        for parent in parents.iter().filter(|parent| {
            let gateway_input = gateways.get(target).is_some_and(|inputs| inputs.contains(*parent));
            (gateway_input || !indirect.contains(parent)) && !gateways.contains_key(*parent)
        }) {
            outputs.entry(parent).or_default().push(target);
        }
    }
    if let Some((stage, targets)) = outputs.into_iter().find(|(_, targets)| targets.len() > 1) {
        return Err(PlannerError::MultipleOutgoingRoutes {
            stage: stage.to_owned(),
            targets: targets.join(", "),
        });
    }
    Ok(())
}
