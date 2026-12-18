using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;

namespace TelegramChatGptBridge.Storage;

// One encrypted state snapshot per transaction keeps the one-chat prototype small.
// A process lock enforces single-instance operation; split into relational tables before scaling.
public sealed class BridgeStore : IDisposable
{
    private readonly object gate = new();
    private readonly string connectionString;
    private readonly IDataProtector protector;
    private readonly FileStream instanceLock;

    public BridgeStore(IOptions<BridgeOptions> options, IDataProtectionProvider protection)
    {
        var directory = Path.GetFullPath(options.Value.DataDirectory);
        Directory.CreateDirectory(directory);
        instanceLock = new FileStream(Path.Combine(directory, "bridge.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "bridge.db"), Pooling = false
        }.ToString();
        protector = protection.CreateProtector("TelegramChatGptBridge.State.v1");
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS bridge_state (id INTEGER PRIMARY KEY CHECK(id=1), payload TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public T Read<T>(Func<BridgeState, T> read) => Access(read, false);
    public T Write<T>(Func<BridgeState, T> change) => Access(change, true);

    private T Access<T>(Func<BridgeState, T> action, bool write)
    {
        lock (gate)
        {
            using var db = Open();
            using var transaction = db.BeginTransaction();
            using var select = db.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT payload FROM bridge_state WHERE id=1";
            var payload = select.ExecuteScalar() as string;
            var state = payload is null ? new BridgeState()
                : JsonSerializer.Deserialize<BridgeState>(protector.Unprotect(payload))
                    ?? throw new InvalidDataException("Invalid persisted bridge state.");
            // Version 2 adds conversation routing; old records default to the legacy message route.
            if (state.Version == 1) state.Version = 2;
            if (state.Version != 2) throw new InvalidDataException("Unsupported database version.");
            var result = action(state);
            if (write)
            {
                using var save = db.CreateCommand();
                save.Transaction = transaction;
                save.CommandText = "INSERT INTO bridge_state(id,payload) VALUES(1,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload";
                save.Parameters.AddWithValue("$payload", protector.Protect(JsonSerializer.Serialize(state)));
                save.ExecuteNonQuery();
            }
            transaction.Commit();
            return result;
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    public void Dispose() => instanceLock.Dispose();
}
