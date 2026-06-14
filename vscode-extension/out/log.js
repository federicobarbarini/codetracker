"use strict";
var __createBinding = (this && this.__createBinding) || (Object.create ? (function(o, m, k, k2) {
    if (k2 === undefined) k2 = k;
    var desc = Object.getOwnPropertyDescriptor(m, k);
    if (!desc || ("get" in desc ? !m.__esModule : desc.writable || desc.configurable)) {
      desc = { enumerable: true, get: function() { return m[k]; } };
    }
    Object.defineProperty(o, k2, desc);
}) : (function(o, m, k, k2) {
    if (k2 === undefined) k2 = k;
    o[k2] = m[k];
}));
var __setModuleDefault = (this && this.__setModuleDefault) || (Object.create ? (function(o, v) {
    Object.defineProperty(o, "default", { enumerable: true, value: v });
}) : function(o, v) {
    o["default"] = v;
});
var __importStar = (this && this.__importStar) || (function () {
    var ownKeys = function(o) {
        ownKeys = Object.getOwnPropertyNames || function (o) {
            var ar = [];
            for (var k in o) if (Object.prototype.hasOwnProperty.call(o, k)) ar[ar.length] = k;
            return ar;
        };
        return ownKeys(o);
    };
    return function (mod) {
        if (mod && mod.__esModule) return mod;
        var result = {};
        if (mod != null) for (var k = ownKeys(mod), i = 0; i < k.length; i++) if (k[i] !== "default") __createBinding(result, mod, k[i]);
        __setModuleDefault(result, mod);
        return result;
    };
})();
Object.defineProperty(exports, "__esModule", { value: true });
exports.filePath = exports.Level = void 0;
exports.setLevelFromString = setLevelFromString;
exports.debug = debug;
exports.info = info;
exports.warn = warn;
exports.error = error;
const fs = __importStar(require("fs"));
const os = __importStar(require("os"));
const path = __importStar(require("path"));
/**
 * Logger su file per la diagnostica dell'estensione.
 * Scrive in %APPDATA%\CodeTracker\vscode.log con rotazione a 5 MB.
 * Il livello si imposta nelle impostazioni VS Code con
 * "codetracker.logLevel": "Debug" | "Info" | "Warn" | "Error" (default: Info).
 * Speculare a Log.cs dell'estensione Visual Studio.
 */
var Level;
(function (Level) {
    Level[Level["Debug"] = 0] = "Debug";
    Level[Level["Info"] = 1] = "Info";
    Level[Level["Warn"] = 2] = "Warn";
    Level[Level["Error"] = 3] = "Error";
})(Level || (exports.Level = Level = {}));
const MAX_BYTES = 5 * 1024 * 1024;
// %APPDATA%\CodeTracker su Windows; fallback su home per gli altri OS.
const dir = path.join(process.env.APPDATA || path.join(os.homedir(), ".config"), "CodeTracker");
const file = path.join(dir, "vscode.log");
let minLevel = Level.Info;
exports.filePath = file;
function setLevelFromString(level) {
    if (!level)
        return;
    const key = level.charAt(0).toUpperCase() + level.slice(1).toLowerCase();
    if (key in Level)
        minLevel = Level[key];
}
function debug(msg) { write(Level.Debug, msg); }
function info(msg) { write(Level.Info, msg); }
function warn(msg) { write(Level.Warn, msg); }
function error(msg, err) {
    write(Level.Error, err == null ? msg : msg + os.EOL + String(err));
}
function write(level, msg) {
    if (level < minLevel)
        return;
    try {
        fs.mkdirSync(dir, { recursive: true });
        try {
            const st = fs.statSync(file);
            if (st.size > MAX_BYTES) {
                const old = file + ".old";
                if (fs.existsSync(old))
                    fs.unlinkSync(old);
                fs.renameSync(file, old); // rotazione semplice
            }
        }
        catch { /* la rotazione non deve bloccare il log */ }
        const ts = new Date();
        const stamp = `${ts.getFullYear()}-${pad(ts.getMonth() + 1)}-${pad(ts.getDate())} ` +
            `${pad(ts.getHours())}:${pad(ts.getMinutes())}:${pad(ts.getSeconds())}.${pad(ts.getMilliseconds(), 3)}`;
        const line = `${stamp} [${Level[level].toUpperCase()}] ${msg}${os.EOL}`;
        fs.appendFileSync(file, line, "utf8");
    }
    catch {
        // il log non deve mai far cadere l'estensione
    }
}
function pad(n, width = 2) {
    return n.toString().padStart(width, "0");
}
