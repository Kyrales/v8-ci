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
        } else if step.step == "v8.test.va" {
            return Err(PlannerError::InvalidVaGroup);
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
