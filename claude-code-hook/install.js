#!/usr/bin/env node
/*
 * Installer del tracking di Claude Code per CodeTracker.
 *
 * Esegue, in modo idempotente (rilanciabile senza danni):
 *   1. copia heartbeat.js in una posizione stabile (%APPDATA%\CodeTracker su
 *      Windows, ~/.config/CodeTracker altrove), così non dipende dal repo;
 *   2. scrive config.json (serverUrl + apiKey) se passati da riga di comando
 *      o assenti, preservando eventuali campi già presenti;
 *   3. aggiunge gli hook UserPromptSubmit, PostToolUse e Stop al file utente
 *      ~/.claude/settings.json, senza toccare le altre impostazioni e senza
 *      duplicare hook già presenti.
 *
 * Uso:
 *   node install.js [serverUrl] [apiKey]
 * (di norma invocato da install-hook.bat, che chiede i due valori.)
 */

const fs = require("fs");
const os = require("os");
const path = require("path");

const [, , argUrl, argKey] = process.argv;

function configDir() {
  if (process.platform === "win32" && process.env.APPDATA)
    return path.join(process.env.APPDATA, "CodeTracker");
  return path.join(process.env.XDG_CONFIG_HOME || path.join(os.homedir(), ".config"), "CodeTracker");
}

function ensureDir(d) { fs.mkdirSync(d, { recursive: true }); }

function readJson(file) {
  try { return JSON.parse(fs.readFileSync(file, "utf8")); } catch { return null; }
}

function writeJson(file, obj) {
  fs.writeFileSync(file, JSON.stringify(obj, null, 2) + "\n");
}

// ---------------------------------------------------------------- 1. script
const cfgDir = configDir();
ensureDir(cfgDir);

const srcScript = path.join(__dirname, "heartbeat.js");
const dstScript = path.join(cfgDir, "heartbeat.js");
if (!fs.existsSync(srcScript)) {
  console.error("ERRORE: heartbeat.js non trovato accanto a install.js.");
  process.exit(1);
}
fs.copyFileSync(srcScript, dstScript);
console.log("• Script copiato in: " + dstScript);

// ---------------------------------------------------------------- 2. config
const cfgFile = path.join(cfgDir, "config.json");
const cfg = readJson(cfgFile) || {};
if (argUrl) cfg.serverUrl = argUrl;
if (argKey) cfg.apiKey = argKey;
if (cfg.serverUrl && cfg.apiKey) {
  writeJson(cfgFile, cfg);
  console.log("• Config salvata in:  " + cfgFile + "  (server: " + cfg.serverUrl + ")");
} else {
  console.log("! Config incompleta in " + cfgFile + ": imposta serverUrl e apiKey");
  console.log("  (rilancia con:  node install.js \"http://server/CodeTracker\" \"ct_...\")");
}

// ---------------------------------------------------------------- 3. hooks
const claudeDir = path.join(os.homedir(), ".claude");
ensureDir(claudeDir);
const settingsFile = path.join(claudeDir, "settings.json");

let settings;
if (fs.existsSync(settingsFile)) {
  settings = readJson(settingsFile);
  if (settings === null) {
    console.error("ERRORE: " + settingsFile + " contiene JSON non valido; non lo modifico.");
    process.exit(1);
  }
} else {
  settings = {};
}

const command = "node \"" + dstScript.replace(/\\/g, "/") + "\"";
const hookEntry = { type: "command", command, async: true, timeout: 10 };
settings.hooks = settings.hooks || {};

// Aggiunge il gruppo solo se per quell'evento non esiste già un hook verso
// heartbeat.js (idempotenza: rilanciare l'installer non duplica nulla).
function addHook(event, matcher) {
  const groups = settings.hooks[event] = settings.hooks[event] || [];
  const already = groups.some((g) =>
    (g.hooks || []).some((h) => typeof h.command === "string" && h.command.includes("heartbeat.js")));
  if (already) { console.log("• Hook " + event + " già presente, lascio invariato."); return; }
  const group = matcher ? { matcher, hooks: [hookEntry] } : { hooks: [hookEntry] };
  groups.push(group);
  console.log("• Hook " + event + " aggiunto.");
}

addHook("UserPromptSubmit", null);
addHook("PostToolUse", "*");
addHook("Stop", null);

writeJson(settingsFile, settings);
console.log("• Settings aggiornate: " + settingsFile);
console.log("\nFatto. Riavvia Claude Code (o apri una volta /hooks) per attivare il tracking.");
