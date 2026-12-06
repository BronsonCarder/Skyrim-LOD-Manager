using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace LODManager.Core;

public enum Generator { DynDOLOD, TexGen }
public enum ModalState { None, Options, Completion, Fatal, Unknown }
public enum ObservedState { Unconfirmed, AwaitingStart, Active, ReadyToSave, AwaitingExit, Failed, Attention }
public enum DiagnosticSeverity { Warning, Error, Fatal }

public sealed record DiagnosticGroup(string Category, string Key, DiagnosticSeverity Severity,
    int Count, string Example);
public sealed record LogEvidence(string SessionHeader, Generator Generator, bool GenerationReported,
    bool OcclusionReported, ImmutableArray<string> CompletedWorldspaces,
    bool SaveRequested, bool NativeArchiveRequested, Failure? Fatal,
    ImmutableArray<DiagnosticGroup> Diagnostics);

// A snapshot must be bound by the adapter to the exact owned process and job attempt.
// The header is captured from the newly launched session, not inferred from the newest
// log on disk. Complete lines only: the file reader must hold back a partial tail.
public sealed record GeneratorObservation(Guid AttemptId, bool OwnedProcessVerified,
    bool FrontendAlive, bool WorkersAlive, ModalState Modal, string? ModalDetail,
    LogEvidence? Log);
public sealed record StateDecision(ObservedState State, string Reason, Failure? Failure = null,
    Operation? FailedOperation = null);

public static class GeneratorDiagnostics
{
    private static readonly Regex Header = new(
        @"^(DynDOLOD|TexGen)\s.+ starting session \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Prefix = new(@"^\[\d+(?::\d+){1,2}\]\s*",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex World = new(@"^LODGen\S*\.exe generated object LOD for (.+) successfully$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Texconv = new(@"^(?:Error:\s*)?Texconv error\s+(?:0x)?([0-9A-Fa-f]{8})(?:[.\s]|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Form = new(@"Unresolved FormID \[[0-9A-Fa-f]+\] Error in (.+?\.(?:esp|esm|esl))\s+.*?\[REFR:([0-9A-Fa-f]+)\]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Texture = new(@"Texture resolution \d+x\d+ not a power of 2 Texture (.+?\.dds)\s+Used by",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Missing = new(@"File not found (.+?\.(?:dds|nif|pex))(?:\s|\.|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    // Explicit session identity: duplicate headers or subsequent sessions are ambiguous.
    // Never allow an old appended success marker to satisfy a new job.
    public static LogEvidence? ReadSession(IEnumerable<string> lines, string expectedHeader)
    {
        var expected = Header.Match(expectedHeader);
        if (!expected.Success) return null;
        var generator = expected.Groups[1].Value == "DynDOLOD" ? Generator.DynDOLOD : Generator.TexGen;
        bool found = false, generated = false, occlusion = false, saving = false, zip = false;
        Failure? fatal = null;
        var worlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<(string, string), DiagnosticGroup>();
        var pendingContainerErrors = new List<string>();
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (Header.IsMatch(line))
            {
                if (found) return null; // duplicate or superseding session; do not act on stale log
                found = line == expectedHeader;
                continue;
            }
            if (!found) continue;
            string body = Prefix.Replace(line, "", 1);
            if (body == (generator == Generator.DynDOLOD ?
                "DynDOLOD plugins generated successfully" : "TexGen completed successfully"))
                generated = true;
            if (generator == Generator.DynDOLOD && body == "Occlusion.esp completed successfully")
                occlusion = true;
            var w = World.Match(body);
            if (generator == Generator.DynDOLOD && w.Success) worlds.Add(w.Groups[1].Value);
            if (body is "User says \"Save and Exit\"" or "User says \"Save, Zip and Exit\"" or "User says \"Check log\"")
                saving = true;
            if (body is "User says \"Zip and Exit\"" or "User says \"Save, Zip and Exit\"")
                zip = true;

            if (body.StartsWith("Errors were found in: ", StringComparison.Ordinal) && pendingContainerErrors.Count > 0)
            {
                foreach (var error in pendingContainerErrors)
                    Add("Malformed container", body["Errors were found in: ".Length..], DiagnosticSeverity.Error, error);
                pendingContainerErrors.Clear();
                continue;
            }
            if (body.StartsWith("Error: record CONT contains unexpected (or out of order) subrecord ", StringComparison.Ordinal))
            {
                pendingContainerErrors.Add(body);
                continue;
            }
            FlushUnattributedContainers();

            var failure = ClassifyFatal(body);
            if (failure != null)
            {
                fatal ??= failure; // first fatal retained for retry classification
                Add("Fatal", failure.Signature, DiagnosticSeverity.Fatal, body);
                continue;
            }
            var severity = body.StartsWith("<Error:", StringComparison.Ordinal) || body.StartsWith("Error:", StringComparison.Ordinal)
                ? DiagnosticSeverity.Error : body.StartsWith("<Warning:", StringComparison.Ordinal)
                ? DiagnosticSeverity.Warning : (DiagnosticSeverity?)null;
            if (severity == null) continue;
            string detail = body.StartsWith("<", StringComparison.Ordinal)
                ? body[(body.IndexOf(':') + 1)..].Trim().TrimEnd('>')
                : body["Error:".Length..].Trim();
            var f = Form.Match(detail);
            var t = Texture.Match(detail);
            var m = Missing.Match(detail);
            if (f.Success) Add("Unresolved reference", f.Groups[1].Value.ToLowerInvariant() + ":" + f.Groups[2].Value.ToLowerInvariant(), severity.Value, body);
            else if (t.Success) Add("Texture dimensions", t.Groups[1].Value.ToLowerInvariant(), severity.Value, body);
            else if (m.Success) Add("Missing asset", m.Groups[1].Value.ToLowerInvariant(), severity.Value, body);
            else Add("Other", detail, severity.Value, body);
        }
        FlushUnattributedContainers();
        return found ? new(expectedHeader, generator, generated, occlusion, worlds.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            saving, zip, fatal, groups.Values.OrderByDescending(g => g.Severity).ThenBy(g => g.Category, StringComparer.Ordinal)
                .ThenBy(g => g.Key, StringComparer.Ordinal).ToImmutableArray()) : null;

        void FlushUnattributedContainers()
        {
            foreach (var error in pendingContainerErrors)
                Add("Malformed container (unattributed)", error, DiagnosticSeverity.Error, error);
            pendingContainerErrors.Clear();
        }

        void Add(string category, string key, DiagnosticSeverity severity, string example)
        {
            if (groups.TryGetValue((category, key), out var existing))
                groups[(category, key)] = existing with { Count = checked(existing.Count + 1),
                    Severity = (int)severity > (int)existing.Severity ? severity : existing.Severity };
            else groups.Add((category, key), new(category, key, severity, 1, example));
        }
    }

    public static Failure? ClassifyFatal(string detail)
    {
        var text = detail.Trim().TrimStart('<').TrimEnd('>');
        if (text == "Error: Unspecified error while processing Archive")
            return new(FailureKind.Unknown, "archive:unspecified", detail);
        var match = Texconv.Match(text);
        if (match.Success)
            // Do not assume the file is temporary, or the environment recoverable.
            // Adapter must verify inputs and explicitly reclassify before automatic retry.
            return new(FailureKind.Unknown, "texconv:" + match.Groups[1].Value.ToUpperInvariant(), detail);
        return null;
    }

    private static Operation? FailureOperation(Failure failure) =>
        failure.Signature == "archive:unspecified" ? Operation.Package :
        failure.Signature.StartsWith("texconv:", StringComparison.Ordinal) ? Operation.Generate : null;

    // This is observation arbitration, not a success receipt. No title/progress text
    // is accepted as evidence. The caller must independently verify outputs and save.
    public static StateDecision Decide(Guid expectedAttempt, Generator expectedGenerator,
        GeneratorObservation observation, string expectedSessionHeader, bool requireOcclusion, IEnumerable<string> requiredWorldspaces)
    {
        if (expectedAttempt == Guid.Empty || observation.AttemptId != expectedAttempt || !observation.OwnedProcessVerified)
            return new(ObservedState.Unconfirmed, "Observation is not bound to the owned attempt.");
        var log = observation.Log;
        if (log != null && (log.Generator != expectedGenerator || log.SessionHeader != expectedSessionHeader))
            return new(ObservedState.Unconfirmed, "Log identity does not match the expected session.");
        if (observation.Modal == ModalState.Fatal)
        {
            var detail = string.IsNullOrWhiteSpace(observation.ModalDetail) ? "Unrecognized fatal dialog." : observation.ModalDetail;
            var observedFailure = ClassifyFatal(detail) ?? log?.Fatal ?? new(FailureKind.Unknown, "dialog:unrecognized-fatal", detail);
            return new(ObservedState.Failed, "Fatal dialog requires attention.", observedFailure, FailureOperation(observedFailure));
        }
        if (log?.Fatal is Failure failure)
            return new(ObservedState.Failed, "Fatal log evidence overrides other progress.", failure, FailureOperation(failure));
        if (observation.Modal == ModalState.Unknown)
            return new(ObservedState.Attention, "Unrecognized modal; do not dispatch commands.");
        if (!observation.FrontendAlive)
            return new(ObservedState.Attention, "Frontend exited; reconcile output and worker state.");
        if (observation.Modal == ModalState.Options)
            return log?.GenerationReported == true
                ? new(ObservedState.Attention, "Options dialog conflicts with completion evidence.")
                : new(ObservedState.AwaitingStart, "Options visible; initiation still requires explicit dispatch.");
        if (observation.Modal == ModalState.Completion)
        {
            if (log?.GenerationReported != true || observation.WorkersAlive)
                return new(ObservedState.Attention, "Completion evidence incomplete or workers still active.");
            if (requireOcclusion && !log.OcclusionReported)
                return new(ObservedState.Attention, "Expected occlusion result missing.");
            if (requiredWorldspaces.Any(w => !log.CompletedWorldspaces.Contains(w, StringComparer.OrdinalIgnoreCase)))
                return new(ObservedState.Attention, "Expected worldspace completion missing.");
            if (log.NativeArchiveRequested || log.SaveRequested)
                return new(ObservedState.Attention, "Save or packaging was already requested; reconcile rather than dispatch again.");
            return expectedGenerator == Generator.DynDOLOD
                ? new(ObservedState.ReadyToSave, "Reported generation complete; save-only action may be considered.")
                : new(ObservedState.AwaitingExit, "Reported TexGen completion; non-destructive exit may be considered.");
        }
        if (log?.GenerationReported == true)
            return new(ObservedState.Attention, "Completion reported without matching dialog; reconcile.");
        return new(ObservedState.Active, "No terminal evidence; continue observing.");
    }
}
