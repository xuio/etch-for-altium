using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch;

/// <summary>
/// Live view of one config file (the plugin's server.json), re-read when its write time or length changes.
/// Fails closed: a missing file or one that fails parsing/validation is a sticky error until the file changes
/// (the previous config is never used). A READ error (sharing violation, transient access denial) is retried
/// briefly and, if it persists, reported for that call only: it is never cached, so the next call re-reads.
/// Error codes and messages carry no paths or secrets (they are served unauthenticated on /v1/health); the
/// detailed reason goes to <c>diagnostic</c>.
/// </summary>
public sealed class ConfigFileCache<T> where T : class
{
    public sealed record Snapshot(T? Config, string? ErrorCode, string? ErrorMessage, string? Fingerprint, long Generation, DateTimeOffset? AppliedUtc);

    private readonly Func<(bool Exists, DateTime WriteUtc, long Length)> _stat;
    private readonly Func<byte[]> _read;
    private readonly Func<string, T> _parse;
    private readonly Action<string>? _diagnostic;
    private readonly Action<int> _sleep;
    private readonly object _gate = new();
    private (DateTime WriteUtc, long Length)? _key;
    private string? _bytesHash;
    private Snapshot? _state;

    public ConfigFileCache(Func<(bool Exists, DateTime WriteUtc, long Length)> stat, Func<byte[]> read, Func<string, T> parse,
        Action<string>? diagnostic = null, Action<int>? sleep = null)
    {
        _stat = stat; _read = read; _parse = parse; _diagnostic = diagnostic; _sleep = sleep ?? Thread.Sleep;
    }

    public T? LastGood { get; private set; }

    public static string MessageFor(string code) => code switch
    {
        "CONFIG_MISSING" => "server.json is missing",
        "CONFIG_UNREADABLE" => "server.json could not be read",
        "CONFIG_INVALID_JSON" => "server.json is not valid JSON",
        _ => "server.json failed validation (details in the plugin diagnostics log)"
    };

    /// <summary>The config the process started with; later refreshes compare against it.</summary>
    public void Seed(T config, byte[] bytes)
    {
        lock (_gate)
        {
            var stat = _stat();
            _key = (stat.WriteUtc, stat.Length);
            _bytesHash = Hash(bytes);
            LastGood = config;
            _state = new Snapshot(config, null, null, SafeFingerprint(Decode(bytes)), (_state?.Generation ?? 0) + 1, DateTimeOffset.UtcNow);
        }
    }

    public Snapshot? Refresh()
    {
        lock (_gate)
        {
            (bool Exists, DateTime WriteUtc, long Length) stat;
            try { stat = _stat(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Transient("stat", ex); }
            if (!stat.Exists)
            {
                if (_state is null || _state.ErrorCode == "CONFIG_MISSING")
                    return _state;
                _key = (default, -1);
                _bytesHash = null;
                return _state = Failure("CONFIG_MISSING", null, "server.json is missing");
            }
            if (_key == (stat.WriteUtc, stat.Length) && _state is not null)
                return _state;
            byte[]? bytes = null;
            for (var attempt = 1; bytes is null; attempt++)
            {
                try { bytes = _read(); }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 3) { _sleep(50 * attempt); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Transient("read", ex); }
            }
            var hash = Hash(bytes);
            if (_state is { ErrorCode: null } same && hash == _bytesHash)
            {
                _key = (stat.WriteUtc, stat.Length);
                return _state;
            }
            var text = Decode(bytes);
            _key = (stat.WriteUtc, stat.Length);
            _bytesHash = hash;
            try
            {
                var config = _parse(text);
                LastGood = config;
                return _state = new Snapshot(config, null, null, SafeFingerprint(text), (_state?.Generation ?? 0) + 1, DateTimeOffset.UtcNow);
            }
            catch (JsonException ex) { return _state = Failure("CONFIG_INVALID_JSON", null, ex.Message); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return _state = Failure("CONFIG_INVALID", SafeFingerprint(text), ex.Message);
            }
        }
    }

    private Snapshot Transient(string what, Exception ex)
    {
        _diagnostic?.Invoke($"server.json {what} failed ({ex.GetType().Name}: {ex.Message}); refused for this request only, re-read next time.");
        return new Snapshot(null, "CONFIG_UNREADABLE", MessageFor("CONFIG_UNREADABLE"), null, _state?.Generation ?? 0, _state?.AppliedUtc);
    }

    private Snapshot Failure(string code, string? fingerprint, string detail)
    {
        _diagnostic?.Invoke($"{MessageFor(code)}: {detail}; authenticated requests are refused until it is fixed.");
        return new Snapshot(null, code, MessageFor(code), fingerprint, (_state?.Generation ?? 0) + 1, DateTimeOffset.UtcNow);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? SafeFingerprint(string text)
    {
        try { return Fingerprint(text); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException or ArgumentException or FormatException) { return null; }
    }

    /// <summary>
    /// Secret-free identity of a server.json: the canonical JSON hash (DesignMerkle) of the object without
    /// <c>bearerToken</c> and <c>hmacSecret</c>. `etch setup` computes the same value (etch_host_config.config_fingerprint)
    /// to confirm the plugin applied its write; a credential rotation is confirmed by the generation counter instead.
    /// </summary>
    public static string Fingerprint(string text)
    {
        var node = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("server.json must be a JSON object");
        node.Remove("bearerToken");
        node.Remove("hmacSecret");
        return DesignMerkle.QualifiedHash(node);
    }
}
