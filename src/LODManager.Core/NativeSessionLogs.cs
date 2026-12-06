using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace LODManager.Core;

public sealed record LogBaseline(string Path, long Length, string Sha256);
public sealed record SessionRead(string Header, ImmutableArray<string> Lines, LogEvidence Evidence);

// Capture BEFORE launch while other generators are stopped. This deliberately
// supports append-only logs; truncation/replacement requires explicit reconciliation.
// A bounded reread verifies the old prefix on every poll instead of trusting offsets.
public static class NativeSessionLogs
{
    public const int DefaultMaxBytes = 64 * 1024 * 1024;

    public static LogBaseline Capture(string path, int maxBytes = DefaultMaxBytes)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            return new(path, 0, Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())));
        var bytes = Read(path, maxBytes);
        if (bytes.Length > 0 && bytes[^1] != (byte)'\n')
            throw new InvalidDataException("Existing log ends in a partial line; reconcile before launch.");
        return new(path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public static SessionRead? ReadNewSession(LogBaseline baseline, Generator generator, string expectedVersionLabel,
        string? alreadyBoundHeader = null, Encoding? encoding = null, int maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersionLabel);
        if (!File.Exists(baseline.Path))
        {
            if (baseline.Length != 0) throw new InvalidDataException("Prior log disappeared.");
            return null;
        }
        var bytes = Read(baseline.Path, maxBytes);
        if (baseline.Length < 0 || baseline.Length > bytes.Length ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, checked((int)baseline.Length)))),
                baseline.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Log prefix changed; refuse to adopt an ambiguous session.");
        int start = checked((int)baseline.Length);
        int lastLf = Array.LastIndexOf(bytes, (byte)'\n');
        if (lastLf < start) return null;
        // Default is deliberately byte-preserving for legacy Windows logs; markers
        // are ASCII. Caller may specify the verified encoding for display fidelity.
        var text = (encoding ?? Encoding.Latin1).GetString(bytes, start, lastLf - start + 1);
        if (start == 0)
        {
            if (text.StartsWith("\uFEFF", StringComparison.Ordinal)) text = text[1..];
            else if (text.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal)) text = text[3..];
        }
        var lines = text.Split('\n').Select(x => x.TrimEnd('\r')).ToImmutableArray();
        var headers = lines.Where(x => (x.StartsWith("DynDOLOD ", StringComparison.Ordinal) ||
            x.StartsWith("TexGen ", StringComparison.Ordinal)) &&
            x.Contains(" starting session ", StringComparison.Ordinal)).ToArray();
        if (headers.Length == 0) return null;
        if (headers.Length != 1) throw new InvalidDataException("Multiple new sessions detected.");
        string header = headers[0];
        if (!header.StartsWith(generator + " " + expectedVersionLabel + " ", StringComparison.Ordinal) ||
            (alreadyBoundHeader is not null && header != alreadyBoundHeader))
            throw new InvalidDataException("Session generator or version changed.");
        var evidence = GeneratorDiagnostics.ReadSession(lines, header)
            ?? throw new InvalidDataException("Unsupported session header or ambiguous log.");
        return new(header, lines, evidence);
    }

    private static byte[] Read(string path, int maxBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Log is a reparse point.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long size = file.Length;
        if (size > maxBytes) throw new InvalidDataException("Log exceeds observation budget; manual reconciliation required.");
        var result = new byte[checked((int)size)];
        file.ReadExactly(result);
        return result;
    }
}
