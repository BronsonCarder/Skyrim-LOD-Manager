using LODManager.Core;
using System.Collections.Immutable;
using System.IO.Compression;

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
// Sanitized Alpha-211 fixtures derived from actual session markers, not raw personal logs.
const string dynHeader = "DynDOLOD 3.0 Alpha-211 x64 - Skyrim Special Edition (SSE) (00000000) starting session 2026-12-05 16:17:51";
const string priorHeader = "DynDOLOD 3.0 Alpha-211 x64 - Skyrim Special Edition (SSE) (00000000) starting session 2026-12-05 15:19:58";
const string texHeader = "TexGen 3.0 Alpha-211 x64 - Skyrim Special Edition (SSE) (00000000) starting session 2026-12-05 12:53:18";
const string complete = "[1:38:36] DynDOLOD plugins generated successfully";
const string occlusion = "[1:38:36] Occlusion.esp completed successfully";
const string tamriel = "[1:38:36] LODGenx64Win10.exe generated object LOD for Tamriel successfully";
const string archiveError = "[1:44:20] <Error: Unspecified error while processing Archive>";
var attempt = Guid.NewGuid();
LogEvidence Dyn(params string[] lines) => GeneratorDiagnostics.ReadSession(new[] { dynHeader }.Concat(lines), dynHeader)!;
GeneratorObservation Obs(LogEvidence? log, ModalState modal = ModalState.None, bool workers = false) =>
    new(attempt, true, true, workers, modal, null, log);
StateDecision Decide(GeneratorObservation obs, bool requireOcclusion = false, params string[] worlds) =>
    GeneratorDiagnostics.Decide(attempt, Generator.DynDOLOD, obs, dynHeader, requireOcclusion, worlds);

Test("diagnostics isolate appended sessions", () =>
{
    var e = GeneratorDiagnostics.ReadSession(new[] { priorHeader, complete, "[17:14] Error: Texconv error 80070003 temp.dds", dynHeader }, dynHeader)!;
    Check(!e.GenerationReported && e.Fatal is null);
    Check(GeneratorDiagnostics.ReadSession(new[] { dynHeader, complete, priorHeader }, dynHeader) is null);
    Check(GeneratorDiagnostics.ReadSession(new[] { dynHeader, dynHeader }, dynHeader) is null);
    Check(GeneratorDiagnostics.ReadSession(new[] { priorHeader, complete }, dynHeader) is null);
});
Test("fatal dialog overrides active worker and generation markers", () =>
{
    var d = Decide(Obs(Dyn(complete), ModalState.Fatal, true) with { ModalDetail = "Texconv error 80070003." });
    Check(d.State == ObservedState.Failed && d.Failure?.Signature == "texconv:80070003");
    Check(d.Failure?.Kind == FailureKind.Unknown && d.FailedOperation == Operation.Generate);
});
Test("post-generation archive failure retains reported completion but fails observation", () =>
{
    var e = Dyn(complete, occlusion, tamriel, "[1:43:37] User says \"Save, Zip and Exit\"", archiveError);
    Check(e.GenerationReported && e.OcclusionReported && e.NativeArchiveRequested && e.SaveRequested);
    var decision = Decide(Obs(e, ModalState.Completion), true, "Tamriel");
    Check(decision.State == ObservedState.Failed && decision.FailedOperation == Operation.Package);
    Check(e.Fatal?.Signature == "archive:unspecified" && e.Fatal?.Kind == FailureKind.Unknown);
});
Test("completion requires owned session, exact attempt, and matching log", () =>
{
    var o = Obs(Dyn(complete, occlusion, tamriel), ModalState.Completion);
    Check(Decide(o, true, "Tamriel").State == ObservedState.ReadyToSave);
    Check(Decide(o with { AttemptId = Guid.NewGuid() }).State == ObservedState.Unconfirmed);
    Check(Decide(o with { OwnedProcessVerified = false }).State == ObservedState.Unconfirmed);
    Check(Decide(o with { Log = o.Log! with { SessionHeader = priorHeader } }).State == ObservedState.Unconfirmed);
    Check(Decide(o with { WorkersAlive = true }).State == ObservedState.Attention);
    Check(Decide(o with { Log = null }).State == ObservedState.Attention);
    Check(Decide(o, true, "Blackreach").State == ObservedState.Attention);
    Check(Decide(o with { Log = Dyn(complete) }, true).State == ObservedState.Attention);
});
Test("unknown modal and exited process require reconciliation", () =>
{
    Check(Decide(Obs(Dyn(complete), ModalState.Unknown)).State == ObservedState.Attention);
    Check(Decide(Obs(Dyn(complete)) with { FrontendAlive = false }).State == ObservedState.Attention);
    Check(Decide(Obs(Dyn(complete))).State == ObservedState.Attention);
    Check(Decide(Obs(Dyn(complete, "[1:43:37] User says \"Save and Exit\""), ModalState.Completion)).State == ObservedState.Attention);
});
Test("ordinary errors do not constitute terminal failure", () =>
{
    var e = Dyn("[05:07] <Error: File not found scripts\\example.pex Example.esp>",
        "[06:00] <Error: Texture resolution 160x512 not a power of 2 Texture textures\\example.dds Used by meshes\\example.nif>");
    Check(e.Fatal is null && e.Diagnostics.Length == 2);
    Check(Decide(Obs(e)).State == ObservedState.Active);
    Check(Decide(Obs(e, ModalState.Options)).State == ObservedState.AwaitingStart);
});
Test("group repeated references by affected record and retain occurrence counts", () =>
{
    var e = Dyn("[04:23] <Error: Unresolved FormID [01000001] Error in Example.esp Shield [REFR:01000003]>",
        "[04:23] <Error: Unresolved FormID [01000002] Error in Example.esp Shield [REFR:01000003]>",
        "[04:23] <Error: Unresolved FormID [01000002] Error in Example.esp Other [REFR:01000004]>");
    Check(e.Diagnostics.Length == 2 && e.Diagnostics.Sum(g => g.Count) == 3);
    Check(e.Diagnostics.Single(g => g.Key == "example.esp:01000003").Count == 2);
});
Test("mixed warning and error for same texture retain maximum severity", () =>
{
    var e = Dyn("[06:01] <Warning: Texture resolution 160x512 not a power of 2 Texture textures\\example.dds Used by meshes\\a.nif>",
        "[06:02] <Error: Texture resolution 160x512 not a power of 2 Texture Textures\\Example.dds Used by meshes\\b.nif>");
    Check(e.Diagnostics.Length == 1 && e.Diagnostics[0].Count == 2 && e.Diagnostics[0].Severity == DiagnosticSeverity.Error);
});
Test("malformed containers group by record, not subrecord", () =>
{
    var e = Dyn("[01:39] Error: record CONT contains unexpected (or out of order) subrecord COCT",
        "[01:39] Error: record CONT contains unexpected (or out of order) subrecord CNTO",
        "[01:39] Errors were found in: VendorChestA [CONT:01000001]",
        "[02:49] Error: record CONT contains unexpected (or out of order) subrecord CNTO",
        "[02:49] Errors were found in: VendorChestB [CONT:01000002]",
        "[03:00] Error: record CONT contains unexpected (or out of order) subrecord CNTO");
    Check(e.Diagnostics.Length == 3 && e.Diagnostics.Sum(g => g.Count) == 4);
    Check(e.Diagnostics.Single(g => g.Key.StartsWith("VendorChestA")).Count == 2);
    Check(e.Diagnostics.Any(g => g.Category == "Malformed container (unattributed)"));
});
Test("TexGen completion allows exit only and cannot satisfy DynDOLOD", () =>
{
    var e = GeneratorDiagnostics.ReadSession(new[] { texHeader, "[10:05] TexGen completed successfully" }, texHeader)!;
    var o = Obs(e, ModalState.Completion);
    Check(GeneratorDiagnostics.Decide(attempt, Generator.TexGen, o, texHeader, false, Array.Empty<string>()).State == ObservedState.AwaitingExit);
    Check(Decide(o).State == ObservedState.Unconfirmed);
});

// Archive tests use only isolated, disposable fixtures; no game files or Vortex.
void WithOutput(Action<string, string> action)
{
    var folder = Path.Combine(Path.GetTempPath(), "lod-archive-test-" + Guid.NewGuid().ToString("N"));
    var source = Path.Combine(folder, "output");
    Directory.CreateDirectory(Path.Combine(source, "meshes", "lod"));
    File.WriteAllText(Path.Combine(source, "DynDOLOD.esp"), "123456789");
    File.WriteAllBytes(Path.Combine(source, "meshes", "lod", "test.bto"), new byte[] { 0, 1, 2, 3, 4 });
    try { action(source, Path.Combine(folder, "patch.zip")); }
    finally { Directory.Delete(folder, recursive: true); }
}
void MakeZip(string path, params (string Name, string Content)[] entries)
{
    using var file = File.Create(path);
    using var zip = new ZipArchive(file, ZipArchiveMode.Create);
    foreach (var item in entries)
    {
        using var target = zip.CreateEntry(item.Name).Open();
        var bytes = System.Text.Encoding.UTF8.GetBytes(item.Content);
        target.Write(bytes);
    }
}
Test("capture exact manifest with known SHA-256 and CRC32", () => WithOutput((source, _) =>
{
    var manifest = OutputArchives.Capture(source, new[] { "DynDOLOD.esp" });
    Check(manifest.Files.Length == 2 && manifest.TotalBytes == 14);
    var plugin = manifest.Files.Single(f => f.Path == "DynDOLOD.esp");
    Check(plugin.Sha256 == "15E2B0D3C33891EBB0F1EF609EC419420C20E320CE94C65FBC8C3312448EB225");
    Check(plugin.Crc32 == 0xCBF43926);
    Check(manifest.Fingerprint == OutputArchives.Capture(source).Fingerprint);
}));
Test("required output must exist and be nonempty", () => WithOutput((source, _) =>
{
    Throws<InvalidDataException>(() => OutputArchives.Capture(source, new[] { "Occlusion.esp" }));
    File.WriteAllBytes(Path.Combine(source, "Occlusion.esp"), Array.Empty<byte>());
    Throws<InvalidDataException>(() => OutputArchives.Capture(source, new[] { "Occlusion.esp" }));
}));
Test("successful package preserves original output and verifies after reopening", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    var receipt = OutputArchives.Package(source, manifest, archive);
    Check(File.Exists(archive) && receipt.ArchiveBytes == new FileInfo(archive).Length);
    Check(receipt.SourceBytes == 14 && receipt.FileCount == 2 && receipt.ManifestFingerprint == manifest.Fingerprint);
    Check(OutputArchives.Verify(archive, manifest) == receipt);
    Check(OutputArchives.Capture(source).Fingerprint == manifest.Fingerprint);
    Check(!Directory.EnumerateFiles(Path.GetDirectoryName(archive)!, "*.partial").Any());
}));
Test("package never overwrites an existing archive", () => WithOutput((source, archive) =>
{
    File.WriteAllText(archive, "previous verified archive");
    Throws<IOException>(() => OutputArchives.Package(source, OutputArchives.Capture(source), archive));
    Check(File.ReadAllText(archive) == "previous verified archive");
    Check(File.Exists(Path.Combine(source, "DynDOLOD.esp")));
}));
Test("reject destination inside source", () => WithOutput((source, _) =>
{
    var manifest = OutputArchives.Capture(source);
    string path = Path.Combine(source, "patch.zip");
    Throws<InvalidOperationException>(() => OutputArchives.Package(source, manifest, path));
    Check(!File.Exists(path));
}));
Test("changed source inventory prevents packaging", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    File.WriteAllText(Path.Combine(source, "unexpected.txt"), "extra");
    Throws<InvalidDataException>(() => OutputArchives.Package(source, manifest, archive));
    Check(!File.Exists(archive));
    Check(File.Exists(Path.Combine(source, "unexpected.txt")));
}));
Test("same-size source mutation fails after partial archive creation; retry preserves generation", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    var target = Path.Combine(source, "meshes", "lod", "test.bto");
    File.WriteAllBytes(target, new byte[] { 9, 9, 9, 9, 9 });
    Throws<InvalidDataException>(() => OutputArchives.Package(source, manifest, archive));
    Check(!File.Exists(archive));
    Check(!Directory.EnumerateFiles(Path.GetDirectoryName(archive)!, "*.partial").Any());
    Check(File.ReadAllBytes(target).SequenceEqual(new byte[] { 9, 9, 9, 9, 9 }));
    File.WriteAllBytes(target, new byte[] { 0, 1, 2, 3, 4 });
    Check(OutputArchives.Package(source, manifest, archive).FileCount == 2);
}));
Test("cancelled package preserves all source files", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    Throws<OperationCanceledException>(() => OutputArchives.Package(source, manifest, archive, cancellationToken: cts.Token));
    Check(!File.Exists(archive) && OutputArchives.Capture(source).Fingerprint == manifest.Fingerprint);
}));
Test("truncated archive is rejected without touching source", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    OutputArchives.Package(source, manifest, archive);
    using (var file = File.OpenWrite(archive)) file.SetLength(file.Length / 2);
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
    Check(OutputArchives.Capture(source).Fingerprint == manifest.Fingerprint);
}));
Test("valid ZIP with missing entry is not complete", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    MakeZip(archive, ("DynDOLOD.esp", "123456789"));
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
}));
Test("valid ZIP with extra or duplicate entries is rejected", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    MakeZip(archive, ("DynDOLOD.esp", "123456789"), ("DynDOLOD.esp", "123456789"));
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
    MakeZip(archive, ("DynDOLOD.esp", "123456789"), ("extra.txt", "extra"));
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
}));
Test("archive with correct content but corrupt central-directory CRC is rejected", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    OutputArchives.Package(source, manifest, archive, CompressionLevel.NoCompression);
    byte[] bytes = File.ReadAllBytes(archive);
    int central = -1;
    for (int i = 0; i <= bytes.Length - 46; i++)
        if (bytes[i] == 0x50 && bytes[i+1] == 0x4b && bytes[i+2] == 1 && bytes[i+3] == 2)
        { central = i; break; }
    Check(central >= 0);
    bytes[central + 16] ^= 0x01;
    File.WriteAllBytes(archive, bytes);
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
}));
Test("SHA-256 rejects changed payload even with matching manifest length and forged CRC", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    OutputArchives.Package(source, manifest, archive, CompressionLevel.NoCompression);
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
    {
        zip.GetEntry("DynDOLOD.esp")!.Delete();
        using var stream = zip.CreateEntry("DynDOLOD.esp").Open();
        stream.Write(System.Text.Encoding.UTF8.GetBytes("987654321"));
    }
    // Forge the central-directory CRC to agree with the original manifest.
    // SHA-256 must still reject the changed payload, not merely the metadata.
    byte[] bytes = File.ReadAllBytes(archive);
    byte[] name = System.Text.Encoding.ASCII.GetBytes("DynDOLOD.esp");
    int entry = -1;
    for (int i = 0; i <= bytes.Length - 46 - name.Length; i++)
        if (bytes[i] == 0x50 && bytes[i+1] == 0x4b && bytes[i+2] == 1 && bytes[i+3] == 2 &&
            bytes.AsSpan(i + 46, name.Length).SequenceEqual(name))
        { entry = i; break; }
    Check(entry >= 0);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(entry + 16, 4),
        manifest.Files.Single(f => f.Path == "DynDOLOD.esp").Crc32);
    File.WriteAllBytes(archive, bytes);
    try
    {
        OutputArchives.Verify(archive, manifest);
        throw new Exception("Expected content hash failure.");
    }
    catch (InvalidDataException ex)
    {
        Check(ex.Message.Contains("content hash", StringComparison.Ordinal));
    }
}));
Test("reject unsafe paths and file-directory conflicts before archive creation", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    var sample = manifest.Files[0];
    foreach (string bad in new[] { "../evil", "/absolute", "C:/evil", "a\\b", "a//b", "NUL.txt", "a/COM1", "a/../b", "a/space. ", "a/file:stream" })
    {
        var crafted = new OutputManifest(ImmutableArray.Create(sample with { Path = bad }));
        Throws<InvalidDataException>(() => OutputArchives.Package(source, crafted, archive));
    }
    foreach (var names in new[] { new[] { "a", "A" }, new[] { "a", "a/b" }, new[] { "A/x", "a/y" } })
    {
        var crafted = new OutputManifest(names.Select(n => sample with { Path = n }).ToImmutableArray());
        Throws<InvalidDataException>(() => OutputArchives.Package(source, crafted, archive));
    }
    Check(!File.Exists(archive));
}));
Test("archive traversal entry rejected without extracting anything", () => WithOutput((source, archive) =>
{
    var manifest = OutputArchives.Capture(source);
    MakeZip(archive, ("DynDOLOD.esp", "123456789"), ("../escape.txt", "oops"));
    Throws<InvalidDataException>(() => OutputArchives.Verify(archive, manifest));
    Check(!File.Exists(Path.Combine(Path.GetDirectoryName(archive)!, "escape.txt")));
}));
Test("ZIP64 entry-count archive verifies all 65,536 entries", () => WithOutput((_, archive) =>
{
    const int count = 65536;
    string emptyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>()));
    var files = ImmutableArray.CreateBuilder<OutputFile>(count);
    using (var output = File.Create(archive))
    using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
    {
        for (int i = 0; i < count; i++)
        {
            string name = $"meshes/lod/{i:D5}.bto";
            zip.CreateEntry(name, CompressionLevel.NoCompression);
            files.Add(new(name, 0, emptyHash, 0));
        }
    }
    var receipt = OutputArchives.Verify(archive, new OutputManifest(files.MoveToImmutable()));
    Check(receipt.FileCount == count && receipt.SourceBytes == 0);
}));

// Storage tests use synthetic volumes and recorded reference sizes, not live game data.
const long GB = 1_000_000_000L;
Test("development size baseline uses actual recorded output, not corrupt archive", () =>
{
    var samples = StorageEstimation.DevelopmentSamples;
    Check(samples.Sum(x => x.OutputBytes) == 19669873599L);
    Check(samples.Sum(x => x.ArchiveBytes!.Value) == 11147532310L);
    var e = StorageEstimation.Estimate(LodStage.DynDOLOD, "new", "zip", Array.Empty<SizeSample>());
    Check(e.OutputBytes == 15459364185L && e.ArchiveBytes == e.OutputBytes);
    Check(!e.Calibrated && e.MatchingSamples == 0);
});
Test("failed runs and mismatched profiles cannot train size model", () =>
{
    var h = new[] { new SizeSample(LodStage.DynDOLOD, "p", "zip", 100, 40, SampleOutcome.ArchiveVerified),
        new SizeSample(LodStage.DynDOLOD, "p", "zip", 9999, 9999, SampleOutcome.Failed),
        new SizeSample(LodStage.DynDOLOD, "other", "zip", 8888, 8888, SampleOutcome.ArchiveVerified) };
    var e = StorageEstimation.Estimate(LodStage.DynDOLOD, "p", "zip", h);
    Check(e.OutputBytes == 125 && e.ArchiveBytes == 50 && e.MatchingSamples == 1);
});
Test("compression estimates are method-specific and require verified archives", () =>
{
    var h = new[] { new SizeSample(LodStage.TexGen, "p", "rar", 100, 20, SampleOutcome.ArchiveVerified),
        new SizeSample(LodStage.TexGen, "p", "zip", 110, 10, SampleOutcome.OutputOnly) };
    var e = StorageEstimation.Estimate(LodStage.TexGen, "p", "zip", h);
    Check(e.OutputBytes == 138 && e.ArchiveBytes == 138);
    Check(StorageEstimation.Estimate(LodStage.TexGen, "p", "rar", h).ArchiveBytes == 25);
});
Test("decimal GB rounds upward without overflow", () =>
{
    Check(StorageEstimation.RoundUpDecimalGb(0) == 0);
    Check(StorageEstimation.RoundUpDecimalGb(GB) == 1);
    Check(StorageEstimation.RoundUpDecimalGb(GB + 1) == 2);
    Check(StorageEstimation.RoundUpDecimalGb(long.MaxValue) == 9223372037L);
});
Test("source and archive simultaneously allocated on same volume", () =>
{
    var e = StoragePlan.Evaluate(new[] { new Allocation("source", "C", 12367491348L, 0, 3),
        new Allocation("archive", "c", 8290329144L, 1, int.MaxValue) }).Single();
    Check(e.PeakAdditionalBytes == 20657820492L && e.FinalAdditionalBytes == 8290329144L);
});
Test("separate volume peaks are never combined into single-drive demand", () =>
{
    var e = StoragePlan.Evaluate(new[] { new Allocation("source", "C", 12 * GB, 0, 3),
        new Allocation("archive", "D", 8 * GB, 1, int.MaxValue) });
    Check(e.Single(x => x.VolumeId == "C").PeakAdditionalBytes == 12 * GB);
    Check(e.Single(x => x.VolumeId == "D").PeakAdditionalBytes == 8 * GB);
});
Test("verified reclaim reduces subsequent additional demand only after boundary", () =>
{
    var e = StoragePlan.Evaluate(new[] { new Allocation("old", "C", 8 * GB, 0, 2, true),
        new Allocation("new", "C", 10 * GB, 1, int.MaxValue),
        new Allocation("temp", "C", 5 * GB, 3, 4) }).Single();
    Check(e.PeakAdditionalBytes == 10 * GB && e.FinalAdditionalBytes == 2 * GB);
});
Test("same boundary counts starts before reclamation", () =>
{
    var e = StoragePlan.Evaluate(new[] { new Allocation("source", "C", 12 * GB, 0, 2),
        new Allocation("staging", "C", 12 * GB, 2, int.MaxValue) }).Single();
    Check(e.PeakAdditionalBytes == 24 * GB);
});
Test("duplicate physical allocation rejected rather than double-counting hardlinks", () =>
{
    Throws<ArgumentException>(() => StoragePlan.Evaluate(new[] { new Allocation("shared", "C", GB, 0, 2),
        new Allocation("shared", "C", GB, 1, int.MaxValue) }));
});
Test("estimation warning is separate from measured immediate write stop", () =>
{
    var now = DateTimeOffset.UtcNow;
    var reading = new VolumeReading("C", 18 * GB, now);
    var warning = StorageSafety.Assess("C", reading, 21 * GB, GB, 0, now, TimeSpan.FromSeconds(10));
    var stop = StorageSafety.Assess("C", reading, 21 * GB, GB, 18 * GB, now, TimeSpan.FromSeconds(10));
    Check(warning.Risk == VolumeRisk.EstimateExceedsFreeSpace && stop.Risk == VolumeRisk.StopBeforeWrite);
});
Test("stale, missing, future and wrong-volume samples are unknown", () =>
{
    var now = DateTimeOffset.UtcNow;
    foreach (VolumeReading? reading in new VolumeReading?[] { null, new("D", 100 * GB, now),
        new("C", 100 * GB, now.AddSeconds(-11)), new("C", 100 * GB, now.AddSeconds(1)) })
        Check(StorageSafety.Assess("C", reading, GB, GB, GB, now, TimeSpan.FromSeconds(10)).Risk == VolumeRisk.Unknown);
});
Test("external space consumption after preflight changes safety decision", () =>
{
    var now = DateTimeOffset.UtcNow;
    var first = new VolumeReading("C", 100 * GB, now);
    var second = new VolumeReading("C", 2 * GB, now.AddSeconds(5));
    Check(StorageSafety.Assess("C", first, 20 * GB, GB, GB, now, TimeSpan.FromSeconds(10)).Risk == VolumeRisk.Clear);
    Check(StorageSafety.Assess("C", second, 20 * GB, 2 * GB, GB, second.ObservedAt, TimeSpan.FromSeconds(10)).Risk == VolumeRisk.StopBeforeWrite);
    var history = StorageSafety.Observe(second, StorageSafety.Observe(first));
    Check(history.ObservedPeakFreeSpaceLoss == 98 * GB);
    history = StorageSafety.Observe(new("C", 90 * GB, now.AddSeconds(6)), history);
    Check(history.ObservedPeakFreeSpaceLoss == 98 * GB && history.LatestAvailableBytes == 90 * GB);
    Throws<InvalidOperationException>(() => StorageSafety.Observe(first, history));
});

// Native adapter tests do not launch a game or send native commands.
Test("frontend identity distinguishes xLODGen from LODGen workers", () =>
{
    Check(NativeTools.Identify("xLODGenx64.exe") == ToolKind.Xlodgen);
    Check(NativeTools.Identify("SSELODGen.exe") == ToolKind.Xlodgen);
    Check(NativeTools.Identify("LODGenx64Win10.exe") == ToolKind.LodgenWorker);
    Check(NativeTools.Identify("Texconvx64.exe") == ToolKind.TexconvWorker);
    Check(NativeTools.Identify("TexGenx64.exe") == ToolKind.TexGen);
    Check(NativeTools.Identify("DynDOLODx64.exe") == ToolKind.DynDOLOD);
    Check(NativeTools.Identify("unknown.exe") is null);
});
Test("worker launch plans are rejected before filesystem access", () =>
{
    var worker = new ToolBinary(ToolKind.LodgenWorker, "missing.exe", "", "");
    Throws<InvalidOperationException>(() => NativeTools.Plan(worker, "data", "output"));
});
Test("launch plans use argument list without shell interpretation", () =>
{
    var plan = new LaunchPlan(new(ToolKind.TexGen, "tool.exe", "3.0.0.211", "hash"),
        "data", "output", "working", ImmutableArray.Create("-sse", "-o:path with spaces"));
    var psi = NativeTools.StartInfo(plan);
    Check(!psi.UseShellExecute && psi.ArgumentList.Count == 2);
    Check(psi.ArgumentList[1] == "-o:path with spaces");
});
Test("new session log excludes previous session and incomplete line", () => WithStore(path =>
{
    File.WriteAllText(path, priorHeader + "\n" + complete + "\n");
    var baseline = NativeSessionLogs.Capture(path);
    File.AppendAllText(path, dynHeader + "\n" + complete);
    var read = NativeSessionLogs.ReadNewSession(baseline, Generator.DynDOLOD, "3.0 Alpha-211")!;
    Check(!read.Evidence.GenerationReported);
    File.AppendAllText(path, "\n");
    Check(NativeSessionLogs.ReadNewSession(baseline, Generator.DynDOLOD, "3.0 Alpha-211", read.Header)!.Evidence.GenerationReported);
}));
Test("log truncation and ambiguous appended sessions require reconciliation", () => WithStore(path =>
{
    File.WriteAllText(path, priorHeader + "\n");
    var baseline = NativeSessionLogs.Capture(path);
    File.WriteAllText(path, dynHeader + "\n");
    Throws<InvalidDataException>(() => NativeSessionLogs.ReadNewSession(baseline, Generator.DynDOLOD, "3.0 Alpha-211"));
    File.WriteAllText(path, priorHeader + "\n" + dynHeader + "\n" + priorHeader + "\n");
    Throws<InvalidDataException>(() => NativeSessionLogs.ReadNewSession(baseline, Generator.DynDOLOD, "3.0 Alpha-211"));
}));
Test("new log can be bound only to expected generator and version", () => WithStore(path =>
{
    var baseline = NativeSessionLogs.Capture(path);
    Check(NativeSessionLogs.ReadNewSession(baseline, Generator.TexGen, "3.0 Alpha-211") is null);
    File.WriteAllText(path, texHeader + "\n");
    Check(NativeSessionLogs.ReadNewSession(baseline, Generator.TexGen, "3.0 Alpha-211")!.Header == texHeader);
    Throws<InvalidDataException>(() => NativeSessionLogs.ReadNewSession(baseline, Generator.TexGen, "3.0 Alpha-222"));
    Throws<InvalidDataException>(() => NativeSessionLogs.ReadNewSession(baseline, Generator.DynDOLOD, "3.0 Alpha-211"));
}));
NativeWindow Window(int id, int parent, string cls, string title, bool enabled = true,
    bool visible = true, int pid = 100) => new(id, parent, pid, cls, title, visible, enabled);
NativeSnapshot Snapshot(params NativeWindow[] windows) => new(100, true, windows.ToImmutableArray());
var mainWindow = Window(1, 0, "TfrmMain", "Stale active generation title");
NativeAssessment Recognize(ToolKind kind, params NativeWindow[] windows) =>
    NativeControlRecognition.Assess(kind, "3.0.0.211", Snapshot(windows));
Test("TexGen options target is scoped to the exact container", () =>
{
    var a = Recognize(ToolKind.TexGen, mainWindow, Window(2, 0, "TfrmTexGen", "TexGen Options"),
        Window(3, 2, "TPanel", ""), Window(4, 3, "TButton", "Start"), Window(5, 1, "TButton", "Start"));
    Check(a.Modal == ModalState.Options && a.Candidate?.Action == NativeAction.StartTexGen && a.Candidate?.Handle == 4);
});
Test("DynDOLOD options identify OK but never a foreign button", () =>
{
    var options = Window(2, 0, "TfrmDynDOLODAdvanced", "DynDOLOD Advanced");
    var ok = Window(3, 2, "TButton", "OK");
    Check(Recognize(ToolKind.DynDOLOD, mainWindow, options, ok).Candidate?.Action == NativeAction.AcceptDynOptions);
    Check(Recognize(ToolKind.DynDOLOD, mainWindow, options, ok with { Pid = 101 }).Candidate is null);
    Check(Recognize(ToolKind.DynDOLOD, mainWindow, options, ok with { Enabled = false }).Candidate is null);
    Check(Recognize(ToolKind.DynDOLOD, mainWindow, options, ok, ok with { Handle = 4 }).Candidate is null);
});
Test("save-only candidate excludes destructive ZIP action", () =>
{
    var a = Recognize(ToolKind.DynDOLOD, mainWindow, Window(2, 1, "#32770", "DynDOLOD"),
        Window(3, 2, "Button", "Save and Exit"), Window(4, 2, "Button", "Save, Zip and Exit"),
        Window(5, 2, "Button", "Exit DynDOLOD"), Window(6, 2, "Button", "Check log"));
    Check(a.Modal == ModalState.Completion && a.Candidate?.Action == NativeAction.SaveDynAndExit && a.Candidate?.Handle == 3);
});
Test("fatal and unfamiliar dialogs never expose a dispatch candidate", () =>
{
    var dialog = Window(2, 1, "#32770", "DynDOLOD");
    var fatal = Recognize(ToolKind.DynDOLOD, mainWindow, dialog, Window(3, 2, "Button", "Exit DynDOLOD"));
    Check(fatal.Modal == ModalState.Fatal && fatal.Candidate is null);
    Check(Recognize(ToolKind.DynDOLOD, mainWindow, dialog, Window(3, 2, "Button", "Continue")).Modal == ModalState.Unknown);
});
Test("unknown versions and incomplete native snapshots fail closed", () =>
{
    var snapshot = Snapshot(mainWindow);
    Check(NativeControlRecognition.Assess(ToolKind.TexGen, "3.0.0.222", snapshot).Modal == ModalState.Unknown);
    Check(NativeControlRecognition.Assess(ToolKind.Xlodgen, "4.1.5.0", snapshot).Modal == ModalState.Unknown);
    Check(NativeControlRecognition.Assess(ToolKind.TexGen, "3.0.0.211", snapshot with { Complete = false }).Modal == ModalState.Unknown);
});

Test("adapter requires bound session and verified worker absence for save-only candidate", () =>
{
    var s = Snapshot(mainWindow, Window(2, 1, "#32770", "DynDOLOD"),
        Window(3, 2, "Button", "Save and Exit"), Window(4, 2, "Button", "Save, Zip and Exit"),
        Window(5, 2, "Button", "Exit DynDOLOD"), Window(6, 2, "Button", "Check log"));
    var lines = ImmutableArray.Create(dynHeader, complete, occlusion, tamriel);
    var read = new SessionRead(dynHeader, lines, Dyn(complete, occlusion, tamriel));
    AdapterObservation Evaluate(string? bound, WorkerEvidence workers, bool owned = true) =>
        NativeAdapterMonitor.Evaluate(attempt, ToolKind.DynDOLOD, "3.0.0.211", owned, true, s,
            read, bound, workers, true, new[] { "Tamriel" });
    Check(Evaluate(dynHeader, WorkerEvidence.VerifiedAbsent).Candidate?.Action == NativeAction.SaveDynAndExit);
    Check(Evaluate(null, WorkerEvidence.VerifiedAbsent).Candidate is null);
    Check(Evaluate(dynHeader, WorkerEvidence.Unknown).Candidate is null);
    Check(Evaluate(dynHeader, WorkerEvidence.Present).Candidate is null);
    Check(Evaluate(dynHeader, WorkerEvidence.VerifiedAbsent, false).Candidate is null);
});
Test("adapter never offers a control after fatal log or unrecognized top-level window", () =>
{
    var options = Snapshot(mainWindow, Window(2, 0, "TfrmDynDOLODAdvanced", "DynDOLOD Advanced"),
        Window(3, 2, "TButton", "OK"));
    var lines = ImmutableArray.Create(dynHeader, archiveError);
    var read = new SessionRead(dynHeader, lines, Dyn(archiveError));
    var result = NativeAdapterMonitor.Evaluate(attempt, ToolKind.DynDOLOD, "3.0.0.211", true, true,
        options, read, dynHeader, WorkerEvidence.VerifiedAbsent, false, Array.Empty<string>());
    Check(result.Decision.State == ObservedState.Failed && result.Candidate is null);
    var unfamiliar = options with { Windows = options.Windows.Add(Window(4, 0, "TUnknownPrompt", "Question")) };
    Check(NativeControlRecognition.Assess(ToolKind.DynDOLOD, "3.0.0.211", unfamiliar).Modal == ModalState.Unknown);
});

Console.WriteLine($"{passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
