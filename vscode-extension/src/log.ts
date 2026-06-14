import * as fs from "fs";
import * as os from "os";
import * as path from "path";

/**
 * Logger su file per la diagnostica dell'estensione.
 * Scrive in %APPDATA%\CodeTracker\vscode.log con rotazione a 5 MB.
 * Il livello si imposta nelle impostazioni VS Code con
 * "codetracker.logLevel": "Debug" | "Info" | "Warn" | "Error" (default: Info).
 * Speculare a Log.cs dell'estensione Visual Studio.
 */

export enum Level { Debug = 0, Info = 1, Warn = 2, Error = 3 }

const MAX_BYTES = 5 * 1024 * 1024;

// %APPDATA%\CodeTracker su Windows; fallback su home per gli altri OS.
const dir = path.join(
  process.env.APPDATA || path.join(os.homedir(), ".config"),
  "CodeTracker"
);
const file = path.join(dir, "vscode.log");

let minLevel: Level = Level.Info;

export const filePath = file;

export function setLevelFromString(level: string | undefined) {
  if (!level) return;
  const key = level.charAt(0).toUpperCase() + level.slice(1).toLowerCase();
  if (key in Level) minLevel = (Level as any)[key];
}

export function debug(msg: string) { write(Level.Debug, msg); }
export function info(msg: string) { write(Level.Info, msg); }
export function warn(msg: string) { write(Level.Warn, msg); }
export function error(msg: string, err?: unknown) {
  write(Level.Error, err == null ? msg : msg + os.EOL + String(err));
}

function write(level: Level, msg: string) {
  if (level < minLevel) return;
  try {
    fs.mkdirSync(dir, { recursive: true });
    try {
      const st = fs.statSync(file);
      if (st.size > MAX_BYTES) {
        const old = file + ".old";
        if (fs.existsSync(old)) fs.unlinkSync(old);
        fs.renameSync(file, old); // rotazione semplice
      }
    } catch { /* la rotazione non deve bloccare il log */ }

    const ts = new Date();
    const stamp =
      `${ts.getFullYear()}-${pad(ts.getMonth() + 1)}-${pad(ts.getDate())} ` +
      `${pad(ts.getHours())}:${pad(ts.getMinutes())}:${pad(ts.getSeconds())}.${pad(ts.getMilliseconds(), 3)}`;
    const line = `${stamp} [${Level[level].toUpperCase()}] ${msg}${os.EOL}`;
    fs.appendFileSync(file, line, "utf8");
  } catch {
    // il log non deve mai far cadere l'estensione
  }
}

function pad(n: number, width = 2): string {
  return n.toString().padStart(width, "0");
}
