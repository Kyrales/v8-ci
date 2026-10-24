use crate::config::StepKind;

/// Closed identities for prepared-base consumers; arbitrary paths are never accepted.
pub(crate) struct ConsumerIdentity {
    pub kind: StepKind,
    pub stage: String,
    pub va_index: Option<usize>,
}

impl ConsumerIdentity {
    pub fn parse(identity: &str) -> Option<Self> {
        let mut parts = identity.split('/');
        let stage = parts.next()?;
        if let Some(attempt) = parts.next() {
            attempt
                .strip_prefix("attempt-")?
                .parse::<u32>()
                .ok()
                .filter(|n| *n > 0)?;
        }
        if parts.next().is_some() {
            return None;
        }
        let (kind, va_index) = match stage {
            "syntax" | "v8.syntax" => (StepKind::Syntax, None),
            "yaxunit" | "v8.test.yaxunit" | "v8-test-yaxunit" => (StepKind::Yaxunit, None),
            "va" | "v8.test.va" | "v8-test-va" => (StepKind::Va, None),
            _ => {
                let ordinal = stage
                    .strip_prefix("v8.test.va.")?
                    .parse::<usize>()
                    .ok()
                    .filter(|n| *n > 0)?;
                (StepKind::Va, Some(ordinal - 1))
            }
        };
        let stage = if let Some(index) = va_index {
            format!("v8.test.va.{}", index + 1)
        } else {
            kind.identity().to_owned()
        };
        Some(Self {
            kind,
            stage,
            va_index,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn consumer_identity_rejects_unknown_and_unsafe_paths() {
        for identity in [
            "../syntax",
            "syntax/../attempt-1",
            "syntax/attempt-0",
            "syntax/attempt-1/extra",
            "syntax\\attempt-1",
            "v8.test.va.barrier",
            "v8.test.va.0",
            "prepare",
            "unknown/attempt-1",
            "syntax/",
        ] {
            assert!(ConsumerIdentity::parse(identity).is_none(), "{identity}");
        }
        for (identity, stage) in [
            ("syntax/attempt-1", "v8.syntax"),
            ("yaxunit/attempt-2", "v8.test.yaxunit"),
            ("va/attempt-1", "v8.test.va"),
            ("v8.test.va.2/attempt-3", "v8.test.va.2"),
        ] {
            assert_eq!(ConsumerIdentity::parse(identity).unwrap().stage, stage);
        }
    }
}
