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
        request: Box<ReleaseRequest>,
        required: bool,
    },
    Notify(Box<NotificationRequest>),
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
                        .publish(*request, mode, cancellation, deadline)
                        .await
                        .map(PublishOutcome::Release),
                    required,
                )
            }
            (Self::Notify(notifier), PublishInput::Notify(request)) => {
                match notifier
                    .notify(*request, mode, cancellation, deadline)
                    .await
                {
                    Ok(outcome) => bridge_notification(outcome),
                    Err(error) => PublishExecution {
                        command: CommandOutcome::InfraFailed,
                        publication: None,
                        failure: Some(FailureReason::new("notification.failed", error.to_string())),
                    },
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

fn bridge_notification(outcome: NotificationOutcome) -> PublishExecution {
    let (command, failure) = match &outcome {
        NotificationOutcome::Disabled
        | NotificationOutcome::DryRun { .. }
        | NotificationOutcome::Sent => (CommandOutcome::Succeeded, None),
        NotificationOutcome::Cancelled => (CommandOutcome::Cancelled, None),
        NotificationOutcome::Rejected { description } => (
            CommandOutcome::InfraFailed,
            Some(FailureReason::new("notification.failed", description)),
        ),
        NotificationOutcome::Oversized => (
            CommandOutcome::InfraFailed,
            Some(FailureReason::new(
                "notification.failed",
                "notification attachment exceeds the configured size limit",
            )),
        ),
        NotificationOutcome::Deadline => (
            CommandOutcome::InfraFailed,
            Some(FailureReason::new(
                "notification.failed",
                "notification deadline exceeded",
            )),
        ),
    };
    PublishExecution {
        command,
        publication: Some(PublishOutcome::Notify(outcome)),
        failure,
    }
}

fn bridge_required(
    result: Result<PublishOutcome, IntegrationError>,
    required: bool,
) -> PublishExecution {
    match result {
        Ok(publication @ PublishOutcome::Release(ReleasePublication::Ambiguous { .. })) => {
            PublishExecution {
                command: CommandOutcome::InfraFailed,
                publication: Some(publication),
                failure: Some(FailureReason::new(
                    "publication.ambiguous",
                    "release publication outcome is ambiguous and requires reconciliation",
                )),
            }
        }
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

    struct FailingNotifier;

    struct OutcomeNotifier(NotificationOutcome);

    #[async_trait]
    impl Notifier for FailingNotifier {
        async fn notify(
            &self,
            _request: NotificationRequest,
            _mode: PublishMode,
            _cancellation: CancellationToken,
            _deadline: Instant,
        ) -> Result<NotificationOutcome, IntegrationError> {
            Err(IntegrationError::Http)
        }
    }

    #[async_trait]
    impl Notifier for OutcomeNotifier {
        async fn notify(
            &self,
            _request: NotificationRequest,
            _mode: PublishMode,
            _cancellation: CancellationToken,
            _deadline: Instant,
        ) -> Result<NotificationOutcome, IntegrationError> {
            Ok(self.0.clone())
        }
    }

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

    #[test]
    fn ambiguous_release_is_an_infrastructure_failure_with_durable_outcome() {
        let publication = PublishOutcome::Release(ReleasePublication::Ambiguous {
            operation: "upload-artifact".into(),
        });

        let execution = bridge_required(Ok(publication.clone()), true);

        assert_eq!(execution.command, CommandOutcome::InfraFailed);
        assert_eq!(execution.publication, Some(publication));
        assert_eq!(execution.failure.unwrap().code, "publication.ambiguous");
    }

    #[tokio::test]
    async fn notification_transport_failure_is_visible_in_step_result() {
        let execution = PublishStep::Notify(Box::new(FailingNotifier))
            .execute(
                PublishInput::Notify(Box::new(NotificationRequest {
                    summary: "summary".into(),
                    state: None,
                    report_html: None,
                    diagnostics_archive: None,
                    diagnostics_archives: Vec::new(),
                })),
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(1),
            )
            .await;
        assert_eq!(execution.command, CommandOutcome::InfraFailed);
        assert_eq!(execution.failure.unwrap().code, "notification.failed");
    }

    #[tokio::test]
    async fn unsuccessful_notification_outcomes_are_not_reported_as_success() {
        for outcome in [
            NotificationOutcome::Rejected {
                description: "bad request".into(),
            },
            NotificationOutcome::Oversized,
            NotificationOutcome::Deadline,
        ] {
            let execution = PublishStep::Notify(Box::new(OutcomeNotifier(outcome)))
                .execute(
                    PublishInput::Notify(Box::new(NotificationRequest {
                        summary: "summary".into(),
                        state: None,
                        report_html: None,
                        diagnostics_archive: None,
                        diagnostics_archives: Vec::new(),
                    })),
                    PublishMode::Live,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(1),
                )
                .await;

            assert_eq!(execution.command, CommandOutcome::InfraFailed);
            assert_eq!(execution.failure.unwrap().code, "notification.failed");
        }
    }

    #[tokio::test]
    async fn cancelled_notification_preserves_cancellation_outcome() {
        let execution =
            PublishStep::Notify(Box::new(OutcomeNotifier(NotificationOutcome::Cancelled)))
                .execute(
                    PublishInput::Notify(Box::new(NotificationRequest {
                        summary: "summary".into(),
                        state: None,
                        report_html: None,
                        diagnostics_archive: None,
                        diagnostics_archives: Vec::new(),
                    })),
                    PublishMode::Live,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(1),
                )
                .await;

        assert_eq!(execution.command, CommandOutcome::Cancelled);
        assert!(execution.failure.is_none());
    }
}
