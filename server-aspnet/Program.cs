using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CodeTracker.Server;

// ============================================================ CodeTracker
// Server ASP.NET Core su Microsoft SQL Server, con HTTPS (sezione Kestrel
// di appsettings.json) e log applicativo nella tabella dbo.server_log,
// azzerato mensilmente (sezione DbLog di appsettings.json).
//
//   dotnet run -- add-user "Mario Rossi"      crea un dev e stampa l'API key
//   dotnet run -- list-users                  elenca utenti e API key
//   dotnet run                                avvia il server
// ============================================================

const int TimeoutSeconds = 15 * 60;     // gap massimo conteggiato tra due heartbeat
const int SingleHeartbeatValue = 120;   // valore di un heartbeat isolato

var builder = WebApplication.CreateBuilder(args);

var connString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default mancante in appsettings.json");
var db = new SqlDb(connString);
db.EnsureDatabase();
db.EnsureSchema();

static string NewApiKey() =>
    "ct_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();

// Semina un utente "admin" al primo avvio se non esiste alcun amministratore.
// L'admin può creare nuovi utenti dall'interfaccia web. La API key viene stampata
// una sola volta alla creazione (recuperabile in seguito con `list-users`).
if (db.Scalar("SELECT TOP 1 id FROM dbo.users WHERE is_admin = 1") is null)
{
    var adminKey = NewApiKey();
    db.Exec("INSERT INTO dbo.users (name, api_key, is_admin) VALUES (@p0, @p1, 1)", "admin", adminKey);
    Console.WriteLine($"[CodeTracker] Utente 'admin' creato. API key: {adminKey}");
}

// ------------------------------------------------------------- CLI

if (args.Length >= 1 && args[0] == "add-user")
{
    var name = args.Length > 1 ? args[1] : throw new ArgumentException("Uso: add-user \"Nome\" [--admin]");
    var isAdmin = args.Contains("--admin");
    var key = NewApiKey();
    db.Exec("INSERT INTO dbo.users (name, api_key, is_admin) VALUES (@p0, @p1, @p2)", name, key, isAdmin ? 1 : 0);
    Console.WriteLine($"Utente creato: {name}{(isAdmin ? " (admin)" : "")}\nAPI key: {key}");
    return;
}
if (args.Length >= 1 && args[0] == "list-users")
{
    foreach (var u in db.Query("SELECT name, api_key, is_admin FROM dbo.users"))
        Console.WriteLine($"{u["name"]}\t{u["api_key"]}\t{(Convert.ToBoolean(u["is_admin"]) ? "admin" : "utente")}");
    return;
}

// ------------------------------------------------------------- servizi

builder.Services.AddSingleton(db);
builder.Services.AddHostedService<MonthlyLogResetService>();
builder.Logging.AddProvider(new DbLoggerProvider(db, builder.Configuration));

// Siti tracciati dall'estensione browser (sezione TrackedSites di
// appsettings.json), comunicati ai client via GET /api/tracked-sites.
var trackedSites = builder.Configuration.GetSection("TrackedSites").Get<List<TrackedSite>>() ?? new();

var app = builder.Build();
var log = app.Logger;

// ------------------------------------------------------------- helper

static long ComputeDuration(IEnumerable<double> timestamps)
{
    var ts = timestamps.OrderBy(t => t).ToArray();
    if (ts.Length == 0) return 0;
    if (ts.Length == 1) return SingleHeartbeatValue;
    double total = 0;
    for (int i = 1; i < ts.Length; i++)
    {
        var gap = ts[i] - ts[i - 1];
        if (gap <= TimeoutSeconds) total += gap;
    }
    return total > 0 ? (long)total : SingleHeartbeatValue;
}

static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

// Estrae dal messaggio i riferimenti alle issue GitHub (#123), in ordine di
// apparizione e senza duplicati, restituendoli come "123;456". Stringa vuota
// se il messaggio non cita issue. Così i tempi per issue si ricavano con un
// semplice split su ';'.
static string ExtractIssues(string? message)
{
    if (string.IsNullOrEmpty(message)) return "";
    var seen = new List<string>();
    foreach (Match m in Regex.Matches(message, @"#(\d+)"))
    {
        var n = m.Groups[1].Value;
        if (!seen.Contains(n)) seen.Add(n);
    }
    return string.Join(";", seen);
}

(int Id, bool IsAdmin)? Authenticate(HttpContext ctx)
{
    var key = ctx.Request.Headers["X-Api-Key"].FirstOrDefault() ?? "";
    if (key.Length == 0) return null;
    var row = db.Query("SELECT id, is_admin FROM dbo.users WHERE api_key = @p0", key).FirstOrDefault();
    return row is null ? null : (Convert.ToInt32(row["id"]), Convert.ToBoolean(row["is_admin"]));
}

// 401 centralizzato per tutte le rotte /api
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        var auth = Authenticate(ctx);
        if (auth is null)
        {
            //--> Login non valida, utente non trovato
            log.LogWarning("Richiesta {Path} rifiutata: API key mancante o non valida da {Ip}",
                ctx.Request.Path, ctx.Connection.RemoteIpAddress);
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { detail = "API key non valida" });
            return;
        }
        ctx.Items["userId"] = auth.Value.Id;
        ctx.Items["isAdmin"] = auth.Value.IsAdmin;
    }
    await next();
});

int UserId(HttpContext ctx) => (int)ctx.Items["userId"]!;
bool IsAdmin(HttpContext ctx) => ctx.Items["isAdmin"] is true;

// ----------------------------------------------------- endpoint client

// Elenco dei siti da tracciare per l'estensione browser. Richiede una API key
// valida (qualunque utente): la lista non è segreta ma evitiamo accessi anonimi.
app.MapGet("/api/tracked-sites", () => Results.Ok(new { sites = trackedSites }));

app.MapPost("/api/heartbeats", (HttpContext ctx, List<Heartbeat> beats) =>
{
    var userId = UserId(ctx);
    foreach (var b in beats)
        db.Exec(
            "INSERT INTO dbo.heartbeats (user_id, ts, project, repo, branch, [file], language, editor, issue)" +
            " VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8)",
            userId, b.Ts, b.Project ?? "", b.Repo ?? "", b.Branch ?? "",
            b.File ?? "", b.Language ?? "", b.Editor ?? "", b.Issue ?? "");
    return Results.Ok(new { saved = beats.Count });
});

app.MapPost("/api/commits", (HttpContext ctx, CommitEvent ev) =>
{
    var userId = UserId(ctx);
    var commitTs = ev.Ts ?? Now();

    // editor <> 'browser': il tempo di browsing (estensione web) non è attività
    // nell'editor e non va attribuito alla durata del commit; confluisce invece
    // nel tempo "browsing" del report per issue.
    var rows = db.Query(
        "SELECT id, ts FROM dbo.heartbeats WHERE user_id=@p0 AND repo=@p1 AND commit_hash IS NULL" +
        " AND editor <> 'browser' AND (branch=@p2 OR branch='') AND ts <= @p3",
        userId, ev.Repo, ev.Branch ?? "", commitTs + 60);

    var duration = ComputeDuration(rows.Select(r => Convert.ToDouble(r["ts"])));

    var issues = ExtractIssues(ev.Message);

    db.Exec(
        """
        IF NOT EXISTS (SELECT 1 FROM dbo.commits WHERE repo=@p1 AND hash=@p3 AND user_id=@p0)
        INSERT INTO dbo.commits (user_id, repo, branch, hash, message, issues, ts, duration_seconds)
        VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7)
        """,
        userId, ev.Repo, ev.Branch ?? "", ev.Hash, ev.Message ?? "", issues, commitTs, duration);

    foreach (var r in rows)
        db.Exec("UPDATE dbo.heartbeats SET commit_hash=@p0 WHERE id=@p1", ev.Hash, r["id"]);

    log.LogInformation("Commit {Hash} su {Repo} ({Branch}): {Duration}s attribuiti, {Beats} heartbeat",
        ev.Hash[..Math.Min(8, ev.Hash.Length)], ev.Repo, ev.Branch, duration, rows.Count);

    return Results.Ok(new { hash = ev.Hash, duration_seconds = duration });
});

app.MapGet("/api/today", (HttpContext ctx) =>
{
    var midnight = new DateTimeOffset(DateTime.Now.Date).ToUnixTimeMilliseconds() / 1000.0;
    var rows = db.Query("SELECT ts FROM dbo.heartbeats WHERE user_id=@p0 AND ts>=@p1",
        UserId(ctx), midnight);
    var secs = rows.Count > 1 ? ComputeDuration(rows.Select(r => Convert.ToDouble(r["ts"]))) : 0;
    return Results.Ok(new { seconds = secs, text = $"{secs / 3600}h {secs % 3600 / 60}m" });
});

// ----------------------------------------------------- gestione utenti

// Profilo dell'utente corrente: la dashboard la usa per mostrare la sezione
// admin solo a chi ne ha i privilegi.
app.MapGet("/api/me", (HttpContext ctx) =>
{
    var u = db.Query("SELECT name, is_admin FROM dbo.users WHERE id = @p0", UserId(ctx)).First();
    return Results.Ok(new { name = u["name"], is_admin = Convert.ToBoolean(u["is_admin"]) });
});

// Elenco utenti con relative API key (solo admin).
app.MapGet("/api/users", (HttpContext ctx) =>
    !IsAdmin(ctx)
        ? Results.Json(new { detail = "Richiede privilegi di amministratore" }, statusCode: 403)
        : Results.Ok(new { users = db.Query("SELECT id, name, api_key, is_admin FROM dbo.users ORDER BY name") }));

// Creazione di un nuovo utente dall'interfaccia web (solo admin). Restituisce la
// API key generata, da comunicare allo sviluppatore (mostrata una sola volta).
app.MapPost("/api/users", (HttpContext ctx, NewUser body) =>
{
    if (!IsAdmin(ctx))
        return Results.Json(new { detail = "Richiede privilegi di amministratore" }, statusCode: 403);
    var name = (body.Name ?? "").Trim();
    if (name.Length == 0)
        return Results.BadRequest(new { detail = "Nome obbligatorio" });
    if (db.Scalar("SELECT id FROM dbo.users WHERE name = @p0", name) is not null)
        return Results.Conflict(new { detail = "Esiste già un utente con questo nome" });

    var key = NewApiKey();
    db.Exec("INSERT INTO dbo.users (name, api_key, is_admin) VALUES (@p0, @p1, @p2)",
        name, key, body.IsAdmin ? 1 : 0);
    log.LogInformation("Nuovo utente {Name} creato via web (admin={Admin})", name, body.IsAdmin);
    return Results.Ok(new { name, api_key = key, is_admin = body.IsAdmin });
});

// ----------------------------------------------------- endpoint report

app.MapGet("/api/report/commits", (HttpContext ctx, string? repo, string? user_name, int days = 30) =>
{
    var since = Now() - Math.Min(days, 3650) * 86400.0;
    var sql = "SELECT c.hash, c.message, c.issues, c.repo, c.branch, c.ts, c.duration_seconds, u.name AS author" +
              " FROM dbo.commits c JOIN dbo.users u ON u.id = c.user_id WHERE c.ts >= @p0";
    var argv = new List<object?> { since };
    if (repo is not null) { sql += $" AND c.repo = @p{argv.Count}"; argv.Add(repo); }
    if (user_name is not null) { sql += $" AND u.name = @p{argv.Count}"; argv.Add(user_name); }
    sql += " ORDER BY c.ts DESC";
    return Results.Ok(new { commits = db.Query(sql, argv.ToArray()) });
});

// Tempo aggregato per singola issue, distinto in:
//  - coding   : durata dei commit che citano l'issue (#123 nel messaggio);
//  - browsing : tempo trascorso dall'estensione browser sulle pagine issue/PR
//               di GitHub (heartbeat con editor='browser' e issue valorizzata);
//  - seconds  : totale (coding + browsing), usato per l'ordinamento.
// La chiave è repo+issue: lo stesso numero su repo diversi resta distinto.
app.MapGet("/api/report/issues", (HttpContext ctx, string? repo, string? user_name, int days = 30) =>
{
    var since = Now() - Math.Min(days, 3650) * 86400.0;
    const char Sep = ' ';  // separatore repo/issue nella chiave del dizionario

    // --- tempo di coding dai commit
    var csql = "SELECT c.repo, c.issues, c.duration_seconds FROM dbo.commits c" +
               " JOIN dbo.users u ON u.id = c.user_id WHERE c.ts >= @p0 AND c.issues <> ''";
    var cargs = new List<object?> { since };
    if (repo is not null) { csql += $" AND c.repo = @p{cargs.Count}"; cargs.Add(repo); }
    if (user_name is not null) { csql += $" AND u.name = @p{cargs.Count}"; cargs.Add(user_name); }

    var coding = new Dictionary<string, (long seconds, int commits)>();
    foreach (var r in db.Query(csql, cargs.ToArray()))
    {
        var rp = r["repo"] as string ?? "";
        var dur = Convert.ToInt64(r["duration_seconds"]);
        foreach (var issue in ((string)r["issues"]!).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var cur = coding.GetValueOrDefault(rp + Sep + issue);
            coding[rp + Sep + issue] = (cur.seconds + dur, cur.commits + 1);
        }
    }

    // --- tempo di browsing dagli heartbeat del browser
    var hsql = "SELECT h.repo, h.issue, h.ts FROM dbo.heartbeats h" +
               " JOIN dbo.users u ON u.id = h.user_id" +
               " WHERE h.ts >= @p0 AND h.editor = 'browser' AND h.issue <> ''";
    var hargs = new List<object?> { since };
    if (repo is not null) { hsql += $" AND h.repo = @p{hargs.Count}"; hargs.Add(repo); }
    if (user_name is not null) { hsql += $" AND u.name = @p{hargs.Count}"; hargs.Add(user_name); }

    var browseTs = new Dictionary<string, List<double>>();
    foreach (var r in db.Query(hsql, hargs.ToArray()))
    {
        var key = (r["repo"] as string ?? "") + Sep + (string)r["issue"]!;
        if (!browseTs.TryGetValue(key, out var list)) browseTs[key] = list = new();
        list.Add(Convert.ToDouble(r["ts"]));
    }
    var browsing = browseTs.ToDictionary(kv => kv.Key, kv => ComputeDuration(kv.Value));

    // --- fusione
    var issues = coding.Keys.Union(browsing.Keys).Select(k =>
    {
        var parts = k.Split(Sep);
        var c = coding.GetValueOrDefault(k);
        var b = browsing.GetValueOrDefault(k);
        return new
        {
            repo = parts[0],
            issue = parts[1],
            coding_seconds = c.seconds,
            browsing_seconds = b,
            seconds = c.seconds + b,
            commits = c.commits,
        };
    }).OrderByDescending(x => x.seconds);

    return Results.Ok(new { issues });
});

app.MapGet("/api/report/summary", (HttpContext ctx, int days = 7) =>
{
    var since = Now() - Math.Min(days, 3650) * 86400.0;
    var users = new List<object>();
    var projectTotals = new Dictionary<string, long>();

    foreach (var u in db.Query("SELECT id, name FROM dbo.users"))
    {
        var rows = db.Query(
            "SELECT ts, project FROM dbo.heartbeats WHERE user_id=@p0 AND ts>=@p1 ORDER BY ts",
            u["id"], since);

        var total = rows.Count > 0 ? ComputeDuration(rows.Select(r => Convert.ToDouble(r["ts"]))) : 0;

        var perProject = rows
            .GroupBy(r => string.IsNullOrEmpty(r["project"] as string) ? "(senza progetto)" : (string)r["project"]!)
            .ToDictionary(g => g.Key, g => ComputeDuration(g.Select(r => Convert.ToDouble(r["ts"]))));

        users.Add(new { name = u["name"], seconds = total, projects = perProject });
        foreach (var (p, s) in perProject)
            projectTotals[p] = projectTotals.GetValueOrDefault(p) + s;
    }
    return Results.Ok(new { users, projects = projectTotals });
});

// ----------------------------------------------------- dashboard

// Serve la dashboard iniettando un <base href> con il path base dell'app, così
// gli URL relativi delle fetch ("api/...") risolvono correttamente anche quando
// IIS pubblica l'app come sotto-applicazione (es. /CodeTracker/) e non solo
// nella root del dominio. In hosting in-process sotto IIS il PathBase viene
// impostato automaticamente dal percorso virtuale del sito.
app.MapGet("/", (HttpContext ctx) =>
{
    var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "index.html"));
    var basePath = ctx.Request.PathBase.HasValue ? ctx.Request.PathBase.Value + "/" : "/";
    html = html.Replace("<head>", $"<head>\n<base href=\"{basePath}\">");
    return Results.Content(html, "text/html; charset=utf-8");
});

log.LogInformation("CodeTracker avviato (DB: SQL Server)");
app.Run();

// ----------------------------------------------------- DTO

record Heartbeat(double Ts, string? Project, string? Repo, string? Branch,
                 string? File, string? Language, string? Editor, string? Issue);
record CommitEvent(string Repo, string Hash, string? Branch, string? Message, double? Ts);
record NewUser(string? Name, bool IsAdmin = false);
record TrackedSite(string Domain, string Type, string Label);
