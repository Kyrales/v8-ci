#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum AppExitCode {
    Success,
    Test,
    Config,
    Infra,
    Cancelled,
}
