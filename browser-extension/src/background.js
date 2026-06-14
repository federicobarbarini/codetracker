/*
 * CodeTracker Web — service worker (Manifest V3, Chrome + Firefox).
 *
 * Invia "heartbeat" al server CodeTracker mentre l'utente è attivo su uno dei
 * siti configurati lato server (GET /api/tracked-sites). Per i siti di tipo
 * "github" estrae da URL il repo e il numero di issue/PR, così il tempo di
 * browsing viene attribuito alla issue nel report del server.
 *
 * Il worker MV3 può essere sospeso fra un evento e l'altro: tutto lo stato
 * (coda heartbeat, configurazione, ultimo invio) vive in storage.local e viene
 * riletto a ogni "tick". Un alarm periodico garantisce che la presenza
 * prolungata su una pagina venga registrata anche senza interazione.
 */

// API cross-browser: Firefox espone "browser" (promise), Chrome "chrome"
// (in MV3 le API usate qui restituiscono già Promise).
const ext = (typeof browser !== "undefined") ? browser : chrome;

const TICK_MINUTES = 1;          // frequenza dell'alarm di heartbeat
const SITES_MINUTES = 30;        // refresh della lista siti dal server
const THROTTLE_SECONDS = 45;     // min. fra due heartbeat per la stessa pagina
const IDLE_SECONDS = 60;         // inattività oltre la quale non si traccia

// Sottopercorsi di github.com che identificano una pagina "dentro" un repo
// (per non scambiare github.com/settings, /notifications, ecc. per un repo).
const GH_REPO_SUBPATHS = new Set([
  "issues", "pull", "pulls", "tree", "blob", "commits", "commit", "actions",
  "wiki", "projects", "milestones", "blame", "releases", "branches",
  "compare", "discussions", "graphs", "pulse", "security",
]);

// ----------------------------------------------------------- storage helpers

async function load(keys) {
  return ext.storage.local.get(keys);
}
async function save(obj) {
  return ext.storage.local.set(obj);
}

async function getConfig() {
  const { serverUrl, apiKey } = await load(["serverUrl", "apiKey"]);
  return {
    url: (serverUrl || "").replace(/\/+$/, ""),
    key: apiKey || "",
  };
}

// ----------------------------------------------------------- HTTP

async function apiGet(path) {
  const { url, key } = await getConfig();
  if (!url || !key) return null;
  try {
    const r = await fetch(url + path, { headers: { "X-Api-Key": key } });
    return r.ok ? r.json() : null;
  } catch {
    return null;
  }
}

async function apiPost(path, body) {
  const { url, key } = await getConfig();
  if (!url || !key) return null;
  try {
    const r = await fetch(url + path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Api-Key": key },
      body: JSON.stringify(body),
    });
    return r.ok ? r.json() : null;
  } catch {
    return null; // offline: la coda verrà ritentata al tick successivo
  }
}

// ----------------------------------------------------------- siti tracciati

async function refreshSites() {
  const res = await apiGet("/api/tracked-sites");
  if (res && Array.isArray(res.sites)) await save({ sites: res.sites });
}

async function getSites() {
  const { sites } = await load(["sites"]);
  return Array.isArray(sites) ? sites : [];
}

function matchSite(hostname, sites) {
  return sites.find(
    (s) => hostname === s.domain || hostname.endsWith("." + s.domain)
  ) || null;
}

// ----------------------------------------------------------- GitHub

function githubInfo(u) {
  const seg = u.pathname.split("/").filter(Boolean);
  if (seg.length < 2) return { repo: "", issue: "" };
  // Oltre il 2° segmento dev'esserci un sottopercorso "da repo", altrimenti
  // è una sezione del sito (settings, orgs, marketplace, ...): niente repo.
  if (seg.length > 2 && !GH_REPO_SUBPATHS.has(seg[2])) return { repo: "", issue: "" };
  const repo = seg[0] + "/" + seg[1];
  let issue = "";
  if (seg.length >= 4 && (seg[2] === "issues" || seg[2] === "pull") && /^\d+$/.test(seg[3]))
    issue = seg[3];
  return { repo, issue };
}

function makeBeat(tabUrl, site) {
  let u;
  try { u = new URL(tabUrl); } catch { return null; }
  let repo = "", issue = "";
  if (site.type === "github") {
    const g = githubInfo(u);
    repo = g.repo;
    issue = g.issue;
  }
  return {
    ts: Date.now() / 1000,
    project: site.label || site.domain,
    repo,
    branch: "",
    file: u.pathname,
    language: site.type || "",
    editor: "browser",
    issue,
  };
}

// ----------------------------------------------------------- attività

// Vero solo se c'è una finestra a fuoco e l'utente non è inattivo: evitiamo di
// contare il tempo a schermo bloccato o con il browser in background.
async function userIsActive() {
  try {
    const win = await ext.windows.getLastFocused();
    if (!win || !win.focused) return false;
    const state = await ext.idle.queryState(IDLE_SECONDS);
    return state === "active";
  } catch {
    return false;
  }
}

async function activeTabUrl() {
  try {
    const tabs = await ext.tabs.query({ active: true, lastFocusedWindow: true });
    return tabs && tabs[0] ? tabs[0].url || "" : "";
  } catch {
    return "";
  }
}

// ----------------------------------------------------------- coda heartbeat

async function enqueue(beat) {
  const now = beat.ts;
  const beatKey = `${beat.editor}|${beat.project}|${beat.repo}|${beat.issue}|${beat.file}`;
  const { queue, lastBeat } = await load(["queue", "lastBeat"]);
  if (lastBeat && lastBeat.key === beatKey && now - lastBeat.ts < THROTTLE_SECONDS) {
    return; // stessa pagina troppo di recente: throttle
  }
  const q = Array.isArray(queue) ? queue : [];
  q.push(beat);
  await save({ queue: q, lastBeat: { key: beatKey, ts: now } });
}

async function flush() {
  const { queue } = await load(["queue"]);
  const q = Array.isArray(queue) ? queue : [];
  if (!q.length) return;
  // Svuota subito la coda persistita, così nuovi eventi non vengono persi
  // durante l'invio; in caso di errore la rimettiamo davanti a quella nuova.
  await save({ queue: [] });
  const ok = await apiPost("/api/heartbeats", q);
  if (!ok) {
    const { queue: fresh } = await load(["queue"]);
    await save({ queue: q.concat(Array.isArray(fresh) ? fresh : []) });
  }
}

// ----------------------------------------------------------- tick

async function tick() {
  const { url, key } = await getConfig();
  if (!url || !key) return; // non configurato: nessun tracking

  if (await userIsActive()) {
    let sites = await getSites();
    if (!sites.length) { await refreshSites(); sites = await getSites(); }
    const tabUrl = await activeTabUrl();
    if (tabUrl) {
      let host = "";
      try { host = new URL(tabUrl).hostname; } catch { /* url interno */ }
      const site = host ? matchSite(host, sites) : null;
      if (site) {
        const beat = makeBeat(tabUrl, site);
        if (beat) await enqueue(beat);
      }
    }
  }
  await flush(); // drena anche la coda offline accumulata
}

// ----------------------------------------------------------- eventi

function ensureAlarms() {
  ext.alarms.create("tick", { periodInMinutes: TICK_MINUTES });
  ext.alarms.create("sites", { periodInMinutes: SITES_MINUTES });
}

ext.runtime.onInstalled.addListener(() => { ensureAlarms(); refreshSites(); });
ext.runtime.onStartup.addListener(() => { ensureAlarms(); refreshSites(); });

ext.alarms.onAlarm.addListener((a) => {
  if (a.name === "tick") tick();
  else if (a.name === "sites") refreshSites();
});

// Heartbeat immediato anche al cambio di scheda / navigazione / fuoco, così
// le visite brevi vengono registrate senza attendere l'alarm.
ext.tabs.onActivated.addListener(() => tick());
ext.tabs.onUpdated.addListener((_id, info) => { if (info.status === "complete") tick(); });
ext.windows.onFocusChanged.addListener(() => tick());

// All'avvio del worker assicura gli alarm (onStartup non scatta sempre) e
// aggiorna la lista siti se mancante.
ensureAlarms();
getSites().then((s) => { if (!s.length) refreshSites(); });
