#!/usr/bin/env node
/*
 * CodeTracker — heartbeat per Claude Code (terminale).
 *
 * Pensato per essere lanciato dagli hook di Claude Code (UserPromptSubmit,
 * PostToolUse, Stop): riceve su stdin il JSON dell'evento (da cui legge la
 * cartella di lavoro), ne ricava repo e branch via git e invia un heartbeat
 * al server CodeTracker con editor="claude-code". Non essendo editor="browser",
 * il server lo attribuisce al commit/issue come normale tempo di sviluppo.
 *
 * Configurazione (in quest'ordine):
 *   1. variabili d'ambiente CODETRACKER_URL / CODETRACKER_KEY
 *   2. %APPDATA%\CodeTracker\config.json  (lo stesso usato dall'estensione VS)
 *
 * Lo script esce sempre con codice 0 e in fretta: non deve mai bloccare o far
 * fallire Claude Code. Un throttle per-repo evita righe ridondanti sul DB.
 */

const fs = require("fs");
const os = require("os");
const path = require("path");
const { execSync } = require("child_process");
const http = require("http");
const https = require("https");

const THROTTLE_MS = 120 * 1000;   // max un heartbeat ogni 2 min per repo
const REQUEST_TIMEOUT_MS = 4000;

function readStdin() {
  try { return fs.readFileSync(0, "utf8"); } catch { return ""; }
}

function loadConfig() {
  let url = process.env.CODETRACKER_URL || "";
  let key = process.env.CODETRACKER_KEY || "";
  if (!url || !key) {
    const base = process.env.APPDATA || path.join(os.homedir(), ".config");
    try {
      const c = JSON.parse(fs.readFileSync(path.join(base, "CodeTracker", "config.json"), "utf8"));
      url = url || c.serverUrl || "";
      key = key || c.apiKey || "";
    } catch { /* nessun file di config */ }
  }
  return { url: url.replace(/\/+$/, ""), key };
}

function git(cwd, args) {
  try {
    return execSync("git " + args, { cwd, stdio: ["ignore", "pipe", "ignore"] }).toString().trim();
  } catch { return ""; }
}

// Allinea la normalizzazione del repo a quella delle estensioni editor, così
// gli heartbeat di Claude Code si attribuiscono agli stessi commit.
function normalizeRepo(remote) {
  return remote
    .replace(/^git@[^:]+:/, "")
    .replace(/^https?:\/\/[^/]+\//, "")
    .replace(/\.git$/, "")
    .replace(/\\/g, "/");
}

function isThrottled(repoKey) {
  const safe = Buffer.from(repoKey).toString("hex").slice(0, 24);
  const file = path.join(os.tmpdir(), "codetracker-cc-" + safe + ".ts");
  const now = Date.now();
  try {
    if (now - parseInt(fs.readFileSync(file, "utf8"), 10) < THROTTLE_MS) return true;
  } catch { /* prima volta */ }
  try { fs.writeFileSync(file, String(now)); } catch { /* tmp non scrivibile: invia comunque */ }
  return false;
}

function postHeartbeat(url, key, beat) {
  return new Promise((resolve) => {
    let u;
    try { u = new URL(url + "/api/heartbeats"); } catch { return resolve(); }
    const lib = u.protocol === "https:" ? https : http;
    const data = JSON.stringify([beat]);
    const req = lib.request(u, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "Content-Length": Buffer.byteLength(data),
        "X-Api-Key": key,
      },
      rejectUnauthorized: false, // certificati self-signed aziendali
      timeout: REQUEST_TIMEOUT_MS,
    }, (res) => { res.resume(); res.on("end", resolve); });
    req.on("error", resolve);
    req.on("timeout", () => { req.destroy(); resolve(); });
    req.write(data);
    req.end();
  });
}

(async () => {
  const { url, key } = loadConfig();
  if (!url || !key) return;

  let input = {};
  try { input = JSON.parse(readStdin() || "{}"); } catch { /* stdin vuoto */ }
  const cwd = input.cwd || process.cwd();

  const repo = normalizeRepo(git(cwd, "config --get remote.origin.url"));
  const branch = git(cwd, "rev-parse --abbrev-ref HEAD");
  const project = path.basename(cwd);

  if (isThrottled(repo || cwd)) return;

  await postHeartbeat(url, key, {
    ts: Date.now() / 1000,
    project,
    repo,
    branch,
    file: "",
    language: "",
    editor: "claude-code",
    issue: "",
  });
})().catch(() => {}).finally(() => process.exit(0));
