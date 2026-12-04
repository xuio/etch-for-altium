using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>Process-independent provider lock. The metadata file is durable; the OS handle is authoritative.</summary>
internal sealed class ProviderStateLock : IDisposable
{
    private readonly FileStream Stream;
    internal string Path
    {
        get;
    }
    private ProviderStateLock(string path, FileStream stream)
    {
        Path = path;
        Stream = stream;
    }

    internal static ProviderStateLock Acquire(string subject, string operation)
    {
        var path = LockPath(subject);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) { string? owner = null; try { owner = File.ReadAllText(path); } catch { } throw new ApiException(409, "PROVIDER_STATE_LOCKED", subject, new { lock_path = path, owner, error = exception.Message }); }
        var metadata = JsonSerializer.Serialize(new
        {
            schema = "org.etch.provider-lock",
            version = "1.0.0",
            subject,
            operation,
            process_id = Environment.ProcessId,
            acquired_utc = DateTimeOffset.UtcNow
        }, JsonOptions.Indented);
        stream.SetLength(0);
        var bytes = Encoding.UTF8.GetBytes(metadata);
        stream.Write(bytes);
        stream.Flush(true);
        return new ProviderStateLock(path, stream);
    }

    internal static IDisposable AcquireMany(IEnumerable<string> subjects, string operation)
    {
        var acquired = new List<ProviderStateLock>();
        try
        {
            foreach (var subject in subjects.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                acquired.Add(Acquire(subject, operation));
            return new LockSet(acquired);
        }
        catch { foreach (var item in acquired.AsEnumerable().Reverse()) item.Dispose(); throw; }
    }

    internal static object Inspect(string subject)
    {
        var path = LockPath(subject);
        if (!File.Exists(path))
            return new
            {
                subject,
                lock_path = path,
                active = false,
                metadata = (string?)null
            };
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, true);
            return new
            {
                subject,
                lock_path = path,
                active = false,
                metadata = reader.ReadToEnd()
            };
        }
        catch (IOException) { string? metadata = null; try { metadata = File.ReadAllText(path); } catch { } return new { subject, lock_path = path, active = true, metadata }; }
    }

    internal static object InspectAction(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.state.lock.inspect params", "path", "artifact_path");
        var supplied = JsonFields.String(parameters, "path");
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", "path");
        var path = ServerConfig.Load().RequireAllowedPath(supplied);
        return Inspect(path);
    }

    public void Dispose()
    {
        Stream.Dispose();
    }
    private static string LockPath(string subject)
    {
        var identity = System.IO.Path.GetFullPath(subject).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return System.IO.Path.Combine(EtchPaths.ProgramDataRoot, "provider-locks", hash + ".lock");
    }
    private sealed class LockSet(List<ProviderStateLock> values) : IDisposable
    {
        public void Dispose()
        {
            foreach (var value in values.AsEnumerable().Reverse())
                value.Dispose();
        }
    }
}
