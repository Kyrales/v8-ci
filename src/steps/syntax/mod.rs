mod exceptions;
mod junit;

pub use exceptions::{FilteredSyntaxReport, SyntaxExceptionSet};
pub use junit::render_junit;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SyntaxVerdict {
    Clean,
    IssuesFound,
    ToolFailed,
}
