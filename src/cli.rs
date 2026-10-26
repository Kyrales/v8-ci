use clap::{Args, Parser, Subcommand, ValueEnum};
use std::path::PathBuf;

#[derive(Parser)]
#[command(name = "v8-ci", version)]
pub struct Cli {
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
    #[command(flatten)]
    pub context: DockerContextArgs,
    #[arg(long)]
    pub expected_docker_image_id: Option<String>,
}

impl Cli {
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
