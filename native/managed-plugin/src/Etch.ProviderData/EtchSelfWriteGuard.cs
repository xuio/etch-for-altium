using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Etch.ProviderData;

/// <summary>
/// Cross-assembly lease so a worker apply cannot retrigger the host save-hook.
/// The host plugin and reloadable worker are separate assemblies; this type
/// lives in the shared ProviderData assembly so both see the same statics.
/// </summary>
public static class EtchSelfWriteGuard
{
    private static readonly ConcurrentDictionary<string, SelfWrite> Writes = new(StringComparer.OrdinalIgnoreCase);
    private static int _depth;

    public static IDisposable BeginSelfSave()
    {
        Interlocked.Increment(ref _depth);
        return new Lease();
    }

    public static bool IsActive => Volatile.Read(ref _depth) > 0;

    public static void Note(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;
            var full = Path.GetFullPath(path);
            Writes[full] = new SelfWrite(HashFile(full), DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Receipts are the failure surface; the host save-hook ignores a missed note
            // only when the file hash still matches a recorded self-write.
            _ = exception;
        }
    }

    public static bool IsSelfWrite(string path)
    {
        if (IsActive)
            return true;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var full = Path.GetFullPath(path);
        if (!Writes.TryGetValue(full, out var write))
            return false;
        if ((DateTimeOffset.UtcNow - write.Utc).TotalMinutes > 2)
        {
            Writes.TryRemove(full, out _);
            return false;
        }
        try
        {
            return File.Exists(full) && string.Equals(write.Sha256, HashFile(full), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed class Lease : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref _depth);
        }
    }

    private sealed record SelfWrite(string Sha256, DateTimeOffset Utc);
}
