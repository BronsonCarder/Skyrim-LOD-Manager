# Feasibility findings — 2026-12-05

Status: observations from Windows prototype 0.1.1 and the maintainer's normal Skyrim SE/AE patching workflow. These are development evidence, not claims that the production manager already implements these capabilities. All paths, runtime handles, account identifiers and full modlists are intentionally omitted from this public record.

## Observed controls and states

DynDOLOD/TexGen Alpha 211; xLODGen 4.1.5.0. Native controls are version-specific candidates, not a stable upstream API.

| Observation | Result |
| --- | --- |
| Installation discovery | Shared DynDOLOD/TexGen root and nested xLODGen recognized; worker variants distinguished from frontends. |
| TexGen options | Native Start, Help and Cancel buttons identified; Help invocation confirmed via BM_CLICK when visible. Start and minimized/background invocation remain untested. |
| DynDOLOD advanced options | Native controls identified, including OK and preset controls; invocation untested. |
| Active worker detection | LODGenx64Win10 detected during a fatal DynDOLOD dialog. Worker ownership and exit verification still need testing. |
| Error dialog | #32770 window; MainInstruction heading, ContentLink detail, CommandButton_3 Exit DynDOLOD on observed error dialog. Native handle available; extraction observed, invocation untested. |
| Successful completion | Plugin and occlusion success markers plus object LOD completion for 17 worldspaces; completion dialog captured. Save and Exit: CommandButton_6; Save, Zip and Exit: CommandButton_11. Actual automated save/exit untested. |
| Archive fixture | Small 206-byte ZIP creation/replacement passed; not evidence of large-archive reliability. |
| Vortex bridge | Mock coverage only; real installation/deployment not yet validated. |

Both a fatal error and a successful completion dialog appeared while the main window title continued to show an earlier active-generation operation. A worker also remained visible during the fatal error. Treat title and process activity as progress hints only; prioritize verified modal state and log evidence. Resolve current controls by process identity, hierarchy, semantic text and supported version, never recorded HWNDs. Unknown dialogs pause the job.

## Incident A: generation failure

First generation attempt failed with Texconv error 80070003 (path not found) at elapsed 17:14, involving a temporary DDS conversion. Probe captured error heading, texture, command line, underlying log and a still-running worker. A second attempt with the same generation configuration progressed past the error and completed generation. This suggests a transient failure; underlying cause was not established. Do not globally classify all path-not-found failures as transient: distinguish temporary paths from missing required inputs and verify prerequisites before any retry.

Implications: preserve earlier completed stages, stop on fatal modal regardless of main window title, reconcile workers and partial output before retrying, and persist bounded retry counters across process restarts.

## Incident B: downstream packaging failure

Second attempt reported successful DynDOLOD plugin generation, separate Occlusion.esp generation, and object LOD generation for 17 worldspaces at elapsed 1:38:36. Completion prompt appeared at 1:38:39. The later log records the following sequence (relative times; paths removed):

- 1:43:37 — Save, Zip and Exit selected; saving DynDOLOD.esm.
- 1:43:39 — saving DynDOLOD.esp.
- 1:43:41 — saving Occlusion.esp.
- 1:43:49 — creating ZIP.
- 1:44:20 — unspecified archive processing error.

The original ZIP measured 3,375,366,144 bytes. WinRAR reported unexpected end of archive and corruption; Vortex could not install it. The uncompressed output was absent after native packaging. Recycle Bin entries were identified by deletion timestamps as belonging to the earlier failed attempt, not the completed one. No visible compression error was reported by the maintainer. Exact cause of archive failure (disk space, library limitation, I/O, etc.) is unknown. After the failure, the maintainer reported only about 18 GB free. This makes storage pressure a plausible hypothesis and a preflight concern for the next generation, but it is not a measurement of available space during compression and does not establish causation. A historical uncompressed output of roughly 25 GB may exceed the currently available space even before temporary overhead. Measure actual free space before the next run and choose a suitable volume. No independent validation of every generated asset or saved plugin was performed.

This is evidence of reported generation success followed by verified packaging failure, not overall job success. The ZIP was about 28% of the maintainer's rough historical compressed size of 12 GB. Historical size is a plausibility signal, not an exact expected output or proof of completeness.

Design response: use Save and Exit, validate saved output, independently package and verify, install/deploy, and only then clean disposable source copies. Retain valid upstream work after downstream failure. Do not depend on native destructive ZIP operation. Test large ZIP/ZIP64 and archive corruption, incomplete writes, interrupted compression, disk exhaustion, installation failure, restart recovery and preservation of validated outputs. A retry of packaging must not launch the generator again. Actual save-only invocation and large archive implementation remain unvalidated.

## Initial storage observations

User-reported bytes from the same patching cycle. Decimal GB used for display. Exact measurements are retained here for development; they are not universal defaults.

| Patch | Uncompressed bytes | Archive bytes | Archive reduction | Status |
| --- | ---: | ---: | ---: | --- |
| xLODGen | 6,750,634,619 | 2,586,160,751 | 61.7% | Reported sizes; integrity not independently tested here |
| TexGen | 551,747,632 | 271,042,415 | 50.9% | Reported sizes; integrity not independently tested here |
| DynDOLOD + occlusion | Unknown | 3,375,366,144 | Unknown | Corrupt; exclude from successful output-size training |

xLODGen and TexGen combined: 7,302,382,251 uncompressed bytes, 2,857,203,166 archived bytes. Prior DynDOLOD compressed size roughly 12 GB, uncompressed roughly 25 GB by recollection only. Native/external packaging methods may differ; compression ratio is method-specific. No measured peak working storage, final installed physical disk allocation, or archive timing benchmark for successful DynDOLOD packaging yet. The 31-second failed compression is not a successful throughput sample. The observed generation duration is useful as a generation-only timing sample. Record failed attempts separately; incomplete consumption may be a lower bound, not a complete peak.

### Follow-up: successful-looking manual packaging after reclaiming disk space

The maintainer subsequently reported a dynamically grown Windows pagefile of roughly 90 GB and a restart that restored free space to over 100 GB. The next DynDOLOD run used the save-only/manual packaging workflow and was reported to appear to work properly. The maintainer subsequently confirmed that WinRAR's archive test completed with no errors. Archive integrity therefore passed according to the reported test; no contemporaneous disk trace, independent comparison against a source-file manifest, or deployment log was supplied.

| Patch | Uncompressed bytes | Compressed bytes | Reduction |
| --- | ---: | ---: | ---: |
| DynDOLOD + occlusion (new run) | 12,367,491,348 | 8,290,329,144 | 33.0% |
| Combined pipeline (including earlier xLODGen and TexGen samples) | 19,669,873,599 | 11,147,532,310 | 43.3% |

The measured output supersedes the earlier rough historical estimates for this sample. Use it as an integrity-tested archive-size benchmark. Source-manifest completeness and Vortex installation/deployment are separate checks and remain unconfirmed in this record. The corrupt archive was about 40.7% of the new archive's size, but different compression methods/settings prevent interpreting that as a fraction of generated assets recovered.

Holding the new uncompressed and compressed DynDOLOD outputs simultaneously requires 20.66 GB of logical file storage, before temporary overhead. The earlier post-failure 18 GB free reading does not establish available space at failure, but storage pressure is a strong hypothesis. Neither the restart nor the new packaging method isolates the original cause. Actual peak working space remains unmeasured. Check per-volume free space continuously; external processes and dynamic pagefile growth can consume space after preflight. Do not change system paging settings automatically.

## Incident C: diagnostic triage

The second session's log contains 162 tagged errors: 152 non-power-of-two texture-resolution messages, 7 unresolved FormIDs associated with one reference, 2 missing Papyrus scripts, and 1 archive processing error. Additionally, 59 parser error lines concern unexpected/out-of-order container subrecords in two records; about 335 tagged warning occurrences (nested markers may affect raw counts). Most warnings repeat texture dimensions, misplaced references and other recurring conditions. Counts are occurrences, not independent defects.

Examples of groups and recommended investigation (not verified repairs):
- Non-power-of-two LOD texture inputs: investigate atlas participation and known upstream behavior before recommending resizes. Repetition does not establish fatality.
- Unresolved FormIDs: group by plugin and affected record; inspect winning overrides.
- Missing scripts and meshes/textures: identify exact missing paths and provider; investigate installed assets and patches, not blanket regeneration.
- Malformed container inventories: group by record, inspect winning overrides in xEdit. These may affect gameplay even if irrelevant to LOD.
- Duplicate references ignored for LOD, script-property mismatches, nonpersistent targets, navmesh warnings and wrong-cell references: distinguish tool-handled conditions from actionable defects; avoid automatic plugin edits.

None of these diagnostic groups has been shown to cause archive corruption. Do not publish the full modlist or raw log. Retain exact diagnostic details locally, allow user-reviewed sanitized exports, and provide links to relevant upstream help where known. Do not promise that every warning needs a fix or that a completed generator proves a clean modlist.

## Remaining validation gates

1. Validate xLODGen frontend configuration, initiation, progress and completion; determine exact native persistence formats for xLODGen and TexGen.
2. Validate actual Start/OK and save-only invocation under explicit, manager-owned process control; verify transitions, avoid duplicate dispatch. Collect successful TexGen and xLODGen completion states as needed.
3. Implement and test state machine, normalized diagnostics, retry budgets, ownership and recovery using sanitized synthetic fixtures based on these observations. Regression tests should cover stale titles in both success and failure, live workers during error, repeated transient error across processes, and failures after generation success.
4. Validate archive integrity/completeness at realistic sizes and file counts, compression methods and disk-space accounting; benchmark on ordinary generation runs.
5. Validate Vortex live install, conflict handling, deployment, failure/restart recovery and safe replacement.
6. Instrument local statistics and validate end-to-end pipeline. Avoid demanding extra expensive generation solely to reproduce already documented dialogs.

Source basis: maintainer's prototype 0.1.1 reports (error and completion), combined DynDOLOD session log, WinRAR/Vortex failure observations, and reported output sizes on 2026-12-05. Raw reports are deliberately not included. Findings are version- and environment-specific.
