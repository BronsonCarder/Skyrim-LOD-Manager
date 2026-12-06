using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;

namespace LODManager.Core;

// Frontends and workers are intentionally distinct. No arbitrary executable names.
public enum ToolKind { Xlodgen, TexGen, DynDOLOD, LodgenWorker, TexconvWorker }
public sealed record ToolBinary(ToolKind Kind, string Path, string FileVersion, string Sha256);
public sealed record DiscoveryResult(ImmutableArray<ToolBinary> Binaries, ImmutableArray<string> Issues);
public sealed record LaunchPlan(ToolBinary Tool, string GameData, string Output,
    string WorkingDirectory, ImmutableArray<string> Arguments);

public static class NativeTools
{
    public static ToolKind? Identify(string filename) => Path.GetFileName(filename).ToLowerInvariant() switch
    {
        "xlodgenx64.exe" or "xlodgen.exe" or "sselodgenx64.exe" or "sselodgen.exe" => ToolKind.Xlodgen,
        "texgenx64.exe" or "texgen.exe" => ToolKind.TexGen,
        "dyndolodx64.exe" or "dyndolod.exe" => ToolKind.DynDOLOD,
        "lodgenx64.exe" or "lodgen.exe" or "lodgenx64win10.exe" or "lodgenx64win7.exe" => ToolKind.LodgenWorker,
        "texconvx64.exe" or "texconv.exe" => ToolKind.TexconvWorker,
        _ => null
    };

    // Search selected roots, not the entire disk. Skip symlinks and report incomplete discovery.
    public static DiscoveryResult Discover(IEnumerable<string> roots, int maxDepth = 3, int maxDirectories = 1000)
    {
        if (maxDepth < 0 || maxDepth > 8 || maxDirectories <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDepth));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ToolBinary>(StringComparer.OrdinalIgnoreCase);
        var issues = ImmutableArray.CreateBuilder<string>();
        var pending = new Queue<(string Path, int Depth)>(roots.Select(r => (Path.GetFullPath(r), 0)));
        while (pending.TryDequeue(out var item))
        {
            if (!seen.Add(item.Path)) continue;
            if (seen.Count > maxDirectories) { issues.Add("Discovery directory budget reached."); break; }
            try
            {
                CheckDirectory(item.Path);
                foreach (string file in Directory.EnumerateFiles(item.Path, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    if (Identify(file) is null) continue;
                    try { files[file] = Inspect(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    { issues.Add("Cannot inspect " + file + ": " + ex.Message); }
                }
                if (item.Depth < maxDepth)
                    foreach (string dir in Directory.EnumerateDirectories(item.Path))
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                            pending.Enqueue((dir, item.Depth + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { issues.Add("Cannot scan " + item.Path + ": " + ex.Message); }
        }
        return new(files.Values.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToImmutableArray(), issues.ToImmutable());
    }

    public static ToolBinary Inspect(string path)
    {
        path = Path.GetFullPath(path);
        var kind = Identify(path) ?? throw new InvalidDataException("Unrecognized tool filename.");
        CheckDirectory(Path.GetDirectoryName(path)!);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Tool executable is a reparse point.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
            throw new InvalidDataException("Not a Windows executable.");
        stream.Position = 0;
        return new(kind, path, FileVersionInfo.GetVersionInfo(path).FileVersion ?? "",
            Convert.ToHexString(SHA256.HashData(stream)));
    }

    // These are documented explicit CLI options. No guessed autostart/autoexit flags,
    // shell command construction or arbitrary extra arguments.
    public static LaunchPlan Plan(ToolBinary tool, string gameData, string output, string? iniDirectory = null,
        string? pluginsFile = null)
    {
        if (tool.Kind is not (ToolKind.Xlodgen or ToolKind.TexGen or ToolKind.DynDOLOD))
            throw new InvalidOperationException("Workers cannot be launched as frontends.");
        if (Inspect(tool.Path) != tool) throw new InvalidDataException("Tool identity changed since discovery.");
        gameData = CheckDirectory(gameData);
        if (!File.Exists(Path.Combine(gameData, "Skyrim.esm")))
            throw new InvalidDataException("Skyrim.esm not found in selected Data folder.");
        output = CheckDirectory(output);
        var gameRoot = Path.GetDirectoryName(gameData) ?? throw new InvalidDataException("Invalid Data path.");
        var work = CheckDirectory(Path.GetDirectoryName(tool.Path)!);
        if (Overlap(output, gameRoot) || Overlap(output, work))
            throw new InvalidDataException("Dedicated output must not overlap game or tool directories.");
        if (Directory.EnumerateFileSystemEntries(output).Any())
            throw new InvalidDataException("Output must be empty for a new generation attempt.");
        var args = ImmutableArray.CreateBuilder<string>();
        args.Add("-sse");
        args.Add("-d:" + WithSeparator(gameData));
        args.Add("-o:" + WithSeparator(output));
        if (iniDirectory is not null) args.Add("-m:" + WithSeparator(CheckDirectory(iniDirectory)));
        if (pluginsFile is not null)
        {
            pluginsFile = Path.GetFullPath(pluginsFile);
            CheckDirectory(Path.GetDirectoryName(pluginsFile)!);
            if (!File.Exists(pluginsFile) || (File.GetAttributes(pluginsFile) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid plugins.txt location.");
            args.Add("-p:" + pluginsFile);
        }
        return new(tool, gameData, output, work, args.ToImmutable());
    }

    public static ProcessStartInfo StartInfo(LaunchPlan plan)
    {
        var psi = new ProcessStartInfo(plan.Tool.Path) { WorkingDirectory = plan.WorkingDirectory, UseShellExecute = false };
        foreach (var argument in plan.Arguments) psi.ArgumentList.Add(argument);
        return psi;
    }

    private static string WithSeparator(string p) => Path.EndsInDirectorySeparator(p) ? p : p + Path.DirectorySeparatorChar;
    private static bool Within(string root, string candidate) =>
        string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase) ||
        candidate.StartsWith(WithSeparator(root), StringComparison.OrdinalIgnoreCase);
    private static bool Overlap(string first, string second) => Within(first, second) || Within(second, first);
    private static string CheckDirectory(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (DirectoryInfo? d = new(full); d != null; d = d.Parent)
        {
            if (!d.Exists) throw new DirectoryNotFoundException(d.FullName);
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Directory reparse point not supported: " + d.FullName);
        }
        return full;
    }
}

// The coordinator must hold installation/output leases and verify preflight, settings,
// storage and existing processes before dispatch. This wrapper never kills a process.
// The returned process handle is live ownership evidence, not persisted PID adoption.
public sealed class OwnedFrontend : IDisposable
{
    private readonly Process process;
    public Guid AttemptId { get; }
    public int Pid { get; }
    public DateTime StartedUtc { get; }
    public ToolBinary Tool { get; }
    private OwnedFrontend(Process process, Guid attemptId, ToolBinary tool)
    {
        this.process = process;
        AttemptId = attemptId; Tool = tool; Pid = process.Id;
        StartedUtc = process.StartTime.ToUniversalTime();
    }

    public static OwnedFrontend Launch(Guid attemptId, LaunchPlan plan, bool explicitlyAuthorized)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows generators only.");
        if (!explicitlyAuthorized || attemptId == Guid.Empty)
            throw new InvalidOperationException("Explicit launch authorization and persisted attempt required.");
        // Reconstruct the supported plan so a caller cannot inject arbitrary arguments.
        string? ini = plan.Arguments.SingleOrDefault(x => x.StartsWith("-m:", StringComparison.Ordinal))?[3..];
        string? plugins = plan.Arguments.SingleOrDefault(x => x.StartsWith("-p:", StringComparison.Ordinal))?[3..];
        var verified = NativeTools.Plan(plan.Tool, plan.GameData, plan.Output, ini, plugins);
        if (verified.WorkingDirectory != plan.WorkingDirectory || !verified.Arguments.SequenceEqual(plan.Arguments))
            throw new InvalidDataException("Launch arguments or working directory changed.");
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                // Names are only a conservative collision screen, not proof of ownership.
                if (NativeTools.Identify(p.ProcessName + ".exe") is not null)
                    throw new InvalidOperationException("A generator or worker is already running; reconcile before launch.");
            }
        }
        // Do not retry Start on exceptions: process launch may have occurred.
        var process = Process.Start(NativeTools.StartInfo(verified)) ?? throw new InvalidOperationException("Launch returned no process.");
        try { return new(process, attemptId, plan.Tool); }
        catch { process.Dispose(); throw; }
    }

    public bool VerifyAlive()
    {
        try
        {
            return !process.HasExited && process.Id == Pid &&
                process.StartTime.ToUniversalTime() == StartedUtc &&
                string.Equals(process.MainModule?.FileName, Tool.Path, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return false; }
    }

    public void Dispose() => process.Dispose();
}
