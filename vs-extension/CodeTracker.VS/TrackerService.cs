using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodeTracker.VS
{
    public sealed class GitInfo
    {
        public string Repo = "";
        public string Branch = "";
    }

    /// <summary>
    /// Coda di heartbeat con throttling per file e flush periodico verso il
    /// server centrale. Configurazione letta da %APPDATA%\CodeTracker\config.json:
    ///   { "serverUrl": "https://server:8443", "apiKey": "ct_...", "logLevel": "Debug" }
    /// </summary>
    public sealed class TrackerService : IDisposable
    {
        private const int FlushIntervalMs = 30_000;
        private const int HeartbeatIntervalMs = 120_000;

        private readonly object _lock = new object();
        private readonly List<Dictionary<string, object>> _queue = new List<Dictionary<string, object>>();
        private readonly Timer _flushTimer;
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        private string _lastFile = "";
        private DateTime _lastBeat = DateTime.MinValue;

        public string ServerUrl { get; private set; } = "";
        public string ApiKey { get; private set; } = "";

        public TrackerService()
        {
            LoadConfig();
            _flushTimer = new Timer(_ => Flush(), null, FlushIntervalMs, FlushIntervalMs);
        }

        private void LoadConfig()
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CodeTracker", "config.json");
            try
            {
                if (!File.Exists(path))
                {
                    Log.Warn($"Configurazione NON trovata: {path} — il tracking è disattivato. " +
                             "Creare il file con serverUrl e apiKey.");
                    return;
                }
                var cfg = _json.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (cfg.TryGetValue("serverUrl", out var u)) ServerUrl = u.TrimEnd('/');
                if (cfg.TryGetValue("apiKey", out var k)) ApiKey = k;
                if (cfg.TryGetValue("logLevel", out var l)) Log.SetLevelFromString(l);

                Log.Info($"Configurazione caricata da {path}: serverUrl='{ServerUrl}', apiKey " +
                         (string.IsNullOrEmpty(ApiKey) ? "MANCANTE" : $"presente ({ApiKey.Substring(0, Math.Min(6, ApiKey.Length))}…)") +
                         $", logLevel={Log.MinLevel}");
            }
            catch (Exception ex)
            {
                Log.Error($"config.json malformato o illeggibile ({path}): tracking disattivato", ex);
            }
        }

        public void RecordActivity(string file, string project, string language, GitInfo gitInfo)
        {
            var now = DateTime.UtcNow;
            if (file == _lastFile && (now - _lastBeat).TotalMilliseconds < HeartbeatIntervalMs) return;
            _lastFile = file;
            _lastBeat = now;

            var beat = new Dictionary<string, object>
            {
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                ["project"] = project ?? "",
                ["repo"] = gitInfo?.Repo ?? "",
                ["branch"] = gitInfo?.Branch ?? "",
                ["file"] = Path.GetFileName(file) ?? "",
                ["language"] = language ?? "",
                ["editor"] = "visualstudio",
            };
            int count;
            lock (_lock) { _queue.Add(beat); count = _queue.Count; }
            Log.Debug($"Heartbeat accodato: {Path.GetFileName(file)} (repo='{beat["repo"]}', branch='{beat["branch"]}'), coda={count}");
        }

        public void NotifyCommit(string repo, string branch, string hash, string message)
        {
            Log.Info($"Invio commit al server: {Short(hash)} su {repo} ({branch}) \"{message}\"");
            Flush(); // prima invia gli heartbeat accumulati, poi il commit
            var ok = Post("/api/commits", new Dictionary<string, object>
            {
                ["repo"] = repo,
                ["branch"] = branch,
                ["hash"] = hash,
                ["message"] = message,
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            });
            if (ok) Log.Info($"Commit {Short(hash)} registrato dal server");
        }

        private void Flush()
        {
            List<Dictionary<string, object>> batch;
            lock (_lock)
            {
                if (_queue.Count == 0) return;
                batch = new List<Dictionary<string, object>>(_queue);
                _queue.Clear();
            }
            Log.Debug($"Flush di {batch.Count} heartbeat verso il server...");
            if (!Post("/api/heartbeats", batch))
            {
                lock (_lock) _queue.InsertRange(0, batch); // server offline: ritenta
                Log.Warn($"Flush fallito: {batch.Count} heartbeat rimessi in coda");
            }
            else
            {
                Log.Info($"Inviati {batch.Count} heartbeat");
            }
        }

        private bool Post(string path, object body)
        {
            if (string.IsNullOrEmpty(ServerUrl) || string.IsNullOrEmpty(ApiKey))
            {
                Log.Warn($"POST {path} saltata: serverUrl o apiKey non configurati");
                return false;
            }
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, ServerUrl + path)
                {
                    Content = new StringContent(_json.Serialize(body), Encoding.UTF8, "application/json"),
                };
                req.Headers.Add("X-Api-Key", ApiKey);
                var res = _http.SendAsync(req).GetAwaiter().GetResult();
                if (!res.IsSuccessStatusCode)
                {
                    var bodyText = res.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                    Log.Error($"POST {ServerUrl}{path} → HTTP {(int)res.StatusCode} {res.ReasonPhrase}: " +
                              bodyText.Substring(0, Math.Min(300, bodyText.Length)));
                    return false;
                }
                Log.Debug($"POST {path} → {(int)res.StatusCode} OK");
                return true;
            }
            catch (Exception ex)
            {
                // Cause tipiche: server spento o porta errata (connessione rifiutata),
                // certificato HTTPS self-signed non attendibile (AuthenticationException),
                // hostname errato (SocketException), timeout
                Log.Error($"POST {ServerUrl}{path} fallita", ex);
                return false;
            }
        }

        private static string Short(string hash) =>
            string.IsNullOrEmpty(hash) ? "?" : hash.Substring(0, Math.Min(8, hash.Length));

        public void Dispose()
        {
            Log.Info("TrackerService in chiusura, flush finale");
            _flushTimer?.Dispose();
            Flush();
            _http.Dispose();
        }
    }
}
