use crate::config::PublishMode;
use crate::integrations::{
    IntegrationError, NotificationOutcome, NotificationRequest, Notifier, ReleasePublication,
    ReleasePublisher, ReleaseRequest, ReportPublication, ReportPublisher, ReportRequest,
};
use crate::runner::CommandOutcome;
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
                }
            }
            _ => PublishExecution {
                command: CommandOutcome::InfraFailed,
                publication: None,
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
        },
        Err(_) if required => PublishExecution {
            command: CommandOutcome::InfraFailed,
            publication: None,
        },
        Err(_) => PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: None,
        },
    }
}
