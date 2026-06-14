using Microsoft.Data.SqlClient;

namespace CodeTracker.Server;

/// <summary>
/// Accesso a Microsoft SQL Server. Ogni operazione apre una connessione
/// dal pool (il pooling è gestito da SqlClient). I parametri sono
/// posizionali: @p0, @p1, ... nell'ordine in cui vengono passati.
/// </summary>
public sealed class SqlDb
{
    private readonly string _cs;

    public SqlDb(string connectionString) => _cs = connectionString;

    public int Exec(string sql, params object?[] args)
    {
        using var conn = Open();
        using var cmd = Command(conn, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql, params object?[] args)
    {
        using var conn = Open();
        using var cmd = Command(conn, sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public List<Dictionary<string, object?>> Query(string sql, params object?[] args)
    {
        using var conn = Open();
        using var cmd = Command(conn, sql, args);
        using var reader = cmd.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private SqlConnection Open()
    {
        var conn = new SqlConnection(_cs);
        conn.Open();
        return conn;
    }

    private static SqlCommand Command(SqlConnection conn, string sql, object?[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue("@p" + i, args[i] ?? DBNull.Value);
        return cmd;
    }

    /// <summary>
    /// Crea il database indicato nella connection string se non esiste ancora.
    /// Si collega a 'master' con le stesse credenziali. Richiede che il login
    /// abbia il permesso di creare database (es. ruolo dbcreator). Idempotente.
    /// </summary>
    public void EnsureDatabase()
    {
        var dbName = new SqlConnectionStringBuilder(_cs).InitialCatalog;
        if (string.IsNullOrEmpty(dbName)) return;   // nessun catalogo nella connection string

        var masterCs = new SqlConnectionStringBuilder(_cs) { InitialCatalog = "master" }.ConnectionString;
        using var conn = new SqlConnection(masterCs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // QUOTENAME protegge il nome del DB dall'iniezione (non si può
        // parametrizzare l'identificatore in CREATE DATABASE).
        cmd.CommandText = """
            IF DB_ID(@name) IS NULL
            BEGIN
                DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@name);
                EXEC sp_executesql @sql;
            END
            """;
        cmd.Parameters.AddWithValue("@name", dbName);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Crea le tabelle al primo avvio (idempotente).</summary>
    public void EnsureSchema()
    {
        Exec("""
            IF OBJECT_ID('dbo.users') IS NULL
            CREATE TABLE dbo.users (
                id INT IDENTITY PRIMARY KEY,
                name NVARCHAR(200) NOT NULL UNIQUE,
                api_key NVARCHAR(100) NOT NULL UNIQUE,
                is_admin BIT NOT NULL DEFAULT 0);
            """);
        // Migrazione per i DB creati prima dell'introduzione dei ruoli:
        // is_admin abilita la creazione di nuovi utenti dall'interfaccia web.
        Exec("""
            IF COL_LENGTH('dbo.users', 'is_admin') IS NULL
                ALTER TABLE dbo.users ADD is_admin BIT NOT NULL DEFAULT 0;
            """);
        Exec("""
            IF OBJECT_ID('dbo.heartbeats') IS NULL
            BEGIN
                CREATE TABLE dbo.heartbeats (
                    id BIGINT IDENTITY PRIMARY KEY,
                    user_id INT NOT NULL REFERENCES dbo.users(id),
                    ts FLOAT NOT NULL,
                    project NVARCHAR(200) NOT NULL DEFAULT '',
                    repo NVARCHAR(300) NOT NULL DEFAULT '',
                    branch NVARCHAR(200) NOT NULL DEFAULT '',
                    [file] NVARCHAR(500) NOT NULL DEFAULT '',
                    language NVARCHAR(100) NOT NULL DEFAULT '',
                    editor NVARCHAR(50) NOT NULL DEFAULT '',
                    issue NVARCHAR(50) NOT NULL DEFAULT '',
                    commit_hash NVARCHAR(64) NULL);
                CREATE INDEX idx_hb_user_ts ON dbo.heartbeats(user_id, ts);
                CREATE INDEX idx_hb_unassigned ON dbo.heartbeats(user_id, repo, branch)
                    WHERE commit_hash IS NULL;
            END
            """);
        // Migrazione per i DB creati prima dell'estensione browser:
        // issue collega l'heartbeat a una issue/PR GitHub (numero, es. "123").
        Exec("""
            IF COL_LENGTH('dbo.heartbeats', 'issue') IS NULL
                ALTER TABLE dbo.heartbeats ADD issue NVARCHAR(50) NOT NULL DEFAULT '';
            """);
        Exec("""
            IF OBJECT_ID('dbo.commits') IS NULL
            BEGIN
                CREATE TABLE dbo.commits (
                    id BIGINT IDENTITY PRIMARY KEY,
                    user_id INT NOT NULL REFERENCES dbo.users(id),
                    repo NVARCHAR(300) NOT NULL,
                    branch NVARCHAR(200) NOT NULL DEFAULT '',
                    hash NVARCHAR(64) NOT NULL,
                    message NVARCHAR(1000) NOT NULL DEFAULT '',
                    issues NVARCHAR(200) NOT NULL DEFAULT '',
                    ts FLOAT NOT NULL,
                    duration_seconds BIGINT NOT NULL DEFAULT 0);
                CREATE UNIQUE INDEX uq_commit ON dbo.commits(repo, hash, user_id);
            END
            """);
        // Migrazione per i DB creati prima dell'introduzione delle issue:
        // numeri delle issue GitHub (#123) estratti dal messaggio e separati da ';'.
        Exec("""
            IF COL_LENGTH('dbo.commits', 'issues') IS NULL
                ALTER TABLE dbo.commits ADD issues NVARCHAR(200) NOT NULL DEFAULT '';
            """);
        Exec("""
            IF OBJECT_ID('dbo.server_log') IS NULL
            CREATE TABLE dbo.server_log (
                id BIGINT IDENTITY PRIMARY KEY,
                ts DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                level NVARCHAR(20) NOT NULL,
                category NVARCHAR(300) NOT NULL,
                message NVARCHAR(MAX) NOT NULL,
                exception NVARCHAR(MAX) NULL);
            """);
    }
}
