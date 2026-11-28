using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetScope.Maintenance;

/// <summary>
/// Append-merge backup for every applied change. Repeated runs keep the EARLIEST Old value for a
/// key, so a single Restore always returns the machine to the state before the first run.
/// <para>
/// Mutations are serialized across processes (desktop + CLI share the default path) by a named
/// mutex derived from the file path, and committed atomically (temp file + replace) so a concurrent
/// reader or a crash can never observe a half-written journal. Reads stay lock-free: an atomic
/// file is always a consistent snapshot.
/// </para>
/// </summary>
public sealed class MaintenanceJournalStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public MaintenanceJournalStore(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetScopeRepair", "maintenance", "journal.json");
        // Path-derived name: desktop and CLI lock the same journal; test temp paths stay isolated.
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Path)));
        MutexName = "NetScopeRepair.Journal." + hash[..16];
    }

    public string Path { get; }

    private string MutexName { get; }

    public MaintenanceJournalDocument? Load()
    {
        if (!File.Exists(Path)) return null;
        try
        {
            return JsonSerializer.Deserialize<MaintenanceJournalDocument>(File.ReadAllText(Path), Options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public bool HasBackup => Load() is { Entries.Count: > 0 };

    /// <summary>Merges new entries into the existing document, keeping the oldest Old per key.</summary>
    public string Save(IReadOnlyList<JournalEntry> entries)
    {
        using var gate = AcquireGate();
        var document = Load() ?? new MaintenanceJournalDocument
        {
            CreatedAt = DateTimeOffset.Now,
            Machine = Environment.MachineName,
        };

        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in document.Entries) known.Add(existing.Key);
        foreach (var entry in entries)
        {
            if (!known.Add(entry.Key)) continue;
            document.Entries.Add(entry);
        }
        document.UpdatedAt = DateTimeOffset.Now;
        document.Machine = Environment.MachineName;

        WriteAtomic(document);
        return Path;
    }

    /// <summary>Removes one entry after an auto-rollback so Restore never replays it twice.</summary>
    public void Remove(string key)
    {
        using var gate = AcquireGate();
        var document = Load();
        if (document is null) return;
        document.Entries.RemoveAll(entry => entry.Key == key);
        if (document.Entries.Count == 0) { ClearCore(); return; }
        document.UpdatedAt = DateTimeOffset.Now;
        WriteAtomic(document);
    }

    public void Clear()
    {
        using var gate = AcquireGate();
        ClearCore();
    }

    private void ClearCore()
    {
        if (File.Exists(Path)) File.Delete(Path);
    }

    private void WriteAtomic(MaintenanceJournalDocument document)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, Options));
        File.Move(temporary, Path, overwrite: true);
    }

    private JournalLock AcquireGate() => new(MutexName);

    /// <summary>
    /// Acquires the cross-process journal lock. ReleaseMutex MUST run before Dispose: mutex
    /// ownership is per-thread and closing the handle alone leaves the owning thread (often a
    /// pooled one that never exits) holding the lock forever, deadlocking the next process/thread.
    /// </summary>
    private sealed class JournalLock : IDisposable
    {
        private readonly Mutex _mutex;

        public JournalLock(string name)
        {
            _mutex = new Mutex(initiallyOwned: false, name);
            try
            {
                // No timeout: a repair that already wrote the machine MUST reach the journal. A
                // crashed holder abandons the mutex; WaitOne then throws but still grants ownership.
                _mutex.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // Ownership acquired from a dead process; the atomic file is still consistent.
            }
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
