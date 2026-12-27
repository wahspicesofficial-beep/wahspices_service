using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace WahSpices.Infrastructure.Data;

/// <summary>
/// Short-lived security / throttling state shared by every API instance (login lockouts for unknown e-mails,
/// OTP resend cooldowns, single-use login-step tokens, proof-of-work replay, failed-lookup counters).
///
/// Keeping it here instead of process memory is what makes the API stateless: any instance behind a load
/// balancer sees the same counters, and a restart / redeploy doesn't reset lockouts.
///
/// Backend: SQL Server table <c>SharedState</c> (created at startup / by AddScaleOut.sql). If the table is missing
/// or the database is unreachable it falls back to process memory (single-instance behaviour) and re-checks
/// every few minutes, so a DB hiccup never blocks sign-in.
/// </summary>
public interface ISharedState
{
    T? Get<T>(string key);
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);
    void Set<T>(string key, T value, TimeSpan ttl);
    Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default);
    /// <summary>Atomically creates the key. False when it already exists (use for single-use tokens).</summary>
    Task<bool> TryAddAsync(string key, TimeSpan ttl, CancellationToken ct = default);
    /// <summary>Atomically increments a counter (created at 1 with the given ttl) and returns the new value.</summary>
    Task<long> IncrementAsync(string key, TimeSpan ttl, CancellationToken ct = default);
    Task RemoveAsync(string key, CancellationToken ct = default);
}

public sealed class SharedState : ISharedState
{
    public const string CreateTableSql = @"
IF OBJECT_ID(N'dbo.SharedState', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SharedState (
        [Key]      NVARCHAR(200) NOT NULL CONSTRAINT PK_SharedState PRIMARY KEY,
        [Value]    NVARCHAR(MAX) NULL,
        ExpiresAt  DATETIME2     NOT NULL
    );
    CREATE INDEX IX_SharedState_ExpiresAt ON dbo.SharedState (ExpiresAt);
END";

    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };   // value tuples serialize their fields
    private readonly string? _cs;
    private readonly IMemoryCache _memory;
    private readonly ILogger<SharedState> _log;
    private readonly ConcurrentDictionary<string, object> _memLocks = new();
    private volatile bool _sqlOk;
    private DateTime _nextProbe = DateTime.MinValue;
    private DateTime _nextPurge = DateTime.MinValue;

    public SharedState(IConfiguration config, IMemoryCache memory, ILogger<SharedState> log)
    {
        _cs = config.GetConnectionString("DefaultConnection");
        _memory = memory;
        _log = log;
        if (!config.GetValue("Scale:SharedState:UseDatabase", true)) _cs = null;
    }

    /// <summary>"sql" or "memory" — shown on the health endpoint.</summary>
    public string Backend => UseSql() ? "sql" : "memory";

    // ── public API ─────────────────────────────────────────────────────────

    public T? Get<T>(string key) => UseSql() ? Try(() => SqlGet<T>(key), () => MemGet<T>(key)) : MemGet<T>(key);

    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default) =>
        UseSql() ? await TryAsync(() => SqlGetAsync<T>(key, ct), () => MemGet<T>(key)) : MemGet<T>(key);

    public void Set<T>(string key, T value, TimeSpan ttl)
    {
        if (UseSql() && Try(() => { SqlUpsert(key, Serialize(value), ttl); return true; }, () => false)) return;
        _memory.Set(key, value, ttl);
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken ct = default)
    {
        if (UseSql() && await TryAsync(async () => { await SqlUpsertAsync(key, Serialize(value), ttl, ct); return true; }, () => false)) return;
        _memory.Set(key, value, ttl);
    }

    public async Task<bool> TryAddAsync(string key, TimeSpan ttl, CancellationToken ct = default)
    {
        if (UseSql())
        {
            var r = await TryAsync<bool?>(async () => await SqlTryAddAsync(key, ttl, ct), () => null);
            if (r.HasValue) return r.Value;
        }
        lock (_memLocks.GetOrAdd(key, _ => new object()))
        {
            if (_memory.TryGetValue(key, out _)) return false;
            _memory.Set(key, true, ttl);
            return true;
        }
    }

    public async Task<long> IncrementAsync(string key, TimeSpan ttl, CancellationToken ct = default)
    {
        if (UseSql())
        {
            var r = await TryAsync<long?>(async () => await SqlIncrementAsync(key, ttl, ct), () => null);
            if (r.HasValue) return r.Value;
        }
        lock (_memLocks.GetOrAdd(key, _ => new object()))
        {
            var n = (_memory.TryGetValue(key, out long v) ? v : 0) + 1;
            _memory.Set(key, n, ttl);
            return n;
        }
    }

    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        _memory.Remove(key);
        if (!UseSql()) return;
        await TryAsync(async () =>
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd(c, "DELETE FROM dbo.SharedState WHERE [Key] = @k", key);
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }, () => false);
    }

    // ── SQL backend (all values parameterised) ──────────────────────────────

    private T? SqlGet<T>(string key)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT [Value] FROM dbo.SharedState WHERE [Key] = @k AND ExpiresAt > SYSUTCDATETIME()", key);
        return Deserialize<T>(cmd.ExecuteScalar() as string);
    }

    private async Task<T?> SqlGetAsync<T>(string key, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = Cmd(c, "SELECT [Value] FROM dbo.SharedState WHERE [Key] = @k AND ExpiresAt > SYSUTCDATETIME()", key);
        return Deserialize<T>(await cmd.ExecuteScalarAsync(ct) as string);
    }

    private const string UpsertSql = @"
UPDATE dbo.SharedState WITH (UPDLOCK, SERIALIZABLE) SET [Value] = @v, ExpiresAt = DATEADD(SECOND, @ttl, SYSUTCDATETIME()) WHERE [Key] = @k;
IF @@ROWCOUNT = 0 INSERT dbo.SharedState ([Key], [Value], ExpiresAt) VALUES (@k, @v, DATEADD(SECOND, @ttl, SYSUTCDATETIME()));";

    private void SqlUpsert(string key, string value, TimeSpan ttl)
    {
        using var c = Open();
        using var cmd = Cmd(c, UpsertSql, key, value, ttl);
        cmd.ExecuteNonQuery();
        MaybePurge(c);
    }

    private async Task SqlUpsertAsync(string key, string value, TimeSpan ttl, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = Cmd(c, UpsertSql, key, value, ttl);
        await cmd.ExecuteNonQueryAsync(ct);
        MaybePurge(c);
    }

    private async Task<bool> SqlTryAddAsync(string key, TimeSpan ttl, CancellationToken ct)
    {
        // Expired row → reuse; live row → already taken. Serializable range lock makes this atomic across instances.
        const string sql = @"
SET XACT_ABORT ON; BEGIN TRAN;
DELETE FROM dbo.SharedState WITH (UPDLOCK, SERIALIZABLE) WHERE [Key] = @k AND ExpiresAt <= SYSUTCDATETIME();
IF EXISTS (SELECT 1 FROM dbo.SharedState WITH (UPDLOCK, SERIALIZABLE) WHERE [Key] = @k) SELECT 0;
ELSE BEGIN INSERT dbo.SharedState ([Key], [Value], ExpiresAt) VALUES (@k, N'true', DATEADD(SECOND, @ttl, SYSUTCDATETIME())); SELECT 1; END
COMMIT;";
        await using var c = await OpenAsync(ct);
        await using var cmd = Cmd(c, sql, key, null, ttl);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private async Task<long> SqlIncrementAsync(string key, TimeSpan ttl, CancellationToken ct)
    {
        const string sql = @"
SET XACT_ABORT ON; BEGIN TRAN;
DECLARE @n BIGINT;
SELECT @n = TRY_CAST([Value] AS BIGINT) FROM dbo.SharedState WITH (UPDLOCK, SERIALIZABLE) WHERE [Key] = @k AND ExpiresAt > SYSUTCDATETIME();
IF @n IS NULL
BEGIN
    DELETE FROM dbo.SharedState WHERE [Key] = @k;
    SET @n = 1;
    INSERT dbo.SharedState ([Key], [Value], ExpiresAt) VALUES (@k, N'1', DATEADD(SECOND, @ttl, SYSUTCDATETIME()));
END
ELSE
BEGIN
    SET @n = @n + 1;
    UPDATE dbo.SharedState SET [Value] = CAST(@n AS NVARCHAR(30)) WHERE [Key] = @k;   -- window keeps its original expiry
END
COMMIT;
SELECT @n;";
        await using var c = await OpenAsync(ct);
        await using var cmd = Cmd(c, sql, key, null, ttl);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private void MaybePurge(SqlConnection c)
    {
        if (DateTime.UtcNow < _nextPurge) return;
        _nextPurge = DateTime.UtcNow.AddMinutes(10);
        try
        {
            using var cmd = Cmd(c, "DELETE TOP (5000) FROM dbo.SharedState WHERE ExpiresAt < SYSUTCDATETIME()", "");
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { _log.LogDebug(ex, "SharedState purge skipped"); }
    }

    // ── plumbing ────────────────────────────────────────────────────────────

    private bool UseSql()
    {
        if (_cs == null) return false;
        if (_sqlOk || DateTime.UtcNow < _nextProbe) return _sqlOk;
        _nextProbe = DateTime.UtcNow.AddMinutes(5);
        try
        {
            using var c = Open();
            using var cmd = Cmd(c, "SELECT CASE WHEN OBJECT_ID(N'dbo.SharedState', N'U') IS NULL THEN 0 ELSE 1 END", "");
            _sqlOk = Convert.ToInt32(cmd.ExecuteScalar()) == 1;
            if (!_sqlOk) _log.LogWarning("SharedState table missing — using process memory (run AddScaleOut.sql to share state across instances)");
        }
        catch (Exception ex)
        {
            _sqlOk = false;
            _log.LogWarning(ex, "SharedState database unavailable — using process memory for now");
        }
        return _sqlOk;
    }

    private T Try<T>(Func<T> sql, Func<T> fallback)
    {
        try { return sql(); }
        catch (Exception ex) { Degrade(ex); return fallback(); }
    }

    private async Task<T> TryAsync<T>(Func<Task<T>> sql, Func<T> fallback)
    {
        try { return await sql(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Degrade(ex); return fallback(); }
    }

    private void Degrade(Exception ex)
    {
        _sqlOk = false;
        _nextProbe = DateTime.UtcNow.AddMinutes(1);
        _log.LogWarning(ex, "SharedState SQL call failed — falling back to memory");
    }

    private T? MemGet<T>(string key) => _memory.TryGetValue(key, out T? v) ? v : default;

    private SqlConnection Open() { var c = new SqlConnection(_cs); c.Open(); return c; }
    private async Task<SqlConnection> OpenAsync(CancellationToken ct) { var c = new SqlConnection(_cs); await c.OpenAsync(ct); return c; }

    private static SqlCommand Cmd(SqlConnection c, string sql, string key, string? value = null, TimeSpan? ttl = null)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 5;
        cmd.Parameters.Add(new SqlParameter("@k", System.Data.SqlDbType.NVarChar, 200) { Value = SafeKey(key) });
        cmd.Parameters.Add(new SqlParameter("@v", System.Data.SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@ttl", System.Data.SqlDbType.Int) { Value = (int)Math.Clamp((ttl ?? TimeSpan.Zero).TotalSeconds, 1, int.MaxValue) });
        return cmd;
    }

    // Keys hold e-mails / IPs; anything longer than the column is hashed (no truncation collisions).
    private static string SafeKey(string key) => key.Length <= 200 ? key
        : key[..40] + "#" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T? Deserialize<T>(string? json) => json == null ? default : JsonSerializer.Deserialize<T>(json, Json);
}
