using System.Text.Json;
using AgentDock.Core;
using Microsoft.Data.Sqlite;

namespace AgentDock.Service;

public sealed class EventStore
{
    private readonly string _connectionString;

    public EventStore(IConfiguration configuration, IHostEnvironment environment)
    {
        var dataPath = configuration["AgentDock:DataPath"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock", "agentdock.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dataPath }.ToString();
        Initialize();
    }

    public async Task SaveAsync(HubEvent hubEvent, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO events (id, type, payload, created_at)
            VALUES ($id, $type, $payload, $created_at);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$type", hubEvent.Type);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(hubEvent.Payload, hubEvent.Payload?.GetType() ?? typeof(object)));
        command.Parameters.AddWithValue("$created_at", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAgentRegistrationAsync(AgentRegistration registration, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_registrations (
                agent_id, manifest_json, callback_url, heartbeat_seconds,
                execution_timeout_seconds, last_heartbeat, is_available,
                launch_spec_json, last_mount_at)
            VALUES ($agent_id, $manifest_json, $callback_url, $heartbeat_seconds,
                $execution_timeout_seconds, $last_heartbeat, $is_available,
                $launch_spec_json, $last_mount_at)
            ON CONFLICT(agent_id) DO UPDATE SET
                manifest_json = excluded.manifest_json,
                callback_url = excluded.callback_url,
                heartbeat_seconds = excluded.heartbeat_seconds,
                execution_timeout_seconds = excluded.execution_timeout_seconds,
                last_heartbeat = excluded.last_heartbeat,
                is_available = excluded.is_available,
                launch_spec_json = excluded.launch_spec_json,
                last_mount_at = excluded.last_mount_at;
            """;
        command.Parameters.AddWithValue("$agent_id", registration.Agent.Id);
        command.Parameters.AddWithValue("$manifest_json", JsonSerializer.Serialize(registration.Agent));
        command.Parameters.AddWithValue("$callback_url", registration.CallbackUrl ?? string.Empty);
        command.Parameters.AddWithValue("$heartbeat_seconds", registration.HeartbeatSeconds);
        command.Parameters.AddWithValue("$execution_timeout_seconds", registration.ExecutionTimeoutSeconds);
        command.Parameters.AddWithValue("$last_heartbeat", registration.LastHeartbeat.ToString("O"));
        command.Parameters.AddWithValue("$is_available", registration.IsAvailable ? 1 : 0);
        command.Parameters.AddWithValue("$launch_spec_json", registration.Launch is null ? DBNull.Value : JsonSerializer.Serialize(registration.Launch));
        command.Parameters.AddWithValue("$last_mount_at", registration.LastMountAt?.ToString("O") ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentRegistration>> LoadAgentRegistrationsAsync(CancellationToken cancellationToken = default)
    {
        var registrations = new List<AgentRegistration>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT agent_id, manifest_json, callback_url, heartbeat_seconds,
                   execution_timeout_seconds, last_heartbeat, is_available,
                   launch_spec_json, last_mount_at
            FROM agent_registrations;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var agent = JsonSerializer.Deserialize<AgentInfo>(reader.GetString(1))!;
            registrations.Add(new AgentRegistration(
                agent,
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                DateTimeOffset.Parse(reader.GetString(5)),
                reader.GetInt64(6) != 0,
                reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<AgentLaunchSpec>(reader.GetString(7)),
                reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8))));
        }
        return registrations;
    }

    public async Task DeleteAgentRegistrationAsync(string agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_registrations WHERE agent_id = $agent_id;";
        command.Parameters.AddWithValue("$agent_id", agentId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Initialize()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                id TEXT PRIMARY KEY,
                type TEXT NOT NULL,
                payload TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_events_created_at ON events(created_at);
            CREATE TABLE IF NOT EXISTS agent_registrations (
                agent_id TEXT PRIMARY KEY,
                manifest_json TEXT NOT NULL,
                callback_url TEXT NOT NULL,
                heartbeat_seconds INTEGER NOT NULL,
                execution_timeout_seconds INTEGER NOT NULL,
                last_heartbeat TEXT NOT NULL,
                is_available INTEGER NOT NULL,
                launch_spec_json TEXT NULL,
                last_mount_at TEXT NULL
            );
            """;
        command.ExecuteNonQuery();
        EnsureColumn(connection, "agent_registrations", "launch_spec_json", "TEXT");
        EnsureColumn(connection, "agent_registrations", "last_mount_at", "TEXT");
    }

    private static void EnsureColumn(SqliteConnection connection, string tableName, string columnName, string columnType)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = check.ExecuteReader();
        var exists = false;
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                exists = true;
                break;
            }
        }
        reader.Close();

        if (!exists)
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnType};";
            alter.ExecuteNonQuery();
        }
    }
}
