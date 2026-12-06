using LODManager.Core;

var passed = 0;
var failed = 0;
var checks = new RecoveryChecks(true, true, true);
var transient = new Failure(FailureKind.Transient, "texconv:temporary:path-not-found", "Temporary conversion failed.");
Job New(RetryPolicy? policy = null) => Job.Create("fixture-input-fingerprint",
    Job.StandardPlan("Terrain", "TexGen", "DynDOLOD"), policy);
void Check(bool condition, string message = "Assertion failed.")
{
    if (!condition) throw new Exception(message);
}
void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
void Test(string name, Action action)
{
    try { action(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; Console.Error.WriteLine("FAIL " + name + ": " + ex); }
}
Job StartNext(Job j) => j.Start(j.Next!.Key);
Job Complete(Job j) => j.Complete(j.Next!.Key, j.Next!.Attempts[^1].Id, "verified fixture receipt");
Job Fail(Job j, Failure f) => j.Fail(j.Next!.Key, j.Next!.Attempts[^1].Id, f);
Job Until(Job j, string stage, Operation operation)
{
    var key = new StepKey(stage, operation);
    while (j.Next is not null && j.Next!.Key != key) j = Complete(StartNext(j));
    Check(j.Next?.Key == key);
    return j;
}
void WithStore(Action<string> action)
{
    var folder = Path.Combine(Path.GetTempPath(), "lod-core-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try { action(Path.Combine(folder, "job.json")); }
    finally { Directory.Delete(folder, recursive: true); }
}
Test("standard plan completes in dependency order", () =>
{
    var j = New();
    Check(j.Steps.Length == 27);
    while (!j.Finished) j = Complete(StartNext(j));
    Check(j.Revision == 54 && j.Next is null);
});
Test("reject incomplete stage plans", () =>
    Throws<InvalidDataException>(() => Job.Create("x", new[] { new StepKey("LOD", Operation.Cleanup) })));
Test("cannot start generation before preflight", () =>
    Throws<InvalidOperationException>(() => New().Start(new("Terrain", Operation.Generate))));
Test("cannot bypass archive verification or deployment", () =>
{
    var j = Until(New(), "DynDOLOD", Operation.VerifyArchive);
    Throws<InvalidOperationException>(() => j.Start(new("DynDOLOD", Operation.Install)));
    Throws<InvalidOperationException>(() => j.Start(new("DynDOLOD", Operation.Cleanup)));
    j = Until(j, "DynDOLOD", Operation.Deploy);
    Throws<InvalidOperationException>(() => j.Start(new("DynDOLOD", Operation.Cleanup)));
});
Test("packaging failure preserves prior stages and generated files checkpoint", () =>
{
    var j = Until(New(), "DynDOLOD", Operation.Package);
    var before = j.Steps.TakeWhile(s => s.Status == Status.Succeeded).ToArray();
    j = Fail(StartNext(j), new(FailureKind.Unknown, "archive:unknown", "Archive failed."));
    Check(j.Next!.Key.Operation == Operation.Package);
    Check(j.Steps.Take(before.Length).SequenceEqual(before));
    j = j.RetryManually(j.Next!.Key, checks, true);
    j = Complete(j);
    Check(j.Next!.Key.Operation == Operation.VerifyArchive);
    Check(j.Steps.Take(before.Length).SequenceEqual(before));
});
Test("only one running attempt; stale receipts rejected", () =>
{
    var j = StartNext(New());
    var key = j.Next!.Key;
    var old = j.Next!.Attempts[^1].Id;
    Throws<InvalidOperationException>(() => j.Start(key));
    j = Fail(j, transient);
    j = j.RetryAutomatically(key, checks);
    Throws<InvalidOperationException>(() => j.Complete(key, old, "stale"));
    Check(Complete(j).Next!.Key.Operation == Operation.Generate);
});
Test("nontransient and disabled automatic retry are blocked", () =>
{
    foreach (var kind in new[] { FailureKind.Unknown, FailureKind.Deterministic })
    {
        var j = Fail(StartNext(New()), new(kind, "failure", "fixture"));
        Check(j.AutomaticRetryBlocker(j.Next!.Key, checks) is not null);
    }
    var disabled = Fail(StartNext(New(new(0, 0))), transient);
    Check(disabled.AutomaticRetryBlocker(disabled.Next!.Key, checks) is not null);
});
Test("retry requires all recovery checks and explicit manual consent", () =>
{
    var j = Fail(StartNext(New()), transient);
    var key = j.Next!.Key;
    foreach (var bad in new[] { new RecoveryChecks(false, true, true),
        new RecoveryChecks(true, false, true), new RecoveryChecks(true, true, false) })
    {
        Throws<InvalidOperationException>(() => j.RetryAutomatically(key, bad));
        Throws<InvalidOperationException>(() => j.RetryManually(key, bad, true));
    }
    Throws<InvalidOperationException>(() => j.RetryManually(key, checks, false));
});
Test("same operation retry budget exhausted even with different signature", () =>
{
    var j = Fail(StartNext(New()), transient);
    j = j.RetryAutomatically(j.Next!.Key, checks);
    j = Fail(j, transient with { Signature = "different" });
    Check(j.AutomaticRetryBlocker(j.Next!.Key, checks)!.Contains("Operation"));
});
Test("equivalent normalized signature stops retry across operations", () =>
{
    var j = Fail(StartNext(New(new(3, 5))), transient);
    j = Complete(j.RetryAutomatically(j.Next!.Key, checks));
    j = Fail(StartNext(j), transient with { Detail = "Different temp filename" });
    Check(j.AutomaticRetryBlocker(j.Next!.Key, checks)!.Contains("Equivalent"));
});
Test("whole job budget shared across stages", () =>
{
    var j = Fail(StartNext(New()), transient);
    j = Complete(j.RetryAutomatically(j.Next!.Key, checks));
    j = Until(j, "TexGen", Operation.Generate);
    j = Fail(StartNext(j), transient with { Signature = "second" });
    j = Complete(j.RetryAutomatically(j.Next!.Key, checks));
    j = Until(j, "DynDOLOD", Operation.Package);
    j = Fail(StartNext(j), transient with { Signature = "third" });
    Check(j.AutomaticRetries == 2);
    Check(j.AutomaticRetryBlocker(j.Next!.Key, checks)!.Contains("Job"));
});
Test("manual retry never replenishes automatic budget", () =>
{
    var j = Fail(StartNext(New()), transient);
    j = j.RetryAutomatically(j.Next!.Key, checks);
    j = Fail(j, transient);
    j = j.RetryManually(j.Next!.Key, checks, true);
    j = Fail(j, transient with { Signature = "different" });
    Check(j.AutomaticRetries == 1);
    Check(j.AutomaticRetryBlocker(j.Next!.Key, checks) is not null);
});
Test("restart retains running attempt and retry budget", () => WithStore(path =>
{
    Guid id;
    using (var store = JobStore.Open(path, New()))
    {
        store.Apply(StartNext);
        store.Apply(j => Fail(j, transient));
        var j = store.Apply(j => j.RetryAutomatically(j.Next!.Key, checks));
        id = j.Next!.Attempts[^1].Id;
    }
    using var reopened = JobStore.Open(path);
    Check(reopened.Current.AutomaticRetries == 1);
    Check(reopened.Current.Next!.Status == Status.Running);
    Check(reopened.Current.Next!.Attempts[^1].Id == id);
    Throws<InvalidOperationException>(() => reopened.Apply(StartNext));
    // External reconciliation established this uncertain attempt failed.
    reopened.Apply(j => Fail(j, transient with { Kind = FailureKind.Unknown }));
    Check(reopened.Current.AutomaticRetryBlocker(reopened.Current.Next!.Key, checks) is not null);
}));
Test("restart after failed packaging preserves successful generation", () => WithStore(path =>
{
    using (var store = JobStore.Open(path, New()))
    {
        var key = new StepKey("DynDOLOD", Operation.Package);
        while (store.Current.Next!.Key != key)
        {
            store.Apply(StartNext);
            store.Apply(Complete);
        }
        store.Apply(StartNext);
        store.Apply(j => Fail(j, new(FailureKind.Unknown, "archive", "fixture")));
    }
    using var reopened = JobStore.Open(path);
    Check(reopened.Current.Next!.Key == new StepKey("DynDOLOD", Operation.Package));
    Check(reopened.Current.Steps.Single(s => s.Key == new StepKey("DynDOLOD", Operation.Generate)).Status == Status.Succeeded);
}));
Test("second coordinator cannot acquire the same checkpoint lease", () => WithStore(path =>
{
    using var first = JobStore.Open(path, New());
    Throws<IOException>(() => { using var second = JobStore.Open(path); });
}));
Test("invalid transition does not advance persisted revision", () => WithStore(path =>
{
    using (var store = JobStore.Open(path, New()))
    {
        Throws<InvalidOperationException>(() => store.Apply(j => j));
        Check(store.Current.Revision == 0);
    }
    using var reopened = JobStore.Open(path);
    Check(reopened.Current.Revision == 0);
}));
Test("corrupt checkpoint fails closed, never resets progress", () => WithStore(path =>
{
    File.WriteAllText(path, "{ broken json");
    Throws<System.Text.Json.JsonException>(() => { using var store = JobStore.Open(path); });
    Check(File.ReadAllText(path) == "{ broken json");
    Throws<IOException>(() => { using var store = JobStore.Open(path, New()); });
}));
Test("invalid schema and empty receipt rejected", () =>
{
    var j = New() with { Schema = 99 };
    Throws<InvalidDataException>(j.Validate);
    j = StartNext(New());
    Throws<ArgumentException>(() => j.Complete(j.Next!.Key, j.Next!.Attempts[^1].Id, " "));
});
Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
