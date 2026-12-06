using System.Collections.Immutable;

namespace LODManager.Core;

public enum LodStage { Terrain, TexGen, DynDOLOD }
public enum VolumeRisk { Unknown, Clear, EstimateExceedsFreeSpace, StopBeforeWrite }
public enum SampleOutcome { Failed, OutputOnly, ArchiveVerified }

public sealed record SizeSample(LodStage Stage, string ProfileKey, string CompressionKey,
    long OutputBytes, long? ArchiveBytes, SampleOutcome Outcome);
public sealed record SizeEstimate(long OutputBytes, long ArchiveBytes, int MatchingSamples,
    string Basis, bool Calibrated = false);

// Estimates are planning values, not minimum physical space or guaranteed upper bounds.
// ProfileKey is an opaque local fingerprint of comparable settings, inputs and tool versions.
// Do not train on failed runs, or compare archive sizes across compression configurations.
public static class StorageEstimation
{
    public static ImmutableArray<SizeSample> DevelopmentSamples { get; } =
        ImmutableArray.Create(
            new SizeSample(LodStage.Terrain, "development-reference", "native-reference", 6750634619L, 2586160751L, SampleOutcome.OutputOnly),
            new SizeSample(LodStage.TexGen, "development-reference", "native-reference", 551747632L, 271042415L, SampleOutcome.OutputOnly),
            new SizeSample(LodStage.DynDOLOD, "development-reference", "winrar-reference", 12367491348L, 8290329144L, SampleOutcome.ArchiveVerified));

    public static SizeEstimate Estimate(LodStage stage, string profileKey, string compressionKey,
        IEnumerable<SizeSample> localHistory, decimal planningMultiplier = 1.25m)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(compressionKey);
        if (!Enum.IsDefined(stage)) throw new ArgumentOutOfRangeException(nameof(stage));
        if (planningMultiplier < 1m || planningMultiplier > 10m)
            throw new ArgumentOutOfRangeException(nameof(planningMultiplier));
        var relevant = localHistory.Where(x => x.Stage == stage && x.ProfileKey == profileKey &&
            (x.Outcome is SampleOutcome.OutputOnly or SampleOutcome.ArchiveVerified) &&
            x.OutputBytes > 0).ToArray();
        // Sparse sample: upper observed value plus explicit provisional headroom.
        // Do not claim a calibrated prediction interval from a handful of runs.
        var baseline = DevelopmentSamples.Single(x => x.Stage == stage);
        long raw = relevant.Length == 0 ? baseline.OutputBytes : relevant.Max(x => x.OutputBytes);
        long[] archives = relevant.Where(x => x.Outcome == SampleOutcome.ArchiveVerified &&
            x.CompressionKey == compressionKey && x.ArchiveBytes is > 0)
            .Select(x => x.ArchiveBytes!.Value).ToArray();
        long output = Scale(raw, planningMultiplier);
        // Unknown compression method: do not assume the observed WinRAR/native ratio.
        // Use uncompressed size plus provisional headroom until comparable data exists.
        // ZIP metadata and incompressible expansion still need file-count-aware accounting.
        long archive = archives.Length > 0 ? Scale(archives.Max(), planningMultiplier) : output;
        return new(output, archive, relevant.Length,
            relevant.Length == 0 ? "Development reference; not calibrated to this modlist" :
            archives.Length == 0 ? "Comparable local output; archive ratio unknown" :
            "Comparable local output and verified archives; provisional headroom");
    }

    private static long Scale(long bytes, decimal factor) => checked((long)decimal.Ceiling(bytes * factor));
    public static long RoundUpDecimalGb(long bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        return bytes / 1_000_000_000L + (bytes % 1_000_000_000L == 0 ? 0 : 1);
    }
}

// Explicit physical-allocation lifetimes. An artifact already on disk at the baseline
// contributes zero additional allocation until released, at which point it may reclaim
// space. Only reclaim verified manager-owned files; Recycle Bin moves do not reclaim it.
// Represent hardlinked copies with ONE allocation ID and the full shared lifetime.
// Copy deployments and archives are separate allocations. No automatic hardlink inference.
public sealed record Allocation(string Id, string VolumeId, long Bytes, int Start, int End,
    bool AlreadyAllocated = false);
public sealed record VolumeEstimate(string VolumeId, long PeakAdditionalBytes, long FinalAdditionalBytes);
public static class StoragePlan
{
    // Time is a sequence of operation boundaries. Lifetimes use operation boundaries; at a shared boundary, count starts before ends conservatively.
    // int.MaxValue means retained through end of plan.
    public static ImmutableArray<VolumeEstimate> Evaluate(IEnumerable<Allocation> allocations)
    {
        var items = allocations.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in items)
        {
            if (string.IsNullOrWhiteSpace(a.Id) || string.IsNullOrWhiteSpace(a.VolumeId) ||
                !ids.Add(a.Id) || a.Bytes < 0 || a.Start < 0 || a.End <= a.Start ||
                a.Start == int.MaxValue || (a.AlreadyAllocated && a.Start != 0))
                throw new ArgumentException("Invalid or duplicate allocation.");
        }
        var result = ImmutableArray.CreateBuilder<VolumeEstimate>();
        foreach (var volume in items.GroupBy(x => x.VolumeId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var events = new SortedDictionary<int, (long Starts, long Ends)>();
            foreach (var a in volume)
            {
                if (!a.AlreadyAllocated) Add(a.Start, a.Bytes, true);
                if (a.End != int.MaxValue) Add(a.End, a.Bytes, false);
            }
            long current = 0, peak = 0;
            foreach (var delta in events.Values)
            {
                // Conservative boundary: allocations may occur before reclamation.
                current = checked(current + delta.Starts);
                peak = Math.Max(peak, current);
                current = checked(current - delta.Ends);
            }
            result.Add(new(volume.Key, peak, current));

            void Add(int time, long bytes, bool start)
            {
                var previous = events.GetValueOrDefault(time);
                events[time] = start ? (checked(previous.Starts + bytes), previous.Ends)
                    : (previous.Starts, checked(previous.Ends + bytes));
            }
        }
        return result.ToImmutable();
    }
}

public sealed record VolumeReading(string VolumeId, long AvailableBytes, DateTimeOffset ObservedAt);
public sealed record VolumeAssessment(string VolumeId, VolumeRisk Risk, long? AvailableBytes,
    long EstimatedRemainingBytes, long ReserveBytes, string Detail);
public sealed record VolumeHistory(string VolumeId, long InitialAvailableBytes, long LowestAvailableBytes,
    long LatestAvailableBytes, DateTimeOffset LastObservedAt)
{
    // Net loss of available space, NOT attributable exclusively to LOD Manager.
    public long ObservedPeakFreeSpaceLoss => Math.Max(0, InitialAvailableBytes - LowestAvailableBytes);
}
public static class StorageSafety
{
    // Reserve and immediate write bound are policy/operation inputs, not estimates.
    // Unknown or stale readings block automatic writes until refreshed.
    public static VolumeAssessment Assess(string volumeId, VolumeReading? reading,
        long estimatedRemainingBytes, long reserveBytes, long immediateWriteBytes,
        DateTimeOffset now, TimeSpan maximumAge)
    {
        if (string.IsNullOrWhiteSpace(volumeId) || estimatedRemainingBytes < 0 || reserveBytes < 0 ||
            immediateWriteBytes < 0 || maximumAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(estimatedRemainingBytes));
        if (reading is null || !string.Equals(volumeId, reading.VolumeId, StringComparison.OrdinalIgnoreCase) ||
            reading.AvailableBytes < 0 || reading.ObservedAt > now || now - reading.ObservedAt > maximumAge)
            return new(volumeId, VolumeRisk.Unknown, null, estimatedRemainingBytes, reserveBytes,
                "Refresh available-space measurement before writing.");
        long free = reading.AvailableBytes;
        long usable = free >= reserveBytes ? free - reserveBytes : 0;
        if (free <= reserveBytes || immediateWriteBytes > usable)
            return new(volumeId, VolumeRisk.StopBeforeWrite, free, estimatedRemainingBytes, reserveBytes,
                "Insufficient measured space for reserve or immediate bounded write.");
        if (estimatedRemainingBytes > usable)
            return new(volumeId, VolumeRisk.EstimateExceedsFreeSpace, free, estimatedRemainingBytes, reserveBytes,
                "Estimated remaining allocation exceeds usable space; review or select another volume.");
        return new(volumeId, VolumeRisk.Clear, free, estimatedRemainingBytes, reserveBytes,
            "Current measured space covers the supplied estimate and reserve.");
    }

    public static VolumeHistory Observe(VolumeReading reading, VolumeHistory? previous = null)
    {
        if (string.IsNullOrWhiteSpace(reading.VolumeId) || reading.AvailableBytes < 0)
            throw new ArgumentException("Invalid volume reading.");
        if (previous is null)
            return new(reading.VolumeId, reading.AvailableBytes, reading.AvailableBytes,
                reading.AvailableBytes, reading.ObservedAt);
        if (!string.Equals(reading.VolumeId, previous.VolumeId, StringComparison.OrdinalIgnoreCase) ||
            reading.ObservedAt < previous.LastObservedAt)
            throw new InvalidOperationException("Reading belongs to a different volume or is older than last observation.");
        return previous with { LowestAvailableBytes = Math.Min(previous.LowestAvailableBytes, reading.AvailableBytes),
            LatestAvailableBytes = reading.AvailableBytes, LastObservedAt = reading.ObservedAt };
    }
}

// Local drive-root sampler. Mounted folders, network mappings, aliases and quotas need
// a stronger Windows volume resolver before production use. Never infer independent
// volume identity from a path string; caller supplies a verified physical volume mapping.
public static class DriveSpace
{
    public static VolumeReading? TryRead(string verifiedVolumeId, string driveRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedVolumeId);
        try
        {
            var drive = new DriveInfo(driveRoot);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) return null;
            return new(verifiedVolumeId, drive.AvailableFreeSpace, DateTimeOffset.UtcNow);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
