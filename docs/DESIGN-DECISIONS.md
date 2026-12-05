# Skyrim LOD Manager — Design decisions and future direction

**Decision record:** 2026-12-05  
**Status:** Agreed design direction; implementation and compatibility validation ongoing.  
**License:** MIT for project-owned code, as selected by the maintainer. Third-party tools and assets retain their own licenses.

This document records the reasons behind the project's scope and architecture, including ideas that may become relevant if Skyrim LOD Manager eventually evolves into a broader Skyrim Patch Manager. It is not a promise to implement every proposed feature. Revisit the deferred ideas after LOD Manager is independently useful and reliable.

## 1. Product philosophy: user autonomy

> Earn dependency through convenience, not enforce it through incompatibility.

The goal is to make software that people want to use, not software they are forced to use. LOD Manager should be technically optional even if its convenience makes the manual workflow difficult to imagine returning to.

- **Reduce complexity without removing capability.** Common operations should be easy; advanced options should remain accessible.
- **Automate work, not decisions.** Offer sensible defaults and automation of repetitive actions while preserving deliberate user choices and overrides.
- **Respect existing workflows.** Accommodate existing installations, presets, folder layouts, and mod management practices rather than requiring users to reorganize them around this application.
- **Preserve user ownership.** Settings, generated assets, archives, and installed patches remain usable outside the manager.
- **Make adoption reversible.** Users can stop using the manager and resume manual generation without breaking their installation or losing access to their outputs.
- **Justify every restriction.** Restrictions should serve safety, technical necessity, or data integrity, not merely developer convenience.
- **Avoid lock-in.** Use native presets, conventional mod archives and standard mod-manager installations. No proprietary patch format or mandatory online service.

Design review question: **Are we making the user's preferred workflow easier, or making our preferred workflow unavoidable?**

The project's original motivation was the inconvenience of updating DynDOLOD and preserving settings. Its broader value is saving human time, not necessarily accelerating the underlying generators. Unattended operation, fewer manual transitions, reproducible configurations, and reliable recovery are central to that value.

## 2. Product scope

### Agreed initial product

Develop **Skyrim LOD Manager** first, as a standalone, useful product. It orchestrates existing generators rather than replacing their algorithms.

Supported operations planned for the initial product:

- Terrain LOD (xLODGen).
- LOD textures (TexGen).
- Object, tree, grass and dynamic LOD (DynDOLOD), according to selected native options.
- Independent occlusion generation, including the option for a separate occlusion plugin.
- Generate All: dependency-aware generation, validation, packaging, Vortex installation and deployment.

Expose useful native settings with sensible defaults and an advanced section. Individual stages must remain independently usable. An independent occlusion update should not require regenerating unrelated LOD assets.

### Game and manager support

- Primary target: Skyrim Special Edition / Anniversary Edition (the modern Skyrim PC game family).
- Initial mod-manager integration: Vortex.
- Skyrim VR: deferred.
- Enderal SE: possible future, community-assisted compatibility effort; shared tooling does not establish full compatibility.
- Original Skyrim (Legendary Edition), original Enderal, Fallout and other Bethesda games: out of current scope.

Retain a lightweight game definition for game identity, executable, paths, configuration locations and supported tools. Do not build a generalized multi-game framework or promise compatibility that has not been tested.

### Deferred expansion

A broader **Skyrim Patch Manager** is a possible evolution, not a current release commitment. Do not add non-LOD patcher integrations until LOD Manager has established a reliable foundation. Do not prematurely construct a public extension SDK or universal abstraction.

## 3. Architecture

**Patcher-agnostic core does not mean patcher-unaware application.**

Maintain three primary layers, with collection-oriented features composed on top:

| Layer | Responsibility |
| --- | --- |
| Generic orchestration core | Process ownership, scheduling, dependency graphs, configuration transactions, filesystem monitoring, artifact validation mechanisms, packaging, storage budgets, diagnostics, recovery, deployment coordination. |
| Domain-aware subsystems | Knowledge of the type of patch being produced, specialized settings/UI, domain-specific validation, and dependencies. The LOD subsystem understands worldspaces, LOD levels, occlusion and LOD relationships; future mesh or animation subsystems may understand their own concepts. |
| Tool-specific adapters | Executable discovery, native preset formats, command-line arguments, window/control selectors, logs, version compatibility and completion/error signals for a particular generator. |
| Collection management | Reproducible, distributable patches, manifests, provenance, stale-output detection and potential integration with Vortex Mod Verifier. |

Use a small common lifecycle contract: discover, configure, preflight, launch, monitor, validate, collect outputs, and report results. Tool adapters may expose specialized capabilities rather than being forced into a lowest-common-denominator interface. Domain logic belongs outside generic services; it is not forbidden.

Working implementation direction discussed: Windows desktop frontend in C#/.NET (WPF), with a Vortex companion extension in JavaScript/TypeScript and a local IPC boundary (named pipes proposed). This is a working technical direction rather than an immutable requirement. The existing PowerShell/C# probes are feasibility experiments, not the production architecture.

## 4. Tool discovery, settings and updates

- Identify installations by executable identity and path, not solely by folder name. Support shared and nested installations and custom locations. Distinguish xLODGen's frontend from LODGen worker executables.
- Detect version and executable fingerprints, shared configuration locations, game mode, and relevant output roots. Never assume a single hardcoded installation layout.
- Manage native presets and configuration files rather than recreating all settings through UI automation. Preserve unknown keys, unrelated settings, user-selected worldspaces and advanced rules.
- Verify that the intended settings are actually consumed by the generator. File discovery alone does not prove preset loading.
- Preserve user settings across updates. Proposed approach: three-way merge using old vendor defaults, user-modified settings and new vendor defaults, surfacing conflicts rather than silently overwriting them.
- Treat tool updates separately from generated assets and other installations. Never replace an entire parent directory blindly, especially when it contains another tool or output folders.
- Avoid permanently retaining multiple full tool installations; lightweight version metadata and configuration snapshots are preferable. Retain temporary recovery material only as needed for safe transactions.
- Respect upstream distribution terms. Do not bundle third-party executables, game assets or generated assets in the project repository.

## 5. Execution, safety and completion

Prefer documented native CLI and preset support. Where a tool lacks a usable unattended initiation mechanism, consider Windows UI Automation InvokePattern, then narrowly targeted native Win32 controls. Avoid simulated mouse movement, screen-coordinate clicks, keyboard hijacking and image-based automation.

- Launch with explicit game mode and paths where supported.
- Bind actions to a verified executable/process identity and the expected window/control hierarchy. Never use a hardcoded session-specific window handle.
- Distinguish manager-owned processes, user-launched instances, secondary instances waiting for input and generation workers. Do not send commands to or terminate unrelated processes without explicit permission.
- Prevent conflicting jobs that share installations, configuration files, output locations or game deployment state.
- Restore a minimized window if needed and safe; verify control availability and uniqueness before dispatch. Prefer background/minimized processing once generation is underway, when supported.
- Treat successful message dispatch as distinct from a successful action. Verify the expected state transition, and do not blindly repeat an uncertain Start action.
- Monitor logs, child/worker processes, modal dialogs, exit status and output validation. Process exit or a closed options dialog alone does not establish generation success.
- Stop or request user attention for unexpected prompts, ambiguous control targets, or unsupported versions. Never silently approve destructive actions.
- Keep generator-specific completion and error interpretation in adapters/domain subsystems.

### Current feasibility evidence (as of this record)

- Discovery and small ZIP creation/replacement validated on a Windows Skyrim SE/AE installation with DynDOLOD/TexGen in a shared root and xLODGen nested beneath it.
- TexGen Alpha 211 options and native button handles discovered. The Help button responded to native BM_CLICK invocation when its options window was visible. A minimized-window test was safely rejected before invocation. This is not proof that Start, background invocation, or unattended generation works.
- DynDOLOD Alpha 211 advanced settings controls discovered; native invocation is still unvalidated.
- xLODGen settings controls and worker lifecycle detection still require live validation.
- Vortex bridge installation behavior has mock-test coverage, but live installation and deployment are not yet validated.
- Actual generation initiation, completion handling, safe replacement/recovery and full end-to-end execution remain feasibility gates.

Prefer automated tests where possible. Manual tests should answer a specific question, state the procedure and expected observations, and avoid rerunning expensive generation unnecessarily. Use the user's normal patching cycle to gather live evidence when practical.

## 6. Output management and storage

Generated LOD may occupy tens of gigabytes. The manager must not create unnecessary permanent duplicates.

- Prefer one current installed output per managed patch and separate temporary generation/staging locations.
- Validate generated output before replacing a previously working patch. Keep old output only as needed for safe replacement or opt-in backup; never remove recovery material until success is established.
- Estimate free space on each affected volume (output, temp, archive, staging/deployment), account for peak simultaneous copies, and stop safely before exhausting space.
- Package xLODGen output even though it does not automatically create an archive. Standardize validation and packaging across generators where practical. Preserve game-relative paths and verify archives before installation.
- Investigate supported direct-folder installation to avoid unnecessary archive creation for local use. Maintain conventional distributable archives when requested by curators.
- Clean only manager-owned temporary artifacts after verified success. Preserve useful logs, compact manifests, settings and fingerprints. No deletion of unrelated user files.
- Handle cancellation, crashes, partial outputs, insufficient space, failed installation/deployment, and restart/recovery explicitly.

### Output capture strategies

Design the output management boundary to allow multiple strategies, but implement native output isolation first for LOD Manager.

1. **Native output isolation (preferred):** direct each generator to its own output directory, so the generated files are separable from the base modlist.
2. **Protected write capture (future):** safely isolate affected files from their originals and capture the writes made by a patcher that cannot use a separate output directory.
3. **Manual changeset capture (future):** allow a user to define the start/end of an external patching operation and collect its changes, with review and validation.

The latter two strategies are particularly relevant for animation and body mesh generation. A curator currently using a batch script to collect files modified within a time window could instead obtain a precisely scoped, independently installable patch.

Proposed changeset behavior:

- Establish a baseline of relevant paths and file identities; track creation, modification, rename and deletion during the operation.
- Include newly created and modified generated files in their proper game-relative locations. Exclude unrelated or unchanged files unless needed for a complete reproducible patch.
- Record removals for reconciliation; a conventional mod archive cannot by itself represent arbitrary deletions from other mods.
- Use filesystem notifications and/or the NTFS change journal as candidate discovery mechanisms, backed by reconciliation and content verification. Timestamps alone are insufficient; events can be missed and are not necessarily attributable to the patcher.
- Distinguish full patch outputs from incremental changesets. When regenerating, retain required unchanged outputs or rebuild the complete package; do not replace a complete patch with only the latest changed files.

**Vortex hardlink safety:** an in-place write through a deployed hardlink can alter the underlying staging file. A post-run copy or filesystem watcher alone cannot prevent this. Any capture mode involving writes to deployed files must isolate/protect originals before the operation, account for hardlink identity and atomic replacement behavior, and support verified rollback. Do not implement unsafe write capture as a shortcut. Prefer native output paths whenever available (e.g., investigate BodySlide's output directory support).

## 7. Vortex and dependency-aware orchestration

Use supported Vortex extension mechanisms rather than directly editing its internal state or bypassing conflict resolution. Validate profile/game identity and distinguish generated mods from unrelated installations. Treat installing, enabling, conflict rules and deploying as separate steps; confirm successful deployment before running a downstream generator.

Proposed initial complete LOD pipeline:

1. Generate terrain LOD with xLODGen; validate, package/install and deploy as needed.
2. Generate TexGen textures; validate, package/install and deploy.
3. Generate DynDOLOD using the appropriate deployed inputs; validate, package/install and deploy.
4. Handle occlusion as part of DynDOLOD or a separate operation according to the user's selected mode.

Actual dependencies and prerequisite resources must be verified by the LOD subsystem. Account for existing-save update restrictions, temporary terrain-generation resources, stale outputs, and failure recovery. Do not claim the entire pipeline is safe for every existing save.

Provide independently executable stages and a dependency-aware Generate All operation. Automatic execution should not silently alter unrelated load-order decisions.

## 8. Future Skyrim Patch Manager

The future opportunity is **patch lifecycle management**, not simply a launcher for more tools. Keep the following as candidates, not current implementation requirements.

| Candidate | Possible integration direction |
| --- | --- |
| Nemesis / Pandora | Animation behavior generation, native CLI where available or narrowly scoped native controls, output isolation/capture. |
| BodySlide | Batch build via supported CLI, body/outfit presets, separate output directory and packaging. |
| EasyNPC | Preserve deliberate NPC appearance/conflict decisions; investigate its existing integration rather than automating away meaningful choices. |
| PGPatcher | CLI/autostart where supported; track output and relevant TexGen/DynDOLOD inputs such as ParallaxGen_Diff.json. |
| Grass generation (NGIO / Faster NGIO) | Investigate offline generation where available; traditional in-game generation requires process supervision and crash recovery. |
| Existing LOD subsystem | Reuse validated xLODGen, TexGen, DynDOLOD and occlusion operations without redesigning them. |

BodySlide and PGPatcher are promising first experiments after LOD Manager because of their native automation interfaces. Pandora may also be a candidate. Exact tool versions, flags, compatibility, dependencies and completion signals must be researched and tested when those integrations are undertaken.

The candidate list is not a fixed universal execution order. A future pipeline must derive its ordering from explicit dependencies and the selected modlist.

### Collection curator mode

Potential features:

- Independently generated, installable and distributable animation, BodySlide, EasyNPC, PGPatcher, grass cache, terrain LOD, TexGen, DynDOLOD and separate occlusion packages.
- A lightweight generation manifest containing tool versions, native preset fingerprints, relevant inputs/load order, dependencies and output hashes. Avoid embedding personal paths or other identifying information in public manifests.
- Compare manifests against current modlist state and identify stale outputs. Potential integration with the separate Vortex Mod Verifier project; do not assume that integration already exists.
- Conservative incremental patching: determine which stages may need regeneration when inputs change (animations, outfits, NPC records, materials, landscape, trees, grass, exterior objects). Unknown dependencies or uncertain results should invalidate a stage rather than incorrectly skip it.
- Reproducible curator workflows that save both active human time and disk space, without requiring collection users to install the manager.

## 9. Repository and maintenance

- Public GitHub repository; MIT license for project-owned work. Respect third-party licenses; do not publish third-party binaries or generated game assets here.
- Preserve prototypes and sanitized feasibility evidence; no raw logs containing personal paths, machine identifiers or private modlist information without deliberate review.
- Document version-specific compatibility, supported features, known limitations and test evidence. Clearly distinguish experimental behavior from validated behavior.
- Keep source boundaries understandable; suggested directories include Core, LOD, Adapters, Vortex, Desktop, prototypes, tests and docs. Organize actual code based on implementation needs, not empty scaffolding.
- Update this record or add dated decision records when changing fundamental decisions. Do not interpret a deferred idea as an accepted development obligation.

## 10. Revisit before expanding scope

Before starting a broader Patch Manager, review:

- Is LOD Manager reliable and useful without additional patchers?
- Have actual generation initiation, successful completion, Vortex deployment, safe output replacement, cancellation and recovery been validated?
- Are the shared services genuinely reusable without sacrificing domain-specific controls?
- Can additional patchers isolate their outputs safely, or is protected write capture necessary?
- Does the next integration save enough human effort to justify ongoing maintenance across upstream tool versions?
- Can users still abandon the manager and continue their existing workflow without breaking their game or losing their work?

If expansion is not worthwhile, keep Skyrim LOD Manager as a focused product. The broader architecture should enable the choice, not force it.
