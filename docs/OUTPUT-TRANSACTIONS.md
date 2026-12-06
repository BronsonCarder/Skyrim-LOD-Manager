# Output and archive transactions — Phase 3

## Scope

The new OutputArchives service handles isolated, quiescent, manager-owned output directories. It is intentionally independent of generator UI and Vortex integration. ZIP is the initial conventional archive format; RAR/7z and direct-folder installation are deferred. It uses the .NET 10 standard library and no new external dependencies. Compression defaults to Optimal but is configurable; actual throughput and compression ratios remain unbenchmarked.

## Lifecycle

1. Capture a deterministic, sorted source-file manifest (game-relative path, Int64 byte length, SHA-256, CRC-32). Reject empty inventories, missing required nonempty files, unsafe Windows paths, case collisions, file/directory conflicts and reparse points. Required plugin/asset lists must be supplied by the domain adapter; the manifest alone cannot prove generation completeness.
2. Verify the current source inventory against the manifest. Require an archive destination outside the source tree, in an existing non-reparse-point directory.
3. Create an attempt-owned uniquely named partial file in the destination directory. Stream each source into ZIP, checking its byte count and SHA-256 against the manifest; no full asset or archive is buffered in memory.
4. Close the ZIP and flush the temporary file. Reopen and verify every entry: exact path and count, no unexpected/duplicate/unsafe entries, length, expected CRC metadata and SHA-256 of decompressed contents. .NET 10 does not automatically verify CRC-32 while reading entries; manifest CRCs are independently calculated at capture, then compared alongside the content hash.
5. Hash the archive itself and return an archive receipt tied to the source manifest fingerprint, archive SHA-256, size, source size and entry count. Recheck inventory and cancellation before publishing.
6. Publish using a same-directory non-overwriting rename. If any check or write fails, preserve the entire source; attempt to remove only this attempt's temporary archive. A previous archive is never overwritten. A verified published archive may be reverified against a persisted manifest after restart.

Source-file deletion is deliberately absent from this service. The coordinator must persist the manifest and receipt, verify installation/deployment and decide safe cleanup separately. A leftover partial file after abrupt termination is not a published archive; restart reconciliation must verify ownership before removing it. The implementation does not perform deployment, disk reservation, cleanup of generated outputs or checkpoint advancement.

## Safety boundaries

This is a transaction for manager-created ZIP output, not a general-purpose adversarial ZIP parser or sandbox. The service never extracts. It validates central-directory CRC metadata and decompressed contents, not every redundant local header or optional ZIP field. It requires stable, exclusively owned directories; path and reparse checks do not establish race-proof filesystem isolation, canonical alias identity, or protection against malicious concurrent directory replacement. A controller must prevent external mutations, hold the job/installation lease and independently verify the actual artifact at handoff. File sharing and same-volume rename reduce common failures, not all power-loss or filesystem risks. Full semantic plugin/mesh/texture validation and plausibility checks remain domain/storage work.

A failed packaging attempt can be retried with the original validated source manifest after reconciliation, without running DynDOLOD again. A changed input/output requires recapture and deliberate validation rather than silently changing the intended artifact.

## Local regression scenarios

Sixteen additional scenarios bring the shared harness to 44: known SHA/CRC vector, required outputs, roundtrip verification, no overwrite, destination isolation, source inventory changes, same-size mutation during packaging, cancellation, truncated ZIP, missing/extra/duplicate entries, CRC corruption, forged CRC with changed payload, invalid/colliding paths, traversal entries and a real ZIP64 entry-count fixture (65,536 entries).

The ZIP64 fixture covers the entry-count limit, not a >4 GiB file or archive offset. Multi-gigabyte throughput/offset tests, mid-write cancellation, disk-full fault injection, concurrent process recovery and actual Vortex archive compatibility are additional validation gates. No Skyrim regeneration is necessary to test these mechanics.

Run locally with the .NET 10 SDK:

    dotnet run --project tests/LODManager.Core.Tests/LODManager.Core.Tests.csproj --configuration Release

Current environment lacks the SDK; these tests are authored but not executed. No GitHub Actions or paid hosted CI. Next increment: per-volume storage accounting, conservative estimation, runtime monitoring and coordinator integration.
