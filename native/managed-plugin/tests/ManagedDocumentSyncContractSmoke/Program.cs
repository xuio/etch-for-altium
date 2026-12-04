using System.Security.Cryptography;
using Etch.ProviderData;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var root = Path.Combine(Path.GetTempPath(), "etch-document-sync-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var pcb = Path.Combine(root, "large.PcbDoc");
    var firstBytes = new byte[] { 1, 2, 3, 4 };
    File.WriteAllBytes(pcb, firstBytes);
    using (var locked = new FileStream(pcb, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        // The former TryClassify called Classify -> SHA256(file) and failed here.
        Check(ManagedDocumentSyncContract.TryClassify(pcb, out var kind, out var managed)
              && kind == "pcbdoc" && managed, "TryClassify opened a locked known file");
    }

    var before = ManagedDocumentSyncContract.Classify(pcb);
    var expected = Convert.ToHexString(SHA256.HashData(firstBytes)).ToLowerInvariant();
    Check(before["native_sha256"]?.GetValue<string>() == expected, "Classify did not hash file contents");
    var firstDebounce = before["debounce_key"]?.GetValue<string>();
    File.WriteAllBytes(pcb, new byte[] { 4, 3, 2, 1 });
    var after = ManagedDocumentSyncContract.Classify(pcb);
    Check(before["native_sha256"]?.GetValue<string>() != after["native_sha256"]?.GetValue<string>(),
          "content change did not update native SHA-256");
    Check(firstDebounce != after["debounce_key"]?.GetValue<string>(),
          "content change did not update debounce key");

    Check(!ManagedDocumentSyncContract.TryClassify("", out _, out _), "empty path accepted");
    Check(!ManagedDocumentSyncContract.TryClassify(Path.Combine(root, "unknown.zzz"), out _, out _),
          "unknown extension accepted");
    Check(ManagedDocumentSyncContract.TryClassify(Path.Combine(root, "missing.SchLib"), out var missingKind,
          out var missingManaged) && missingKind == "schlib" && missingManaged,
          "missing known-type path was not classified by metadata");
    Check(ManagedDocumentSyncContract.TryClassify(Path.Combine(root, "unmanaged.MbsDoc"),
          out var unmanagedKind, out var unmanaged) && unmanagedKind == "multiboard-schematic" && !unmanaged,
          "recognized unmanaged type was not preserved");
    Console.WriteLine("PASS: metadata-only TryClassify; fresh Classify hash/debounce; unsupported and unmanaged types");
}
finally
{
    Directory.Delete(root, recursive: true);
}
