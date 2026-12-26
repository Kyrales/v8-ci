mod generation;
mod handoff;
pub(crate) use handoff::{
    sanitized_run_diagnostic, validate_output as validate_handoff_output,
};
mod identity;
mod reservation;

pub use generation::{
    AttemptId, GenerationClaim, GenerationError, GenerationLease, GenerationRecord,
    GenerationState, GenerationStore, RecoveryAction,
};
pub use handoff::{
    HandoffArtifact, HandoffError, HandoffExporter, HandoffImporter, HandoffManifestV1,
    ImportedHandoff,
};
pub(crate) use identity::context_sha256;
pub use identity::{
    IdentityError, ManagedRunLocator, ProvisionalInvocationIdentity, RunIdentity,
    TrustedBinaryError, TrustedBinaryIdentity, verify_trusted_binary,
};
pub use reservation::{
    DurableReservation, OrdinaryRunIdentity, ReservationError, ReservationIdentity,
    ReservationLifecycle, ReservationResource, ReservationStore,
};
