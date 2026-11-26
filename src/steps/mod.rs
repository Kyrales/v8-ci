pub mod cleanup;
pub mod exec;
pub mod make_cf;
pub mod make_cfe;
pub mod prepare;
pub mod publish;
pub mod sonar;
pub mod syntax;
pub mod test;

pub(crate) fn infobase_corruption_reason(
    error: &crate::infobase::InfobaseError,
    consequence: &str,
    redactions: &crate::config::RedactionSet,
) -> Option<crate::scheduler::FailureReason> {
    error.corruption().map(|failure| {
        crate::scheduler::FailureReason::new(
            crate::infobase::INFOBASE_CORRUPTED,
            redactions.redact(&format!(
                "Infobase \"{}\" on \"{}\" is corrupted; RestoreIB failed{consequence}\n{error}",
                failure.reference, failure.server
            )),
        )
    })
}
