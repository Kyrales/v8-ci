use crate::config::PublishMode;
use crate::integrations::{
    IntegrationError, NotificationOutcome, NotificationRequest, Notifier, ReleasePublication,
    ReleasePublisher, ReleaseRequest, ReportPublication, ReportPublisher, ReportRequest,
};
use crate::runner::CommandOutcome;
use crate::scheduler::FailureReason;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

pub enum PublishStep {
    Report(Box<dyn ReportPublisher>),
    Release(Box<dyn ReleasePublisher>),
    Notify(Box<dyn Notifier>),
}

pub enum PublishInput {
    Report {
        request: ReportRequest,
        required: bool,
    },
    Release {
        request: ReleaseRequest,
        required: bool,
    },
    Notify(NotificationRequest),
}

#[derive(Clone, Debug, Eq, PartialEq, serde::Serialize)]
#[serde(tag = "kind", content = "result", rename_all = "kebab-case")]
pub enum PublishOutcome {
    Report(ReportPublication),
    Release(ReleasePublication),
    Notify(NotificationOutcome),
}

#[derive(Clone, Debug, Eq, PartialEq, serde::Serialize)]
pub struct PublishExecution {
    pub command: CommandOutcome,
    pub publication: Option<PublishOutcome>,
    #[serde(skip)]
    pub failure: Option<FailureReason>,
}

impl PublishStep {
    pub async fn execute(
        self,
        input: PublishInput,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> PublishExecution {
        match (self, input) {
            (Self::Report(publisher), PublishInput::Report { request, required }) => {
                bridge_required(
                    publisher
                        .publish(request, mode, cancellation, deadline)
                        .await
                        .map(PublishOutcome::Report),
                    required,
                )
            }
            (Self::Release(publisher), PublishInput::Release { request, required }) => {
                bridge_required(
                    publisher
                        .publish(request, mode, cancellation, deadline)
                        .await
                        .map(PublishOutcome::Release),
                    required,
                )
            }
            (Self::Notify(notifier), PublishInput::Notify(request)) => {
                let publication = notifier
                    .notify(request, mode, cancellation, deadline)
                    .await
                    .ok()
                    .map(PublishOutcome::Notify);
                PublishExecution {
                    command: CommandOutcome::Succeeded,
                    publication,
                    failure: None,
                }
            }
            _ => PublishExecution {
                command: CommandOutcome::InfraFailed,
                publication: None,
                failure: Some(FailureReason::new(
                    "publication.input",
                    "publication step and input do not match",
                )),
            },
        }
    }
}

fn bridge_required(
    result: Result<PublishOutcome, IntegrationError>,
    required: bool,
) -> PublishExecution {
    match result {
        Ok(publication) => PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(publication),
            failure: None,
        },
        Err(error) if required => PublishExecution {
            command: CommandOutcome::InfraFailed,
            publication: None,
            failure: Some(FailureReason::new(
                "publication.required",
                error.to_string(),
            )),
        },
        Err(_) => PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: None,
            failure: None,
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use async_trait::async_trait;
    use std::path::PathBuf;
    use std::time::Duration;

    struct FailingReport;

    #[async_trait]
    impl ReportPublisher for FailingReport {
        async fn publish(
            &self,
            _request: ReportRequest,
            _mode: PublishMode,
            _cancellation: CancellationToken,
            _deadline: Instant,
        ) -> Result<ReportPublication, IntegrationError> {
            Err(IntegrationError::UnsafeResult(PathBuf::from(
                "unsafe-result.json",
            )))
        }
    }

    #[tokio::test]
    async fn required_publication_keeps_the_integration_failure_reason() {
        let execution = PublishStep::Report(Box::new(FailingReport))
            .execute(
                PublishInput::Report {
                    request: ReportRequest {
                        results_root: PathBuf::from("."),
                        results: Vec::new(),
                    },
                    required: true,
                },
                PublishMode::DryRun,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(1),
            )
            .await;

        assert_eq!(execution.command, CommandOutcome::InfraFailed);
        let failure = execution.failure.expect("typed publication failure");
        assert_eq!(failure.code, "publication.required");
        assert!(failure.message.contains("unsafe result file"));
    }
}
