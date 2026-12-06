# Core implementation — first development increment

The initial C#/.NET 10 library implements a pure job lifecycle and a single-writer local JSON checkpoint store. This is production-oriented core code, not yet a desktop application or executable generator integration.

Each standard stage has preflight, generate, save, validate output, package, verify archive, install, deploy and cleanup checkpoints. Stages are sequential; a later stage cannot start before its predecessor finishes. This intentionally restricts the first implementation to the standard archive-based pipeline; optional stages, direct folder install and dependency-aware partial regeneration will need an explicit plan contract later.

An attempt is assigned a unique ID, then persisted as Running before external dispatch. The coordinator must perform dispatch only after the write succeeds, and must never dispatch a recovered Running attempt a second time. On restart, reconcile actual process and artifact state first. After reconciliation the coordinator may record a verified receipt or failure for that attempt; if its outcome cannot be established, pause for human review. Receipt and recovery check arguments are adapter-supplied claims, not independent artifact verification by this library.

A failed attempt retains earlier successful checkpoints. Default automatic retry budgets are one per operation, two per job. Only classified transient failures are eligible; repeated normalized signatures, missing recovery checks, unknown/deterministic failures or depleted budgets block automation. Explicit manual authorization can permit a reconciled retry but never silently replenishes budgets. Normalized signatures must be provided by adapters; actual failure classification and normalization are not yet implemented.

The store serializes immutable snapshots under an exclusive file lease, flushes a same-directory temporary file and renames it to the checkpoint path. Corrupt or unsupported checkpoints fail closed. This guards against concurrent cooperating writers and common interrupted-write scenarios, not arbitrary filesystem corruption, malicious modification, storage failure, or every power-loss scenario. The caller must keep checkpoint paths in manager-owned local storage and use the transition methods, not construct arbitrary replacement snapshots. Future work includes stronger recovery journal/durability tests, input and artifact reconciliation, process ownership, operation dispatch and filesystem transactions.

## Automated regression harness

No external test framework packages are required. With the .NET 10 SDK:

```sh
dotnet run --project tests/LODManager.Core.Tests/LODManager.Core.Tests.csproj --configuration Release
```

Tests cover sequencing, retry classification and budgets, failure signatures, preservation of generation checkpoints, stale attempt receipts, restart behavior, concurrent lease acquisition, invalid transitions and corrupted checkpoint handling. Run tests locally in an available .NET SDK environment or via the maintainer's local build/test workflow. GitHub Actions is prohibited for this project; do not configure, trigger, or rerun hosted workflows. Test results must be verified from actual local execution. The tests have not yet been validated.

## Next increments

1. Confirm core build and test results; address any defects.
2. Add structured adapter evidence, normalized diagnostics and state arbitration using sanitized examples from the feasibility report.
3. Implement output manifests, independent archive packaging/verification and per-volume storage monitoring; include large/ZIP64 and injected-failure tests.
4. Connect native tool adapters and Vortex bridge only after their contracts can enforce checkpoints and safely reconcile actual side effects. Validate remaining live feasibility gates on the normal patching workflow.

Subsequent increments: [Diagnostic engine](DIAGNOSTIC-ENGINE.md) and [Output and archive transactions](OUTPUT-TRANSACTIONS.md). These implement standalone diagnostic arbitration and manifest-backed ZIP packaging/verification. They are not yet wired into a live coordinator. The core does not yet execute generators, delete generated files, contact Vortex, monitor disk space or detect actual external process state.
