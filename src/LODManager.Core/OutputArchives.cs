using System.Buffers;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LODManager.Core;

public sealed record OutputFile(string Path, long Bytes, string Sha256, uint Crc32);
public sealed record OutputManifest(ImmutableArray<OutputFile> Files)
{
    public long TotalBytes => Files.Sum(x => x.Bytes);
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(Files.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray())));
}
public sealed record ArchiveReceipt(string ManifestFingerprint, string ArchiveSha256,
    long ArchiveBytes, long SourceBytes, int FileCount);

// Requires a dedicated, quiescent, manager-owned output directory and archive destination.
// Never extracts archives, follows reparse points intentionally, deletes source files,
// or replaces an existing archive. The coordinator owns locking and job checkpoints.
public static class OutputArchives
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static OutputManifest Capture(string sourceRoot, IEnumerable<string>? requiredFiles = null,
        CancellationToken cancellationToken = default)
    {
        string root = CheckedDirectory(sourceRoot);
        var names = Inventory(root, cancellationToken);
        var files = ImmutableArray.CreateBuilder<OutputFile>(names.Count);
        foreach (string name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = OpenSource(root, name);
            var digest = ReadDigest(stream, stream.Length, null, true, cancellationToken);
            files.Add(new(name, digest.Bytes, digest.Hash, digest.Crc));
        }
        var manifest = new OutputManifest(files.MoveToImmutable());
        ValidateManifest(manifest);
        foreach (string required in requiredFiles ?? Array.Empty<string>())
        {
            ValidateName(required);
            if (!manifest.Files.Any(f => string.Equals(f.Path, required, StringComparison.OrdinalIgnoreCase) && f.Bytes > 0))
                throw new InvalidDataException("Required nonempty output missing: " + required);
        }
        CheckInventory(root, manifest, cancellationToken);
        return manifest;
    }

    // Write privately in the destination directory, verify completely, then publish
    // using a same-volume non-overwriting rename. On failure only this attempt's
    // partial archive is eligible for removal; the source is never touched.
    public static ArchiveReceipt Package(string sourceRoot, OutputManifest manifest, string archivePath,
        CompressionLevel compression = CompressionLevel.Optimal, CancellationToken cancellationToken = default)
    {
        ValidateManifest(manifest);
        string root = CheckedDirectory(sourceRoot);
        string destination = Path.GetFullPath(archivePath);
        string directory = CheckedDirectory(Path.GetDirectoryName(destination)!);
        if (!destination.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a .zip destination.", nameof(archivePath));
        ValidateName(Path.GetFileName(destination));
        if (Within(root, destination))
            throw new InvalidOperationException("Archive destination must be outside the source tree.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Archive destination already exists; verify or choose a new path.");
        CheckInventory(root, manifest, cancellationToken);

        string temp = Path.Combine(directory, ".lod-" + Guid.NewGuid().ToString("N") + ".partial");
        bool ownsTemp = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                ownsTemp = true;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var file in manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var source = OpenSource(root, file.Path);
                        if (source.Length != file.Bytes)
                            throw new InvalidDataException("Source size changed: " + file.Path);
                        var entry = zip.CreateEntry(file.Path, compression);
                        using var target = entry.Open();
                        var digest = ReadDigest(source, file.Bytes, target, false, cancellationToken);
                        if (!HashEquals(digest.Hash, file.Sha256))
                            throw new InvalidDataException("Source content changed: " + file.Path);
                    }
                }
                output.Flush(flushToDisk: true);
            }

            var receipt = Verify(temp, manifest, cancellationToken);
            CheckInventory(root, manifest, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: false);
            ownsTemp = false;
            return receipt;
        }
        finally
        {
            // Best effort; an orphaned .partial file is not a committed archive.
            // Never mask the original failure with a secondary cleanup error.
            if (ownsTemp)
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    // Verify exact paths, entry set, uncompressed lengths, CRC metadata and
    // decompressed SHA-256. Bounded streaming: refuse data longer than manifest.
    // This also supports checking a previously published archive after restart.
    public static ArchiveReceipt Verify(string archivePath, OutputManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ValidateManifest(manifest);
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(archivePath);
        CheckedDirectory(Path.GetDirectoryName(path)!);
        RejectReparse(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = file.Length;
        var expected = manifest.Files.ToDictionary(x => x.Path, StringComparer.Ordinal);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count != expected.Count)
                throw new InvalidDataException("Archive entry count differs from manifest.");
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateName(entry.FullName);
                if (!expected.Remove(entry.FullName, out var source))
                    throw new InvalidDataException("Unexpected or duplicate archive entry: " + entry.FullName);
                // Unix symbolic link / nonregular special file, or DOS directory/reparse.
                int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if ((unixType != 0 && unixType != 0x8000) ||
                    (entry.ExternalAttributes & ((int)FileAttributes.Directory | (int)FileAttributes.ReparsePoint)) != 0 ||
                    entry.IsEncrypted)
                    throw new InvalidDataException("Unsupported archive entry type: " + entry.FullName);
                if (entry.Length != source.Bytes || entry.Crc32 != source.Crc32)
                    throw new InvalidDataException("Archive length or CRC differs: " + entry.FullName);
                using var stream = entry.Open();
                var digest = ReadDigest(stream, source.Bytes, null, false, cancellationToken);
                if (!HashEquals(digest.Hash, source.Sha256))
                    throw new InvalidDataException("Archive content hash differs: " + entry.FullName);
            }
            if (expected.Count != 0) throw new InvalidDataException("Archive is incomplete.");
        }
        file.Position = 0;
        var archiveHash = ReadDigest(file, size, null, false, cancellationToken);
        return new(manifest.Fingerprint, archiveHash.Hash, size, manifest.TotalBytes, manifest.Files.Length);
    }

    private static void ValidateManifest(OutputManifest manifest)
    {
        if (manifest.Files.IsDefaultOrEmpty) throw new InvalidDataException("Output manifest is empty.");
        var paths = new Dictionary<string, (string Exact, bool File)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.Files)
        {
            ValidateName(item.Path);
            if (item.Bytes < 0 || item.Sha256 is null || item.Sha256.Length != 64 || !item.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid manifest digest or length: " + item.Path);
            string[] parts = item.Path.Split('/');
            string prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                prefix = i == 0 ? parts[i] : prefix + "/" + parts[i];
                bool isFile = i == parts.Length - 1;
                if (paths.TryGetValue(prefix, out var existing))
                {
                    if (existing.Exact != prefix || existing.File || isFile)
                        throw new InvalidDataException("Duplicate, case collision or file/directory collision: " + prefix);
                }
                else paths.Add(prefix, (prefix, isFile));
            }
        }
        _ = manifest.TotalBytes; // checked Int64 sum, never wrap large totals
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\\'))
            throw new InvalidDataException("Invalid game-relative path: " + name);
        foreach (string part in name.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c)))
                throw new InvalidDataException("Unsafe path component: " + name);
            string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "0123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException("Reserved Windows path: " + name);
        }
    }

    private static string CheckedDirectory(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (DirectoryInfo? dir = new(full); dir is not null; dir = dir.Parent)
        {
            RejectReparse(dir.FullName);
            if (!dir.Exists) throw new DirectoryNotFoundException(dir.FullName);
        }
        return full;
    }

    private static void RejectReparse(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Reparse points are not supported: " + path);
    }

    private static bool Within(string root, string path)
    {
        string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> Inventory(string root, CancellationToken ct)
    {
        var pending = new Stack<string>();
        var result = new List<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            ct.ThrowIfCancellationRequested();
            RejectReparse(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Output contains reparse point: " + path);
                string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                ValidateName(relative);
                if ((attrs & FileAttributes.Directory) != 0) pending.Push(path);
                else result.Add(relative);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static void CheckInventory(string root, OutputManifest manifest, CancellationToken ct)
    {
        var actual = Inventory(root, ct);
        if (!actual.SequenceEqual(manifest.Files.Select(f => f.Path).OrderBy(x => x, StringComparer.Ordinal)))
            throw new InvalidDataException("Source file inventory changed; recapture and validate before packaging.");
    }

    private static FileStream OpenSource(string root, string name)
    {
        ValidateName(name);
        string path = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
        if (!Within(root, path)) throw new InvalidDataException("Source escapes output root.");
        CheckedDirectory(Path.GetDirectoryName(path)!);
        RejectReparse(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static bool HashEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private sealed record Digest(long Bytes, string Hash, uint Crc);
    private static Digest ReadDigest(Stream source, long expectedBytes, Stream? copy,
        bool computeCrc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        uint crc = uint.MaxValue;
        long count = 0;
        try
        {
            int n;
            while ((n = source.Read(buffer, 0, buffer.Length)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                if (n > expectedBytes - count) throw new InvalidDataException("Stream exceeds expected length.");
                count += n;
                hash.AppendData(buffer, 0, n);
                if (computeCrc)
                    for (int i = 0; i < n; i++) crc = CrcTable[(int)((crc ^ buffer[i]) & 255)] ^ (crc >> 8);
                copy?.Write(buffer, 0, n);
            }
            if (count != expectedBytes) throw new InvalidDataException("Stream ended before expected length.");
            ct.ThrowIfCancellationRequested();
            return new(count, Convert.ToHexString(hash.GetHashAndReset()), ~crc);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint x = (uint)i;
            for (int bit = 0; bit < 8; bit++) x = (x & 1) != 0 ? 0xEDB88320u ^ (x >> 1) : x >> 1;
            table[i] = x;
        }
        return table;
    }
}
