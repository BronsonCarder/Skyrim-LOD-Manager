using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LODManager.Core;

// Pure orchestration state: adapters supply verified observations; this does not run tools.
public enum Operation { Preflight, Generate, Save, ValidateOutput, Package, VerifyArchive, Install, Deploy, Cleanup }
public enum Status { Pending, Running, Failed, Succeeded }
public enum FailureKind { Transient, Deterministic, Unknown }
public sealed record StepKey(string Stage, Operation Operation);
public sealed record Failure(FailureKind Kind, string Signature, string Detail);
public sealed record Attempt(Guid Id, bool AutomaticRetry, string? Receipt = null, Failure? Failure = null);
public sealed record Step(StepKey Key, Status Status, ImmutableArray<Attempt> Attempts);
public sealed record RetryPolicy(int PerOperation = 1, int PerJob = 2);
public sealed record RecoveryChecks(bool WorkersStopped, bool OutputsReconciled, bool PrerequisitesValid)
{
    public bool Passed => WorkersStopped && OutputsReconciled && PrerequisitesValid;
}
public sealed record Job(int Schema, Guid Id, long Revision, string InputFingerprint,
    RetryPolicy Policy, ImmutableArray<Step> Steps)
{
    [JsonIgnore] public bool Finished => Steps.All(s => s.Status == Status.Succeeded);
    [JsonIgnore] public Step? Next => Steps.FirstOrDefault(s => s.Status != Status.Succeeded);
    [JsonIgnore] public int AutomaticRetries => Steps.Sum(s => s.Attempts.Count(a => a.AutomaticRetry));

    public static Job Create(string inputFingerprint, IEnumerable<StepKey> plan, RetryPolicy? policy = null)
    {
        var job = new Job(1, Guid.NewGuid(), 0, inputFingerprint, policy ?? new(),
            plan.Select(k => new Step(k, Status.Pending, ImmutableArray<Attempt>.Empty)).ToImmutableArray());
        job.Validate();
        return job;
    }

    // A durable running checkpoint must be committed BEFORE dispatch. On reopening,
    // Running means "possibly dispatched", never permission to dispatch again.
    public Job Start(StepKey key)
    {
        var s = RequireNext(key, Status.Pending);
        return Begin(s, false);
    }

    public Job Complete(StepKey key, Guid attemptId, string verifiedReceipt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedReceipt);
        var s = RequireRunning(key, attemptId);
        return Replace(s with { Status = Status.Succeeded,
            Attempts = s.Attempts.SetItem(s.Attempts.Length - 1, s.Attempts[^1] with { Receipt = verifiedReceipt }) });
    }

    public Job Fail(StepKey key, Guid attemptId, Failure failure)
    {
        ValidateFailure(failure);
        var s = RequireRunning(key, attemptId);
        return Replace(s with { Status = Status.Failed,
            Attempts = s.Attempts.SetItem(s.Attempts.Length - 1, s.Attempts[^1] with { Failure = failure }) });
    }

    public string? AutomaticRetryBlocker(StepKey key, RecoveryChecks checks)
    {
        var s = RequireNext(key, Status.Failed);
        var failure = s.Attempts[^1].Failure!;
        if (!checks.Passed) return "Recovery prerequisites not verified.";
        if (failure.Kind != FailureKind.Transient) return "Failure is not classified as transient.";
        if (s.Attempts.Count(a => a.AutomaticRetry) >= Policy.PerOperation)
            return "Operation retry budget exhausted.";
        if (AutomaticRetries >= Policy.PerJob) return "Job retry budget exhausted.";
        if (Steps.SelectMany(x => x.Attempts).Count(a => a.Failure?.Signature == failure.Signature) > 1)
            return "Equivalent failure already observed in this job.";
        return null;
    }

    public Job RetryAutomatically(StepKey key, RecoveryChecks checks)
    {
        var blocker = AutomaticRetryBlocker(key, checks);
        if (blocker is not null) throw new InvalidOperationException(blocker);
        return Begin(RequireNext(key, Status.Failed), true);
    }

    // Explicit user authorization does not silently replenish automatic budgets.
    public Job RetryManually(StepKey key, RecoveryChecks checks, bool userAuthorized)
    {
        if (!userAuthorized || !checks.Passed)
            throw new InvalidOperationException("Manual retry requires authorization and reconciliation.");
        return Begin(RequireNext(key, Status.Failed), false);
    }

    private Job Begin(Step s, bool automatic) => Replace(s with {
        Status = Status.Running, Attempts = s.Attempts.Add(new Attempt(Guid.NewGuid(), automatic)) });

    private Step RequireNext(StepKey key, Status status)
    {
        var s = Next;
        if (s is null || s.Key != key || s.Status != status)
            throw new InvalidOperationException("Operation is not the next eligible checkpoint.");
        return s;
    }

    private Step RequireRunning(StepKey key, Guid id)
    {
        var s = RequireNext(key, Status.Running);
        if (s.Attempts[^1].Id != id) throw new InvalidOperationException("Stale attempt receipt.");
        return s;
    }

    private Job Replace(Step s)
    {
        var index = Steps.IndexOf(Next!);
        var next = this with { Revision = checked(Revision + 1), Steps = Steps.SetItem(index, s) };
        next.Validate();
        return next;
    }

    private static void ValidateFailure(Failure failure)
    {
        if (!Enum.IsDefined(failure.Kind) || string.IsNullOrWhiteSpace(failure.Signature)
            || string.IsNullOrWhiteSpace(failure.Detail))
            throw new InvalidDataException("A classified failure requires a normalized signature and detail.");
    }

    public void Validate()
    {
        if (Schema != 1 || Id == Guid.Empty || Revision < 0 || string.IsNullOrWhiteSpace(InputFingerprint)
            || Policy is null || Policy.PerOperation < 0 || Policy.PerJob < 0 || Steps.IsDefaultOrEmpty)
            throw new InvalidDataException("Invalid job header.");
        // Each stage must contain the full ordered lifecycle, with no interleaving.
        // More specialized plans (e.g. direct folder installation) require a future explicit contract.
        var stages = new HashSet<string>(StringComparer.Ordinal);
        var operations = Enum.GetValues<Operation>();
        if (Steps.Length % operations.Length != 0) throw new InvalidDataException("Incomplete stage lifecycle.");
        for (int offset = 0; offset < Steps.Length; offset += operations.Length)
        {
            var stage = Steps[offset].Key.Stage;
            if (string.IsNullOrWhiteSpace(stage) || !stages.Add(stage))
                throw new InvalidDataException("Invalid or duplicate stage.");
            for (int i = 0; i < operations.Length; i++)
                if (Steps[offset+i].Key != new StepKey(stage, operations[i]))
                    throw new InvalidDataException("Invalid operation sequence.");
        }

        bool incomplete = false;
        long expectedRevision = 0;
        var ids = new HashSet<Guid>();
        foreach (var s in Steps)
        {
            if (!Enum.IsDefined(s.Status) || s.Attempts.IsDefault ||
                (incomplete && s.Status != Status.Pending))
                throw new InvalidDataException("Invalid checkpoint ordering.");
            if (s.Status != Status.Succeeded) incomplete = true;
            if ((s.Status == Status.Pending) != s.Attempts.IsEmpty)
                throw new InvalidDataException("Invalid attempt count.");
            for (int i = 0; i < s.Attempts.Length; i++)
            {
                var a = s.Attempts[i];
                if (a.Id == Guid.Empty || !ids.Add(a.Id) || (i == 0 && a.AutomaticRetry))
                    throw new InvalidDataException("Invalid attempt identity.");
                if (a.Failure is not null) ValidateFailure(a.Failure);
                bool hasReceipt = !string.IsNullOrWhiteSpace(a.Receipt);
                bool hasFailure = a.Failure is not null;
                if (a.Receipt is not null && !hasReceipt)
                    throw new InvalidDataException("Empty receipt.");
                var expected = i < s.Attempts.Length - 1 ? Status.Failed : s.Status;
                if ((hasReceipt, hasFailure) != (expected == Status.Succeeded, expected == Status.Failed))
                    throw new InvalidDataException("Attempt outcome does not match checkpoint.");
                expectedRevision += 1 + (hasReceipt || hasFailure ? 1 : 0);
            }
            if (s.Attempts.Count(a => a.AutomaticRetry) > Policy.PerOperation)
                throw new InvalidDataException("Invalid operation retry count.");
        }
        if (AutomaticRetries > Policy.PerJob || expectedRevision != Revision)
            throw new InvalidDataException("Invalid job revision or retry count.");
    }

    public static IEnumerable<StepKey> StandardPlan(params string[] stages) =>
        stages.SelectMany(stage => Enum.GetValues<Operation>().Select(op => new StepKey(stage, op)));
}

// Single-writer local checkpoint. The lock is held for the coordinator lifetime;
// a surviving lock FILE is harmless because ownership is an open OS file handle.
// Atomic same-directory rename and flush reduce torn writes, not all power-loss risks.
public sealed class JobStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() {
        WriteIndented = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly string path;
    private readonly FileStream lease;
    private readonly object gate = new();
    private bool disposed;
    public Job Current { get; private set; }

    private JobStore(string path, FileStream lease, Job current)
    { this.path = path; this.lease = lease; Current = current; }

    public static JobStore Open(string path, Job? initial = null)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Job current;
            if (File.Exists(path))
            {
                if (initial is not null) throw new IOException("Checkpoint already exists.");
                current = JsonSerializer.Deserialize<Job>(File.ReadAllText(path), Json)
                    ?? throw new InvalidDataException("Empty checkpoint.");
                current.Validate();
            }
            else
            {
                current = initial ?? throw new FileNotFoundException("Checkpoint not found.", path);
                current.Validate();
                if (current.Revision != 0) throw new InvalidDataException("New job must start at revision zero.");
                Write(path, current, false);
            }
            return new JobStore(path, lease, current);
        }
        catch { lease.Dispose(); throw; }
    }

    // Transition must be pure; do not start processes or modify artifacts inside it.
    public Job Apply(Func<Job, Job> transition)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var next = transition(Current);
            next.Validate();
            if (next.Id != Current.Id || next.Revision != Current.Revision + 1 ||
                next.InputFingerprint != Current.InputFingerprint || next.Policy != Current.Policy ||
                !next.Steps.Select(s => s.Key).SequenceEqual(Current.Steps.Select(s => s.Key)))
                throw new InvalidOperationException("Checkpoint identity or revision changed.");
            Write(path, next, true);
            Current = next;
            return next;
        }
    }

    private static void Write(string path, Job job, bool overwrite)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, job, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lease.Dispose();
        }
    }
}
