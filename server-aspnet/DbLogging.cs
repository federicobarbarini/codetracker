using System.Collections.Concurrent;

namespace CodeTracker.Server;

/// <summary>
/// Provider ILogger che scrive i log nella tabella dbo.server_log.
/// I messaggi vengono accodati in memoria e scaricati sul DB a intervalli
/// regolari (DbLog:FlushSeconds) per non rallentare le richieste.
/// Gli errori di scrittura del log vengono ignorati: il logging non deve
/// mai abbattere il server.
/// </summary>
public sealed class DbLoggerProvider : ILoggerProvider
{
    private readonly SqlDb _db;
    private readonly LogLevel _minLevel;
    private readonly bool _enabled;
    private readonly ConcurrentQueue<(DateTime ts, string level, string category, string msg, string? ex)> _queue = new();
    private readonly Timer _flushTimer;

    public DbLoggerProvider(SqlDb db, IConfiguration cfg)
    {
        _db = db;
        var section = cfg.GetSection("DbLog");
        _enabled = section.GetValue("Enabled", true);
        _minLevel = Enum.TryParse<LogLevel>(section.GetValue("MinimumLevel", "Information"), out var l)
            ? l : LogLevel.Information;
        var flushSeconds = Math.Max(1, section.GetValue("FlushSeconds", 5));
        _flushTimer = new Timer(_ => Flush(), null,
            TimeSpan.FromSeconds(flushSeconds), TimeSpan.FromSeconds(flushSeconds));
    }

    public ILogger CreateLogger(string categoryName) => new DbLogger(this, categoryName);

    private void Enqueue(LogLevel level, string category, string message, Exception? ex)
    {
        if (!_enabled || level < _minLevel) return;
        _queue.Enqueue((DateTime.UtcNow, level.ToString(), category, message, ex?.ToString()));
        if (_queue.Count > 5000) _queue.TryDequeue(out _); // protezione contro flood
    }

    private void Flush()
    {
        try
        {
            while (_queue.TryDequeue(out var e))
                _db.Exec(
                    "INSERT INTO dbo.server_log (ts, level, category, message, exception)" +
                    " VALUES (@p0, @p1, @p2, @p3, @p4)",
                    e.ts, e.level, e.category, e.msg, e.ex);
        }
        catch { /* DB momentaneamente irraggiungibile: i log restano in coda */ }
    }

    public void Dispose()
    {
        _flushTimer.Dispose();
        Flush();
    }

    private sealed class DbLogger(DbLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => provider._enabled && level >= provider._minLevel;

        public void Log<TState>(LogLevel level, EventId id, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            provider.Enqueue(level, category, formatter(state, exception), exception);
        }
    }
}

/// <summary>
/// Servizio in background che azzera la tabella server_log una volta al mese,
/// se DbLog:MonthlyReset è attivo, al primo controllo utile a partire dal
/// giorno DbLog:ResetDayOfMonth. Controlla ogni ora.
/// </summary>
public sealed class MonthlyLogResetService(SqlDb db, IConfiguration cfg, ILogger<MonthlyLogResetService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var section = cfg.GetSection("DbLog");
                if (section.GetValue("MonthlyReset", true))
                {
                    var resetDay = Math.Clamp(section.GetValue("ResetDayOfMonth", 1), 1, 28);
                    var now = DateTime.UtcNow;
                    if (now.Day >= resetDay)
                    {
                        // soglia: il giorno di reset del mese corrente
                        var threshold = new DateTime(now.Year, now.Month, resetDay, 0, 0, 0, DateTimeKind.Utc);
                        var deleted = db.Exec("DELETE FROM dbo.server_log WHERE ts < @p0", threshold);
                        if (deleted > 0)
                            log.LogInformation(
                                "Log azzerato: rimosse {Count} righe precedenti al {Threshold:yyyy-MM-dd}",
                                deleted, threshold);
                    }
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Azzeramento mensile del log non riuscito, riproverò");
            }
            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }
}
