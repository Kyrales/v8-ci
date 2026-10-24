mod exceptions;
mod executor;
mod junit;

pub use executor::{SyntaxRequest, SyntaxResult, SyntaxStepExecutor};

pub use exceptions::{FilteredSyntaxReport, SyntaxExceptionSet};
pub use junit::render_junit;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SyntaxVerdict {
    Clean,
    IssuesFound,
    ToolFailed,
}
