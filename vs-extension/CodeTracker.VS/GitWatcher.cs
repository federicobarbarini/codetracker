using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CodeTracker.VS
{
    /// <summary>
    /// Senza dipendere da librerie git, ricava repo e branch leggendo i file
    /// di .git e rileva i nuovi commit con un FileSystemWatcher su
    /// .git/logs/HEAD (il reflog viene aggiornato a ogni commit).
    /// </summary>
    public sealed class GitWatcher : IDisposable
    {
        private readonly TrackerService _tracker;
        private readonly Dictionary<string, FileSystemWatcher> _watchers =
            new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _lastHash =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public GitWatcher(TrackerService tracker) => _tracker = tracker;

        public void WatchSolution(string solutionDir)
        {
            var gitDir = FindGitDir(solutionDir);
            if (gitDir == null)
            {
                Log.Warn($"Nessuna directory .git trovata risalendo da '{solutionDir}': commit non rilevabili per questa solution");
                return;
            }
            if (_watchers.ContainsKey(gitDir)) return;
            Log.Info($"Osservo il repository: {gitDir} (branch='{ReadBranch(gitDir)}', repo='{ReadRepoName(gitDir)}')");

            var logsDir = Path.Combine(gitDir, "logs");
            Directory.CreateDirectory(logsDir);
            _lastHash[gitDir] = ReadLastReflogHash(gitDir);

            var w = new FileSystemWatcher(logsDir, "HEAD")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            w.Changed += (s, e) => OnReflogChanged(gitDir);
            w.Created += (s, e) => OnReflogChanged(gitDir);
            _watchers[gitDir] = w;
        }

        private void OnReflogChanged(string gitDir)
        {
            try
            {
                System.Threading.Thread.Sleep(300); // lascia a git il tempo di chiudere il file
                var line = ReadLastReflogLine(gitDir);
                if (line == null) { Log.Debug("Reflog vuoto o illeggibile"); return; }

                // formato reflog: "<old> <new> Autore <mail> ts tz\tcommit: messaggio"
                var m = Regex.Match(line, @"^[0-9a-f]{40} ([0-9a-f]{40}) .*\t(commit(?: \([a-z]+\))?|merge [^:]*): (.*)$");
                if (!m.Success)
                {
                    var op = line.Contains("\t") ? line.Substring(line.IndexOf('\t') + 1) : line;
                    Log.Debug($"Voce reflog ignorata (non è un commit): {op.Substring(0, Math.Min(60, op.Length))}");
                    return;
                }

                var hash = m.Groups[1].Value;
                if (_lastHash.TryGetValue(gitDir, out var prev) && prev == hash) return;
                _lastHash[gitDir] = hash;
                Log.Info($"Nuovo commit rilevato dal reflog: {hash.Substring(0, 8)}");

                _tracker.NotifyCommit(
                    repo: ReadRepoName(gitDir),
                    branch: ReadBranch(gitDir),
                    hash: hash,
                    message: m.Groups[3].Value.Trim());
            }
            catch (Exception ex)
            {
                Log.Error("Errore durante l'analisi del reflog", ex); // il tracking non deve mai disturbare l'IDE
            }
        }

        public GitInfo InfoFor(string filePath)
        {
            var gitDir = FindGitDir(Path.GetDirectoryName(filePath));
            if (gitDir == null) return new GitInfo();
            return new GitInfo { Repo = ReadRepoName(gitDir), Branch = ReadBranch(gitDir) };
        }

        // -------------------------------------------------- letture .git

        private static string FindGitDir(string startDir)
        {
            var dir = startDir;
            while (!string.IsNullOrEmpty(dir))
            {
                var candidate = Path.Combine(dir, ".git");
                if (Directory.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        private static string ReadBranch(string gitDir)
        {
            try
            {
                var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
                return head.StartsWith("ref: refs/heads/")
                    ? head.Substring("ref: refs/heads/".Length)
                    : "(detached)";
            }
            catch { return ""; }
        }

        private static string ReadRepoName(string gitDir)
        {
            try
            {
                var config = File.ReadAllLines(Path.Combine(gitDir, "config"));
                var url = config.Select(l => l.Trim())
                                .FirstOrDefault(l => l.StartsWith("url = "))?.Substring(6) ?? "";
                if (url == "") return Path.GetFileName(Path.GetDirectoryName(gitDir));
                return Regex.Replace(url, @"^(git@[^:]+:|https?://[^/]+/)", "")
                            .TrimEnd('/').Replace(".git", "");
            }
            catch { return ""; }
        }

        private static string ReadLastReflogLine(string gitDir)
        {
            var path = Path.Combine(gitDir, "logs", "HEAD");
            if (!File.Exists(path)) return null;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs))
            {
                string line = null, last = null;
                while ((line = sr.ReadLine()) != null)
                    if (line.Length > 0) last = line;
                return last;
            }
        }

        private static string ReadLastReflogHash(string gitDir)
        {
            var line = ReadLastReflogLine(gitDir);
            var m = line == null ? null : Regex.Match(line, @"^[0-9a-f]{40} ([0-9a-f]{40}) ");
            return m != null && m.Success ? m.Groups[1].Value : "";
        }

        public void Dispose()
        {
            foreach (var w in _watchers.Values) w.Dispose();
            _watchers.Clear();
        }
    }
}
