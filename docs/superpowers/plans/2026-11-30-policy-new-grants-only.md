# Host policy review only for new grants

User-approved behavior: GUI prompts only when a project needs permissions never approved before. Profile comments, formatting/order, removing grants and returning to an approved profile must not prompt. Keep exact-file execution trust and atomic after-save approval.

1. Extract canonical permission atoms from policy YAML, including environment, mounts, locks, Sonar endpoint/root pairs, resource registry and continuation settings. Remember accepted atoms per project in the user trust store. Do not merge separate Sonar/root-ID fields into unintended combinations. Treat reduced handoff numeric maxima as covered.
2. Migrate old exact-file approvals only if the trusted file bytes still match their saved hash. Never derive trust from unapproved repository YAML. Retain historical grants across profiles, but never add rejected/failed-save changes.
3. Before saving, show only new grants; silently approve a policy containing only previously accepted grants. Keep review-time hash/input rechecks and runtime exact bytes/path checks. Persist cumulative permissions only after a successful save.
4. Test profile switching, narrowing/removal, reload/migration, new-grant cancellation, external tampering and grant-field completeness. Independent review, then standard build-release.ps1 once GUI is closed; verify packaging/checksums. No push.
