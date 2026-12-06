# Storage estimation and monitoring — Phase 4

## Implemented

A standalone storage planner, provisional output-size estimator and per-volume safety assessment in the core. No external package dependencies.

- Seed data is the measured xLODGen, TexGen and DynDOLOD output sizes recorded in the feasibility report. The corrupt archive is excluded. The prior native archive sizes for terrain and TexGen are reference observations, not integrity-verified training data.
- Compare local samples only when their stage and opaque profile fingerprint match. Archive estimates additionally require a verified archive and matching compression fingerprint. Failed samples do not train the normal-output model.
- Sparse data uses the largest comparable observation and a configurable provisional planning multiplier (initially 1.25). This is an engineering default, not a measured 95th percentile or guaranteed bound. For unknown compression settings, use estimated uncompressed bytes as a provisional archive budget; metadata and incompressible expansion must still be accounted for. More representative training data, feature-based comparison, empirical calibration and persistence of local history are later work.
- Model physical allocation lifetimes independently by volume. Include generated output, temporary work, archives, staging copies, retained old patches and deployment copies explicitly when constructing the plan. At shared boundaries assume new allocation occurs before reclamation. Existing files consume no additional space relative to the initial reading; only verified releases may be credited. A shared hardlinked allocation must appear once, with the complete shared lifetime. Duplicate allocation IDs are rejected. Physical allocation, actual hardlink identity and reclaimability are caller-supplied facts, not inferred by this service.
- Evaluate peak and final additional bytes per volume. Final additional bytes are a net change relative to the starting disk state, not necessarily the final installed patch size. The eventual UI will show the latter separately and round approximate required space upward in decimal GB.
- Assess fresh measured free space against a configured reserve and a bounded imminent write, separately from estimated remaining demand. A soft estimate warning does not automatically prohibit generation. Confirmed insufficient measured space or unknown/stale readings require intervention or refresh before writes.
- Track lowest observed available space and the largest observed net loss since baseline. This includes external activity (for example Windows pagefile growth) and is not attributable solely to the generator. It can underestimate actual peaks between samples or when unrelated deletions offset writes.
- Provide a local fixed-drive-root sampler using DriveInfo. Production Windows volume identity must resolve mount points and aliases correctly; network and unsupported mappings are not assumed safe. The sampler returns unknown on expected I/O failures.

## Integration still required

The coordinator must construct the stage lifetimes and reserve policy, establish real volume identities, poll before each operation and periodically while running, issue actionable warnings, and choose safe cancellation boundaries. The library provides decisions but does not schedule polling, reserve bytes, automatically terminate external generators, or intercept their writes. Neither polling nor estimates guarantee that another process will not exhaust space before the next check. Never modify Windows pagefile settings automatically.

Track actual artifact sizes separately from the net free-space observations; do not train a tool-specific peak estimator on unqualified net disk changes. Persist comparable sample history locally with user control, then implement optional sanitized reporting. No telemetry or remote submissions are implemented.

The reference pipeline total was 19,669,873,599 uncompressed bytes and 11,147,532,310 compressed bytes. The verified DynDOLOD archive and source alone occupied 20,657,820,492 bytes simultaneously; this excludes temp work, filesystem overhead and install copies. These are examples, not a universal peak requirement.

## Local validation

Twelve additional scenarios cover recorded seed values, excluding failed runs, compression-specific history, rounding, overlapping allocations, separate volumes, reclaim accounting, hardlink double-count prevention, soft warnings vs hard stops, stale/unknown observations and external disk consumption after preflight. The shared regression harness now has 56 authored scenarios.

Run locally with the .NET 10 SDK:

    dotnet run --project tests/LODManager.Core.Tests/LODManager.Core.Tests.csproj --configuration Release

Compilation and execution remain pending in the current SDK-less environment. No GitHub Actions or paid hosted CI. Next: connect the native generator adapters and coordinator to the existing core, archive and storage contracts; validate live operations after rebuilding the local regression suite.
