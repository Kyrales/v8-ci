use serde::Deserialize;

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Envelope<T> {
    pub ok: bool,
    pub command: String,
    pub duration_ms: u64,
    pub data: T,
    pub warnings: Vec<String>,
    pub steps: Vec<StepResult>,
    #[serde(default)]
    pub error: Option<EnvelopeError>,
}

#[derive(Debug, Deserialize)]
pub(crate) struct ModernEnvelope<T> {
    pub ok: bool,
    pub command: String,
    pub data: T,
    pub error: Option<ModernError>,
}

#[derive(Debug, Deserialize)]
pub(crate) struct ModernError {
    pub code: String,
    pub kind: String,
    pub message: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct EnvelopeError {
    pub code: String,
    pub kind: ErrorKind,
    pub message: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct StepResult {
    pub name: String,
    pub ok: bool,
    pub status: StepStatus,
    pub kind: StepKind,
    pub duration_ms: u64,
    #[serde(default)]
    pub target: Option<String>,
    #[serde(default)]
    pub message: Option<String>,
    #[serde(default)]
    pub diagnostics: Vec<String>,
    #[serde(default)]
    pub errors: Vec<ExecutionError>,
    #[serde(default)]
    pub artifacts: Option<serde_json::Value>,
}

#[derive(Clone, Copy, Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum StepStatus {
    Succeeded,
    Failed,
    Skipped,
    Degraded,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum StepKind {
    Validation,
    ResolveTarget,
    PrepareWorkspace,
    PlatformCommand,
    ParseOutput,
    Publish,
    Cleanup,
    Diagnostics,
    Other,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub(crate) enum ErrorKind {
    Test,
    Runtime,
    Platform,
    Validation,
    Cancelled,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct VersionData {
    pub name: String,
    pub version: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct LaunchData {
    pub ok: bool,
    pub mode: LaunchMode,
    pub pid: Option<u32>,
    pub binary: String,
    pub via: LaunchVia,
    pub provider_dispatched: bool,
    pub platform_resolution: Option<PlatformResolution>,
    pub message: Option<String>,
    #[serde(default)]
    pub mcp_readiness: Option<McpReadiness>,
    #[serde(default)]
    pub external_epf_wait: Option<ExternalEpfWait>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum LaunchMode {
    Designer,
    Thin,
    Thick,
    Ordinary,
    Mcp,
    Web,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum LaunchVia {
    Connection,
    Web,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PlatformResolution {
    pub path: String,
    pub version: Option<String>,
    pub source: PlatformResolutionSource,
    pub installation_root: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub(crate) enum PlatformResolutionSource {
    Explicit,
    DefaultRoot,
    Path,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct McpReadiness {
    pub ok: bool,
    pub url: String,
    pub tools: Vec<String>,
    pub missing_tools: Vec<String>,
    pub message: Option<String>,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExternalEpfWait {
    pub pid: u32,
    pub execute_path: String,
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub output_path: String,
    pub stderr_path: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PushData {
    pub ok: bool,
    pub provider: Option<ProviderReceipt>,
    pub provider_dispatched: bool,
    pub steps: Vec<PushStep>,
    pub duration_ms: u64,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RefusalData {
    pub message: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PushStep {
    pub source_set: String,
    pub mode: PushMode,
    pub ok: bool,
    pub message: Option<String>,
    pub duration_ms: u64,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum PushMode {
    EdtExport,
    Full,
    Partial { file_count: usize },
    Skipped,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ProviderReceipt {
    pub origin: ProviderOrigin,
    pub selected: Option<Provider>,
    #[serde(default)]
    pub skipped: Vec<SkippedProvider>,
}

#[derive(Debug, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case", deny_unknown_fields)]
pub(crate) enum ProviderOrigin {
    Default,
    Override { file: String },
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub(crate) enum Provider {
    Designer,
    Agent,
    Ibcmd,
    IbcmdRs,
    Webinst,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SkippedProvider {
    pub provider: Provider,
    pub reason: String,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct MakeData {
    pub ok: bool,
    pub provider: Option<ProviderReceipt>,
    pub provider_dispatched: bool,
    pub mode: ArtifactBuildMode,
    #[serde(default)]
    pub source_set: Option<String>,
    #[serde(default)]
    pub extension: Option<String>,
    pub output_path: String,
    #[serde(default)]
    pub platform_log_path: Option<String>,
    #[serde(default)]
    pub artifacts: Option<serde_json::Value>,
    pub duration_ms: u64,
    #[serde(default)]
    pub message: Option<String>,
    pub execution: ExecutionOutcome,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum ArtifactBuildMode {
    Unknown,
    ConfigurationCf,
    ExtensionCfe,
    ExternalDataProcessorEpf,
    ExternalReportErf,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct TestData {
    pub ok: bool,
    pub target: TestTarget,
    pub mode: TestMode,
    pub error_kind: Option<TestErrorKind>,
    pub diagnostics: Vec<String>,
    pub retained_paths: Option<serde_json::Value>,
    pub report: Option<serde_json::Value>,
    pub execution: ExecutionOutcome,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum TestTarget {
    All,
    Module { name: String },
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum TestMode {
    Compact,
    Full,
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq)]
#[serde(rename_all = "snake_case")]
pub(crate) enum TestErrorKind {
    BuildFailed,
    InfobaseUnavailable,
    TestSetupFailed,
    EnterpriseSpawnFailed,
    EnterpriseStartupCheckFailed,
    EnterpriseExitedEarly,
    EnterpriseEndUnconfirmed,
    EnterpriseStdoutLogIo,
    EnterpriseStderrLogIo,
    EnterpriseTimedOut,
    EnterpriseExitedNonZero,
    TestFailures,
    JunitNotProduced,
    JunitEmpty,
    JunitMalformed,
    JunitExportFailed,
    NoTestsSelected,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExecutionOutcome {
    pub status: ExecutionStatus,
    #[serde(default)]
    pub errors: Vec<ExecutionError>,
    #[serde(default)]
    pub diagnostics: Vec<String>,
    #[serde(default)]
    pub payload: Option<serde_json::Value>,
    #[serde(default)]
    pub metrics: Option<serde_json::Value>,
    #[serde(default)]
    pub artifacts: Option<serde_json::Value>,
    #[serde(default)]
    pub interruptions: Vec<serde_json::Value>,
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq)]
#[serde(rename_all = "snake_case")]
pub(crate) enum ExecutionStatus {
    Succeeded,
    Failed,
    Cancelled,
    TimedOut,
    InvalidOutput,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExecutionError {
    pub code: String,
    pub message: String,
    #[serde(default)]
    pub details: Vec<String>,
    #[serde(default)]
    pub artifact: Option<serde_json::Value>,
    #[serde(default)]
    pub retryable: bool,
}
