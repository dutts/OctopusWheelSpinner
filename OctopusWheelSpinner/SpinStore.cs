using Microsoft.Data.Sqlite;

namespace OctopusWheelSpinner;

public sealed record SpinAttempt(long Id, DateTimeOffset AttemptedAt, FuelType Fuel, bool Success, int? PointsWon, string? Error);

public sealed record SpinSummary(int Attempts, int Successful, int Failed, long TotalPointsWon);

public sealed record ScratchAttempt(long Id, DateTimeOffset AttemptedAt, Guid SessionReference, bool Success, string? Status, string? Prize, string? Error);

public sealed record ScratchSummary(int Attempts, int Successful, int Failed, int Won);

public sealed record SavingSessionAttempt(
    long Id, DateTimeOffset AttemptedAt, string EventCode, string EventType, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int? RewardPerKwh, bool Success, string? Error);

public sealed record SavingSessionSummary(int Attempts, int Successful, int Failed);

public sealed class SpinStore
{
    private readonly string _connectionString;

    public SpinStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (dir is not null) Directory.CreateDirectory(dir);
        _connectionString = $"Data Source={dbPath}";

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS spin_attempts (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                attempted_at   TEXT NOT NULL,
                account_number TEXT NOT NULL,
                fuel_type      TEXT NOT NULL,
                success        INTEGER NOT NULL,
                points_won     INTEGER NULL,
                error          TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS scratch_attempts (
                id                INTEGER PRIMARY KEY AUTOINCREMENT,
                attempted_at      TEXT NOT NULL,
                account_number    TEXT NOT NULL,
                session_reference TEXT NOT NULL,
                success           INTEGER NOT NULL,
                status            TEXT NULL,
                prize             TEXT NULL,
                error             TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS saving_session_attempts (
                id             INTEGER PRIMARY KEY AUTOINCREMENT,
                attempted_at   TEXT NOT NULL,
                account_number TEXT NOT NULL,
                event_code     TEXT NOT NULL,
                event_type     TEXT NOT NULL,
                starts_at      TEXT NOT NULL,
                ends_at        TEXT NOT NULL,
                reward_per_kwh INTEGER NULL,
                success        INTEGER NOT NULL,
                error          TEXT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void RecordScratch(string account, Guid sessionReference, ScratchResult result)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO scratch_attempts (attempted_at, account_number, session_reference, success, status, prize, error)
            VALUES ($at, $account, $session, $success, $status, $prize, $error);
            """;
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$session", sessionReference.ToString());
        cmd.Parameters.AddWithValue("$success", result.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("$status", (object?)result.Status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$prize", (object?)result.Prize ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error", (object?)result.Error ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void RecordSavingSession(string account, SavingSessionEvent savingSession, SavingSessionJoinResult result)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO saving_session_attempts (attempted_at, account_number, event_code, event_type, starts_at, ends_at, reward_per_kwh, success, error)
            VALUES ($at, $account, $code, $type, $starts, $ends, $reward, $success, $error);
            """;
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$code", savingSession.Code);
        cmd.Parameters.AddWithValue("$type", savingSession.EventType);
        cmd.Parameters.AddWithValue("$starts", savingSession.StartsAt.ToString("o"));
        cmd.Parameters.AddWithValue("$ends", savingSession.EndsAt.ToString("o"));
        cmd.Parameters.AddWithValue("$reward", savingSession.RewardPerKwh);
        cmd.Parameters.AddWithValue("$success", result.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("$error", (object?)result.Error ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public bool HasSavingSessionAttempt(string eventCode)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM saving_session_attempts WHERE event_code = $code)";
        cmd.Parameters.AddWithValue("$code", eventCode);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    public void Record(string account, FuelType fuel, SpinResult result)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO spin_attempts (attempted_at, account_number, fuel_type, success, points_won, error)
            VALUES ($at, $account, $fuel, $success, $points, $error);
            """;
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$fuel", fuel.ToString());
        cmd.Parameters.AddWithValue("$success", result.Success ? 1 : 0);
        cmd.Parameters.AddWithValue("$points", (object?)result.Points ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error", (object?)result.Error ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public (SpinSummary Summary, List<SpinAttempt> Attempts) Query(int limit, FuelType? fuel, bool? success)
    {
        var where = new List<string>();
        if (fuel is not null) where.Add("fuel_type = $fuel");
        if (success is not null) where.Add("success = $success");
        var clause = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

        using var conn = Open();

        void Bind(SqliteCommand cmd)
        {
            if (fuel is not null) cmd.Parameters.AddWithValue("$fuel", fuel.ToString());
            if (success is not null) cmd.Parameters.AddWithValue("$success", success.Value ? 1 : 0);
        }

        using var summaryCmd = conn.CreateCommand();
        summaryCmd.CommandText = $"SELECT COUNT(*), COALESCE(SUM(success), 0), COALESCE(SUM(points_won), 0) FROM spin_attempts {clause}";
        Bind(summaryCmd);
        using var sr = summaryCmd.ExecuteReader();
        sr.Read();
        var total = sr.GetInt32(0);
        var ok = sr.GetInt32(1);
        var summary = new SpinSummary(total, ok, total - ok, sr.GetInt64(2));

        using var listCmd = conn.CreateCommand();
        listCmd.CommandText = $"""
            SELECT id, attempted_at, fuel_type, success, points_won, error
            FROM spin_attempts {clause}
            ORDER BY id DESC
            LIMIT $limit
            """;
        Bind(listCmd);
        listCmd.Parameters.AddWithValue("$limit", limit);
        var attempts = new List<SpinAttempt>();
        using var lr = listCmd.ExecuteReader();
        while (lr.Read())
            attempts.Add(new SpinAttempt(
                lr.GetInt64(0),
                DateTimeOffset.Parse(lr.GetString(1)),
                Enum.Parse<FuelType>(lr.GetString(2)),
                lr.GetInt32(3) == 1,
                lr.IsDBNull(4) ? null : lr.GetInt32(4),
                lr.IsDBNull(5) ? null : lr.GetString(5)));
        return (summary, attempts);
    }

    public (ScratchSummary Summary, List<ScratchAttempt> Attempts) QueryScratches(int limit, bool? success)
    {
        var clause = success is not null ? "WHERE success = $success" : "";

        using var conn = Open();

        void Bind(SqliteCommand cmd)
        {
            if (success is not null) cmd.Parameters.AddWithValue("$success", success.Value ? 1 : 0);
        }

        using var summaryCmd = conn.CreateCommand();
        summaryCmd.CommandText = $"""
            SELECT COUNT(*), COALESCE(SUM(success), 0), COALESCE(SUM(success = 1 AND prize IS NOT NULL), 0)
            FROM scratch_attempts {clause}
            """;
        Bind(summaryCmd);
        using var sr = summaryCmd.ExecuteReader();
        sr.Read();
        var total = sr.GetInt32(0);
        var ok = sr.GetInt32(1);
        var summary = new ScratchSummary(total, ok, total - ok, sr.GetInt32(2));

        using var listCmd = conn.CreateCommand();
        listCmd.CommandText = $"""
            SELECT id, attempted_at, session_reference, success, status, prize, error
            FROM scratch_attempts {clause}
            ORDER BY id DESC
            LIMIT $limit
            """;
        Bind(listCmd);
        listCmd.Parameters.AddWithValue("$limit", limit);
        var attempts = new List<ScratchAttempt>();
        using var lr = listCmd.ExecuteReader();
        while (lr.Read())
            attempts.Add(new ScratchAttempt(
                lr.GetInt64(0),
                DateTimeOffset.Parse(lr.GetString(1)),
                Guid.Parse(lr.GetString(2)),
                lr.GetInt32(3) == 1,
                lr.IsDBNull(4) ? null : lr.GetString(4),
                lr.IsDBNull(5) ? null : lr.GetString(5),
                lr.IsDBNull(6) ? null : lr.GetString(6)));
        return (summary, attempts);
    }

    public (SavingSessionSummary Summary, List<SavingSessionAttempt> Attempts) QuerySavingSessions(int limit, bool? success)
    {
        var clause = success is not null ? "WHERE success = $success" : "";

        using var conn = Open();

        void Bind(SqliteCommand cmd)
        {
            if (success is not null) cmd.Parameters.AddWithValue("$success", success.Value ? 1 : 0);
        }

        using var summaryCmd = conn.CreateCommand();
        summaryCmd.CommandText = $"SELECT COUNT(*), COALESCE(SUM(success), 0) FROM saving_session_attempts {clause}";
        Bind(summaryCmd);
        using var sr = summaryCmd.ExecuteReader();
        sr.Read();
        var total = sr.GetInt32(0);
        var ok = sr.GetInt32(1);
        var summary = new SavingSessionSummary(total, ok, total - ok);

        using var listCmd = conn.CreateCommand();
        listCmd.CommandText = $"""
            SELECT id, attempted_at, event_code, event_type, starts_at, ends_at, reward_per_kwh, success, error
            FROM saving_session_attempts {clause}
            ORDER BY id DESC
            LIMIT $limit
            """;
        Bind(listCmd);
        listCmd.Parameters.AddWithValue("$limit", limit);
        var attempts = new List<SavingSessionAttempt>();
        using var lr = listCmd.ExecuteReader();
        while (lr.Read())
            attempts.Add(new SavingSessionAttempt(
                lr.GetInt64(0),
                DateTimeOffset.Parse(lr.GetString(1)),
                lr.GetString(2),
                lr.GetString(3),
                DateTimeOffset.Parse(lr.GetString(4)),
                DateTimeOffset.Parse(lr.GetString(5)),
                lr.IsDBNull(6) ? null : lr.GetInt32(6),
                lr.GetInt32(7) == 1,
                lr.IsDBNull(8) ? null : lr.GetString(8)));
        return (summary, attempts);
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }
}
