use clap::{Args, Parser, Subcommand, ValueEnum};
use std::path::PathBuf;

#[cfg(test)]
mod sonar_tests {
    use super::*;

    #[test]
    fn managed_sonar_requires_complete_identity_and_only_supports_fresh_runs() {
        assert!(
            Cli::try_parse_from([
                "v8-ci",
                "run",
                "--managed-sonar-scanner-image",
                "sonarsource/sonar-scanner-cli:latest"
            ])
            .is_err()
        );
        let cli = Cli::try_parse_from([
            "v8-ci",
            "run",
            "--managed-sonar-scanner-image",
            "sonarsource/sonar-scanner-cli:latest",
            "--sonar-docker-context",
            "default",
            "--expected-sonar-docker-endpoint",
            "unix:///var/run/docker.sock",
            "--expected-sonar-docker-image-id",
            "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        ])
        .unwrap();
        assert_eq!(
            cli.managed_sonar_image().unwrap(),
            Some("sonarsource/sonar-scanner-cli:latest")
        );
    }

    #[test]
    fn scanner_identity_is_independent_from_runner() {
        for command in ["run", "validate"] {
            let cli = Cli::try_parse_from([
                "v8-ci",
                command,
                "--docker-context",
                "runner-A",
                "--expected-docker-endpoint",
                "ssh://runner",
                "--expected-docker-image-id",
                "sha256:runner",
                "--sonar-docker-context",
                "scanner-C",
                "--expected-sonar-docker-endpoint",
                "ssh://scanner",
                "--expected-sonar-docker-image-id",
                "sha256:scanner",
            ])
            .unwrap();
            let scanner = cli.sonar_options();
            assert_eq!(scanner.context.as_deref(), Some("scanner-C"));
            assert_eq!(scanner.expected_endpoint.as_deref(), Some("ssh://scanner"));
            assert_eq!(scanner.expected_image_id.as_deref(), Some("sha256:scanner"));
            assert_eq!(cli.docker_options().context.as_deref(), Some("runner-A"));
            assert_eq!(
                cli.docker_options().expected_image_id.as_deref(),
                Some("sha256:runner")
            );
        }
    }

    #[test]
    fn scanner_falls_back_to_selected_context_but_never_runner_image_id() {
        let cli = Cli::try_parse_from([
            "v8-ci",
            "run",
            "--docker-context",
            "selected-A",
            "--expected-docker-endpoint",
            "ssh://selected",
            "--expected-docker-image-id",
            "sha256:runner",
        ])
        .unwrap();
        let scanner = cli.sonar_options();
        assert_eq!(scanner.context.as_deref(), Some("selected-A"));
        assert_eq!(scanner.expected_endpoint.as_deref(), Some("ssh://selected"));
        assert!(scanner.expected_image_id.is_none());
    }
}

#[derive(Parser)]
#[command(name = "v8-ci", version)]
pub struct Cli {
    /// Override the main Docker executor image for a fresh invocation; never rewrites YAML.
    #[arg(long, global = true)]
    pub execution_image: Option<String>,
    #[arg(long, default_value = "v8ci.yaml")]
    pub config: PathBuf,
    #[arg(long, env = "V8_CI_POLICY")]
    pub policy: Option<PathBuf>,
    /// Emit protocol 1 JSON Lines on stdout; diagnostics remain on stderr.
    #[arg(long, global = true)]
    pub gui_events: bool,
    /// Read process-scoped protocol 1 cancellation commands from stdin.
    #[arg(long, global = true)]
    pub gui_control: bool,
    #[command(subcommand)]
    pub command: Command,
}

#[derive(Args, Clone, Default)]
pub struct DockerContextArgs {
    #[arg(long)]
    pub docker_context: Option<String>,
    #[arg(long)]
    pub expected_docker_endpoint: Option<String>,
}

#[derive(Args, Clone, Default)]
pub struct DockerArgs {
    /// Use the separately managed scanner; requires the selected daemon and immutable scanner ID.
    #[arg(long, value_parser = ["sonarsource/sonar-scanner-cli:latest"], requires_all = ["sonar_docker_context", "expected_sonar_docker_endpoint", "expected_sonar_docker_image_id"])]
    pub managed_sonar_scanner_image: Option<String>,
    #[command(flatten)]
    pub context: DockerContextArgs,
    #[arg(long)]
    pub expected_docker_image_id: Option<String>,
    #[arg(long)]
    pub sonar_docker_context: Option<String>,
    #[arg(long)]
    pub expected_sonar_docker_endpoint: Option<String>,
    #[arg(long)]
    pub expected_sonar_docker_image_id: Option<String>,
}

impl Cli {
    pub fn managed_sonar_image(&self) -> Result<Option<&str>, String> {
        let (args, allowed) = match &self.command {
            Command::Run {
                docker,
                handoff_out,
                ..
            } => (docker, handoff_out.is_none()),
            Command::Validate { docker, staged, .. } => (docker, !staged),
            Command::Continue { docker, .. } => (docker, false),
            _ => return Ok(None),
        };
        if let Some(image) = args.managed_sonar_scanner_image.as_deref() {
            let id = args.expected_sonar_docker_image_id.as_deref().unwrap_or("");
            if !allowed
                || image != "sonarsource/sonar-scanner-cli:latest"
                || args
                    .sonar_docker_context
                    .as_deref()
                    .is_none_or(str::is_empty)
                || args
                    .expected_sonar_docker_endpoint
                    .as_deref()
                    .is_none_or(str::is_empty)
                || !id.strip_prefix("sha256:").is_some_and(|hash| {
                    hash.len() == 64 && hash.bytes().all(|value| value.is_ascii_hexdigit())
                })
            {
                return Err("managed Sonar Scanner requires a fresh run and a complete daemon/image identity".into());
            }
        }
        Ok(args.managed_sonar_scanner_image.as_deref())
    }

    pub fn sonar_options(&self) -> crate::executor::DockerExecutionOptions {
        let docker = self.docker_options();
        let args = match &self.command {
            Command::Validate { docker, .. }
            | Command::Run { docker, .. }
            | Command::Continue { docker, .. } => docker,
            _ => return Default::default(),
        };
        let independent = args.sonar_docker_context.is_some()
            || args.expected_sonar_docker_endpoint.is_some()
            || args.expected_sonar_docker_image_id.is_some();
        crate::executor::DockerExecutionOptions {
            context: args.sonar_docker_context.clone().or(docker.context),
            expected_endpoint: if independent {
                args.expected_sonar_docker_endpoint.clone()
            } else {
                docker.expected_endpoint
            },
            expected_image_id: args.expected_sonar_docker_image_id.clone(),
        }
    }

    pub fn docker_options(&self) -> crate::executor::DockerExecutionOptions {
        let (context, image_id) = match &self.command {
            Command::Validate { docker, .. }
            | Command::Run { docker, .. }
            | Command::Continue { docker, .. } => {
                (&docker.context, docker.expected_docker_image_id.clone())
            }
            Command::Cleanup { docker, .. } => (docker, None),
            _ => return Default::default(),
        };
        crate::executor::DockerExecutionOptions {
            context: context.docker_context.clone(),
            expected_endpoint: context.expected_docker_endpoint.clone(),
            expected_image_id: image_id,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, ValueEnum)]
pub enum CiContextSource {
    Gitflic,
    Gitlab,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, ValueEnum, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ReconciliationOutcome {
    NoEffect,
    Applied,
    Unknown,
}

#[derive(Subcommand)]
pub enum AllureProjectJournalCommand {
    List,
    Resolve {
        #[arg(long)]
        owner: uuid::Uuid,
        #[arg(long)]
        operation: uuid::Uuid,
        #[arg(long)]
        phase: String,
        #[arg(long)]
        outcome: ReconciliationOutcome,
    },
}

#[derive(Clone, Debug)]
pub enum SegmentBoundary {
    Through(String),
    Before(String),
}

impl SegmentBoundary {
    pub fn from_options(through: Option<&str>, before: Option<&str>) -> Option<Self> {
        match (through, before) {
            (Some(target), None) => Some(Self::Through(target.to_owned())),
            (None, Some(target)) => Some(Self::Before(target.to_owned())),
            _ => None,
        }
    }

    pub fn target(&self) -> &str {
        match self {
            Self::Through(target) | Self::Before(target) => target,
        }
    }

    pub fn is_cleanup(&self) -> bool {
        matches!(self, Self::Through(target) if target == "v8.cleanup")
    }

    pub fn prefix<'a>(
        &self,
        plan: &'a crate::domain::Plan,
    ) -> Result<crate::domain::PlanPrefix<'a>, crate::planner::PlannerError> {
        let target = crate::domain::StepId::new(self.target());
        match self {
            Self::Through(_) => plan.prefix_through(&target),
            Self::Before(_) => plan.prefix_before(&target),
        }
    }
}

#[derive(Subcommand)]
pub enum Command {
    #[command(hide = true)]
    AllureCheck,
    #[command(group(clap::ArgGroup::new("frontier").args(["through", "before"])))]
    Validate {
        #[command(flatten)]
        docker: DockerArgs,
        #[arg(long)]
        profile: Option<String>,
        #[arg(long)]
        pipeline: Option<String>,
        #[arg(long, conflicts_with_all = ["staged", "through", "before", "context", "ci_context", "handoff_in", "handoff_out"])]
        only_stage: Vec<String>,
        #[arg(long, requires = "frontier")]
        staged: bool,
        #[arg(long, requires = "staged")]
        through: Option<String>,
        /// Stop before this step, preserving the configured order and dependencies.
        #[arg(long, requires = "staged")]
        before: Option<String>,
        #[arg(long, requires = "staged", conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long, requires = "staged")]
        ci_context: Option<CiContextSource>,
        #[arg(long, requires = "staged")]
        handoff_in: Option<PathBuf>,
        #[arg(long, requires = "staged")]
        handoff_out: Option<PathBuf>,
    },
    Plan {
        pipeline: String,
        #[arg(long)]
        profile: Option<String>,
        #[arg(long, conflicts_with = "catalog_only")]
        only_stage: Vec<String>,
        #[arg(long)]
        catalog_only: bool,
        /// Read the YAML draft from stdin, resolving paths relative to --config.
        #[arg(long)]
        draft_stdin: bool,
    },
    #[command(group(clap::ArgGroup::new("frontier").args(["through", "before"])))]
    Run {
        #[command(flatten)]
        docker: DockerArgs,
        pipeline: Option<String>,
        #[arg(long)]
        profile: Option<String>,
        #[arg(long)]
        keep_failed_infobase: bool,
        #[arg(long, conflicts_with_all = ["through", "before", "context", "ci_context", "handoff_out"])]
        only_stage: Vec<String>,
        #[arg(long, requires = "handoff_out")]
        through: Option<String>,
        /// Stop before this step, preserving the configured order and dependencies.
        #[arg(long, requires = "handoff_out")]
        before: Option<String>,
        #[arg(long, requires = "frontier", conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long, requires = "frontier")]
        ci_context: Option<CiContextSource>,
        #[arg(long, requires = "frontier")]
        handoff_out: Option<PathBuf>,
    },
    Continue {
        #[command(flatten)]
        docker: DockerArgs,
        #[arg(long)]
        handoff: Option<PathBuf>,
        #[arg(long)]
        handoff_out: Option<PathBuf>,
        #[arg(long, conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long)]
        ci_context: Option<CiContextSource>,
        #[arg(long, required = true)]
        through: String,
    },
    /// Record the verified outcome of an interrupted Allure request.
    ReconcileAllure {
        #[arg(long, value_parser = parse_uuid)]
        run_id: String,
        #[arg(long)]
        operation: uuid::Uuid,
        #[arg(long)]
        phase: String,
        #[arg(long)]
        outcome: ReconciliationOutcome,
        #[arg(long)]
        report_url: Option<String>,
        #[arg(long, conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long)]
        ci_context: Option<CiContextSource>,
    },
    /// Inspect or reconcile unresolved mutations of a configured Allure project.
    AllureProjectJournal {
        #[arg(long)]
        project: String,
        #[command(subcommand)]
        action: AllureProjectJournalCommand,
    },
    Cleanup {
        #[command(flatten)]
        docker: DockerContextArgs,
        #[arg(long, value_parser = parse_uuid)]
        run_id: String,
        /// Recover an abandoned local Docker prepare workspace and retain its logs.
        #[arg(long, conflicts_with = "root_id")]
        local: bool,
        #[arg(long, conflicts_with = "local")]
        root_id: Option<String>,
    },
    #[command(group(clap::ArgGroup::new("clean_target_root").args(["root_id", "local"])))]
    Clean {
        /// Remove only this terminal run, ignoring the age filter. Requires --root-id or --local.
        #[arg(long, value_parser = parse_uuid, requires = "clean_target_root")]
        run_id: Option<String>,
        /// Select local result history for an exact run.
        #[arg(long, requires = "run_id", conflicts_with = "root_id")]
        local: bool,
        #[arg(long, conflicts_with_all = ["gui_events", "gui_control"])]
        json: bool,
        #[arg(long, default_value = "24h", value_parser = parse_positive_duration)]
        older_than: std::time::Duration,
        #[arg(long)]
        root_id: Option<String>,
        #[arg(long)]
        dry_run: bool,
    },
}

fn parse_uuid(value: &str) -> Result<String, String> {
    uuid::Uuid::parse_str(value)
        .map(|value| value.to_string())
        .map_err(|_| "run-id must be a UUID".to_owned())
}

fn parse_positive_duration(value: &str) -> Result<std::time::Duration, String> {
    let duration = crate::config::parse_duration(value).map_err(|error| error.to_string())?;
    if duration.is_zero() {
        Err("duration must be greater than zero".to_owned())
    } else {
        Ok(duration)
    }
}
