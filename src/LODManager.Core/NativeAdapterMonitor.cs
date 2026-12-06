namespace LODManager.Core;

public enum WorkerEvidence { Unknown, VerifiedAbsent, Present }
public sealed record AdapterObservation(string? SessionHeader, NativeAssessment Native,
    StateDecision Decision, ControlCandidate? Candidate);

// The coordinator supplies worker evidence from a verified worker tracker, not
// a title or process-name guess. Unknown worker state cannot authorize a candidate.
// No action is dispatched here. Restart adoption and checkpoint transitions are separate.
public static class NativeAdapterMonitor
{
    public static AdapterObservation Evaluate(Guid attemptId, ToolKind kind, string version,
        bool ownedProcessVerified, bool frontendAlive, NativeSnapshot snapshot,
        SessionRead? session, string? expectedHeader, WorkerEvidence workers,
        bool requireOcclusion, IEnumerable<string> requiredWorldspaces)
    {
        var native = NativeControlRecognition.Assess(kind, version, snapshot);
        if (kind is not (ToolKind.TexGen or ToolKind.DynDOLOD))
            return new(null, native, new(ObservedState.Attention, "Manual control required for this frontend."), null);
        var generator = kind == ToolKind.TexGen ? Generator.TexGen : Generator.DynDOLOD;
        if (!ownedProcessVerified || attemptId == Guid.Empty)
            return new(null, native, new(ObservedState.Unconfirmed, "Frontend ownership not verified."), null);
        if (session is not null && (expectedHeader is null || session.Header != expectedHeader))
            return new(null, native, new(ObservedState.Unconfirmed, "Bind the new session before using its evidence."), null);
        var observation = new GeneratorObservation(attemptId, ownedProcessVerified, frontendAlive,
            workers != WorkerEvidence.VerifiedAbsent, native.Modal, native.Reason, session?.Evidence);
        var decision = GeneratorDiagnostics.Decide(attemptId, generator, observation,
            expectedHeader ?? "", requireOcclusion, requiredWorldspaces);
        if (decision.State is ObservedState.Failed or ObservedState.Attention or ObservedState.Unconfirmed)
            return new(expectedHeader, native, decision, null);
        if (native.Candidate is null)
            return new(expectedHeader, native, decision, null);
        if (session is null || workers != WorkerEvidence.VerifiedAbsent)
            return new(expectedHeader, native, new(ObservedState.Attention,
                "Session and worker absence must be verified before considering a native action."), null);

        var allowed = native.Candidate.Action switch
        {
            NativeAction.StartTexGen or NativeAction.AcceptDynOptions => decision.State == ObservedState.AwaitingStart,
            NativeAction.SaveDynAndExit => decision.State == ObservedState.ReadyToSave,
            _ => false
        };
        return new(expectedHeader, native, decision, allowed ? native.Candidate : null);
    }

    // Read live frontend state using the captured owner, version-specific rules
    // and verified append-only log baseline. The caller must persist/bind the
    // newly observed header and re-observe before considering a candidate.
    public static AdapterObservation Poll(OwnedFrontend owner, LogBaseline baseline,
        string expectedVersionLabel, string? boundHeader, WorkerEvidence workers,
        bool requireOcclusion, IEnumerable<string> requiredWorldspaces)
    {
        if (owner.Tool.Kind is not (ToolKind.TexGen or ToolKind.DynDOLOD))
            return Evaluate(owner.AttemptId, owner.Tool.Kind, owner.Tool.FileVersion,
                owner.VerifyAlive(), owner.VerifyAlive(), new(owner.Pid, false, []),
                null, boundHeader, workers, requireOcclusion, requiredWorldspaces);
        var session = NativeSessionLogs.ReadNewSession(baseline,
            owner.Tool.Kind == ToolKind.TexGen ? Generator.TexGen : Generator.DynDOLOD,
            expectedVersionLabel, boundHeader);
        var snapshot = NativeWindowProbe.Capture(owner);
        bool alive = owner.VerifyAlive();
        var observation = Evaluate(owner.AttemptId, owner.Tool.Kind, owner.Tool.FileVersion,
            alive, alive, snapshot, session, boundHeader, workers, requireOcclusion, requiredWorldspaces);
        // Expose newly observed header for coordinator reconciliation; do not bind
        // it silently or emit a control candidate before persistence.
        return observation with { SessionHeader = session?.Header ?? boundHeader };
    }
}
