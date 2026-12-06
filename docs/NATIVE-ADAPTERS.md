# Native generator adapter foundation — Phase 5

## Implemented

- Bounded discovery of explicitly selected directories, recognizing xLODGen, TexGen, DynDOLOD and their distinct worker executables, with file version and SHA-256 fingerprints. Discovery never selects an ambiguous installation automatically.
- Explicit SSE launch plans using documented -sse, -d:, -o:, optional -m: and -p: arguments, passed using ProcessStartInfo.ArgumentList rather than a shell. Reject workers, modified binaries, missing Skyrim.esm, overlapping output/game/tool directories, nonempty output and unsupported reparse paths. This first managed-output implementation requires a dedicated external directory; existing nested/manual output layouts are not modified. Native preset editing, settings verification and -t: temporary path control are later work.
- Windows frontend launch primitive with explicit authorization, attempt identity and conservative existing-generator/worker process collision check. Keep the live process handle, PID, start time and executable path. Do not adopt arbitrary processes, kill processes, or automatically retry uncertain launches. The controller must hold the installation and output leases, persist the attempt before launch and verify settings/storage; those integration gates are not yet implemented.
- Prelaunch log baseline containing the existing byte count and SHA-256. Read only complete lines appended since the baseline; reject changed prefixes, multiple new sessions, unexpected tool/version labels and inconsistent bound headers. Current reader is a bounded (64 MiB default) snapshot reread, not an incremental file watcher. Legacy single-byte logs are supported for ASCII marker recognition; exact display encoding may require an explicit encoding. Truncated/rotated logs require reconciliation rather than automatic adoption.
- Read-only Win32 window discovery with bounded text queries, scoped to the live owned frontend PID. Reject incomplete snapshots and ambiguous or unfamiliar visible windows. Alpha 211 English control rules identify the captured TexGen Start, DynDOLOD Advanced OK and DynDOLOD completion Save and Exit candidates. The destructive Save, Zip and Exit command is deliberately not offered. No native command dispatch is implemented.
- Combine native observations with bound session log diagnostics and required worldspace/occlusion evidence. Fatal evidence overrides stale progress. Save candidates require verified absence of workers; unknown worker state does not authorize action. A candidate is not an action receipt or a completed generation/save checkpoint.

## Evidence and limits

Control layouts are derived from the captured Alpha 211 prototype observations documented in the [feasibility findings](FEASIBILITY-FINDINGS-2026-12-05.md). The existing Help invocation test does not establish Start/OK/Save invocation safety. The TexGen completion log marker was also checked against the actual supplied log. TexGen completion window controls are still unvalidated. xLODGen has discovery and launch planning only; its option, completion and control handling remains manual until evidence is collected. Unknown versions use manual controls instead of applying Alpha 211 selectors.

Actual process launch, window probing, worker ownership tracking, session binding persistence, safe start/save dispatch, restart reconciliation, native preset management and live coordinator orchestration must be validated separately. The launcher is an explicitly authorized primitive, not a complete unattended pipeline; process scanning is not an atomic lock. Path checks do not establish race-proof filesystem identity. There is no automatic UI input, no background polling scheduler, and no game or modlist modification performed by development or tests.

References for launch options:
- https://dyndolod.info/Help/Command-Line-Argument
- https://dyndolod.info/Help/xLODGen

## Local tests

Thirteen additional scenarios cover executable identity, worker rejection, shell-free argument construction, prior-session isolation, incomplete log lines, log mutation, version mismatch, scoped native candidates, ambiguous/disabled controls, save-only selection, unfamiliar dialogs, and combined session/worker gating. Total harness: 69 authored scenarios.

Run locally with the .NET 10 SDK:

    dotnet run --project tests/LODManager.Core.Tests/LODManager.Core.Tests.csproj --configuration Release

No SDK is available in the current development environment, so compilation and tests remain unverified. No GitHub Actions or paid hosted CI. Live generator tests remain deferred until the installation is available and a specific test can answer a remaining feasibility question without needless generation.

## Next work

Build the Vortex companion contract and integration foundation, then wire the coordinator, leases, native preset handling, worker tracking and version-gated native actions. Do not treat these primitives as an unattended production workflow until the end-to-end gates pass.
