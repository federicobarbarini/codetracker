using System;
using System.IO;
using System.Text;

namespace CodeTracker.VS
{
    /// <summary>
    /// Logger su file per la diagnostica dell'estensione.
    /// Scrive in %APPDATA%\CodeTracker\visualstudio.log con rotazione a 5 MB.
    /// Il livello si imposta in %APPDATA%\CodeTracker\config.json con
    /// "logLevel": "Debug" | "Info" | "Warn" | "Error" (default: Info).
    /// </summary>
    public static class Log
    {
        public enum Level { Debug = 0, Info = 1, Warn = 2, Error = 3 }

        private const long MaxBytes = 5 * 1024 * 1024;
        private static readonly object _lock = new object();
        private static readonly string _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodeTracker");
        private static readonly string _file = Path.Combine(_dir, "visualstudio.log");

        public static Level MinLevel = Level.Info;
        public static string FilePath => _file;

        public static void Debug(string msg) => Write(Level.Debug, msg);
        public static void Info(string msg) => Write(Level.Info, msg);
        public static void Warn(string msg) => Write(Level.Warn, msg);
        public static void Error(string msg, Exception ex = null) =>
            Write(Level.Error, ex == null ? msg : msg + Environment.NewLine + ex);

        public static void SetLevelFromString(string level)
        {
            if (Enum.TryParse(level, true, out Level l)) MinLevel = l;
        }

        private static void Write(Level level, string msg)
        {
            if (level < MinLevel) return;
            try
            {
                lock (_lock)
                {
                    Directory.CreateDirectory(_dir);
                    try
                    {
                        var fi = new FileInfo(_file);
                        if (fi.Exists && fi.Length > MaxBytes)
                        {
                            var old = _file + ".old";
                            if (File.Exists(old)) File.Delete(old);
                            File.Move(_file, old); // rotazione semplice
                        }
                    }
                    catch { /* la rotazione non deve bloccare il log */ }

                    var line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}{3}",
                        DateTime.Now, level.ToString().ToUpperInvariant(), msg, Environment.NewLine);
                    File.AppendAllText(_file, line, Encoding.UTF8);
                }
            }
            catch
            {
                // il log non deve mai far cadere l'IDE
            }
        }
    }
}
