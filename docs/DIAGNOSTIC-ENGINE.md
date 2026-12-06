# Diagnostic engine — Phase 2

## Implemented

A pure C# parser and observation arbiter for the observed DynDOLOD/TexGen Alpha 211 log formats. No tool execution or UI dispatch is performed.

- Bind log evidence to the exact expected session header and generator. Reject a missing, duplicate or superseded session instead of trusting an old success message in an appended log.
- Bind observations to the expected attempt ID and adapter-verified process ownership. Never treat a main-window title as proof of generation success.
- Fatal modals and known fatal log messages override normal progress, including an active worker or earlier generation success. The recognized Texconv failure is attributed to generation; the observed archive failure is attributed to packaging. Other fatal dialogs remain unclassified. Neither failure is automatically assumed transient.
- A recognized completion modal plus generation markers, required worldspace markers, optional occlusion marker and no remaining workers yields a candidate save-only or exit state. It does not certify saved assets, dispatch a command, or complete the job.
- Unknown dialogs, unexpected exit, conflicting observations and already-requested saving/packaging require reconciliation.
- Group unresolved FormIDs by affected plugin and reference; non-power-of-two textures and missing assets by normalized asset path; contiguous malformed container subrecords by their reported record. Preserve occurrence count, highest severity and example detail. Other messages use exact-text grouping; no automatic mod changes.
- Diagnostic details are local evidence. Raw examples can contain personal paths and must not be published or sent without sanitization.

## Integration constraints

The future adapter must capture the session header after launching the owned process and verify process identity, worker ownership, modal hierarchy and supported version. Pass complete log lines only; partial-tail buffering and incremental log reading are not implemented yet. Current parser scans a supplied sequence, not a continuously watched file. The arbiter cannot establish that its input observations are truthful; they must come from a verified adapter. It does not advance JobStore checkpoints; the coordinator must reconcile a decision with the active operation and independently verify output before completing a checkpoint. Unknown failures and ambiguous observations must not automatically retry. Other versions and xLODGen require their own validated signal rules.

## Validation

Ten new synthetic regression scenarios reproduce the relevant observed session, modal, completion, corruption and repeated diagnostic cases without retaining a private modlist or personal paths. Total harness: 28 scenarios including the previous core tests. Earlier hosted workflow attempts failed before compilation. The workflow has been removed because the maintainer explicitly prohibits GitHub Actions. Do not configure, trigger, or rerun hosted workflows. The current environment lacks the .NET SDK; run the harness locally when an SDK is available. Runtime validation remains pending, not passed. Do not treat this as a successful release gate.

Next: establish local build and regression validation; add incremental session-scoped log capture and verified adapter integration; implement transactional output manifests and independent archive verification. Avoid additional Skyrim generation solely for these unit tests.
