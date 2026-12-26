namespace Accounts.Infrastructure.Persistence;

/// <summary>
/// Wait for this process's earlier wallet operations before taking a connection. PostgreSQL still
/// serializes writers across replicas. A burst of metered requests for one shared workspace
/// should not exhaust the database pool or compete with each other for the same row lock.
/// </summary>
internal sealed class LedgerQueue : IDisposable
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int References;
    }

    private static readonly Dictionary<(string Database, string Workspace), Entry> Entries = [];
    private readonly (string Database, string Workspace) _key;
    private readonly Entry _entry;

    private LedgerQueue((string Database, string Workspace) key)
    {
        _key = key;
        lock (Entries)
        {
            if (!Entries.TryGetValue(key, out var entry)) Entries[key] = entry = new Entry();
            _entry = entry;
            _entry.References++;
        }
    }

    public static async Task<LedgerQueue> EnterAsync(string database, string workspace, CancellationToken ct)
    {
        var lease = new LedgerQueue((database, workspace));
        try
        {
            await lease._entry.Gate.WaitAsync(ct);
            return lease;
        }
        catch
        {
            lease.DropReference();
            throw;
        }
    }

    public void Dispose()
    {
        _entry.Gate.Release();
        DropReference();
    }

    private void DropReference()
    {
        lock (Entries)
        {
            if (--_entry.References != 0) return;
            Entries.Remove(_key);
            _entry.Gate.Dispose();
        }
    }
}
