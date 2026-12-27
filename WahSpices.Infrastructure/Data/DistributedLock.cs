using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace WahSpices.Infrastructure.Data;

/// <summary>
/// Cluster-wide mutex on SQL Server (sp_getapplock) so background jobs run on ONE instance at a time when the API
/// is scaled out — e.g. the daily licence-renewal email, the campaign dispatcher, shipment tracking polls.
///
///   await using var lease = await locks.TryAcquireAsync("company-alerts", ct);
///   if (lease == null) return;      // another instance is doing it right now
///
/// The lock lives on its own connection and is released on dispose (or automatically if the instance dies,
/// because SQL Server drops session locks with the connection). When the database can't be reached the call
/// returns a no-op lease so a single-instance deployment keeps working.
/// </summary>
public interface IDistributedLock
{
    Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default);
}

public sealed class SqlDistributedLock(IConfiguration config, ILogger<SqlDistributedLock> log) : IDistributedLock
{
    private readonly string? _cs = config.GetConnectionString("DefaultConnection");

    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_cs)) return NoopLease.Instance;
        var resource = "wah:" + name;
        var conn = new SqlConnection(_cs);
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "sp_getapplock";
            cmd.CommandType = System.Data.CommandType.StoredProcedure;
            cmd.Parameters.AddWithValue("@Resource", resource);
            cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
            cmd.Parameters.AddWithValue("@LockOwner", "Session");
            cmd.Parameters.AddWithValue("@LockTimeout", 0);   // never wait: someone else has it → skip this round
            var rc = cmd.Parameters.Add("@rc", System.Data.SqlDbType.Int);
            rc.Direction = System.Data.ParameterDirection.ReturnValue;
            await cmd.ExecuteNonQueryAsync(ct);
            if ((int)rc.Value >= 0) return new Lease(conn, resource);
            await conn.DisposeAsync();
            return null;
        }
        catch (OperationCanceledException) { await conn.DisposeAsync(); throw; }
        catch (Exception ex)
        {
            await conn.DisposeAsync();
            log.LogWarning(ex, "Distributed lock {Name} unavailable — running without it", name);
            return NoopLease.Instance;
        }
    }

    private sealed class Lease(SqlConnection conn, string resource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "sp_releaseapplock";
                cmd.CommandType = System.Data.CommandType.StoredProcedure;
                cmd.Parameters.AddWithValue("@Resource", resource);
                cmd.Parameters.AddWithValue("@LockOwner", "Session");
                await cmd.ExecuteNonQueryAsync();
            }
            catch { /* connection gone → SQL Server already released it */ }
            await conn.DisposeAsync();
        }
    }

    private sealed class NoopLease : IAsyncDisposable
    {
        public static readonly NoopLease Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
