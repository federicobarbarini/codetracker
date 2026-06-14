const ext = (typeof browser !== "undefined") ? browser : chrome;
const $ = (id) => document.getElementById(id);

function setStatus(msg, cls) {
  const el = $("status");
  el.textContent = msg;
  el.className = cls || "";
}

function renderSites(sites) {
  $("sites").innerHTML = (sites && sites.length)
    ? sites.map((s) =>
        `<div class="site"><span class="dom">${s.domain}</span> ` +
        `<span class="type">— ${s.label || ""} (${s.type})</span></div>`).join("")
    : '<span class="site type">Nessun sito (verifica server e API key)</span>';
}

async function load() {
  const { serverUrl, apiKey, sites } = await ext.storage.local.get(["serverUrl", "apiKey", "sites"]);
  $("serverUrl").value = serverUrl || "";
  $("apiKey").value = apiKey || "";
  renderSites(sites);
}

async function saveAndVerify() {
  const url = $("serverUrl").value.trim().replace(/\/+$/, "");
  const key = $("apiKey").value.trim();
  await ext.storage.local.set({ serverUrl: url, apiKey: key });
  if (!url || !key) { setStatus("Inserisci URL e API key.", "err"); return; }

  setStatus("Verifica in corso…", "");
  try {
    const me = await fetch(url + "/api/me", { headers: { "X-Api-Key": key } });
    if (!me.ok) { setStatus(`Connesso ma API key rifiutata (HTTP ${me.status}).`, "err"); return; }
    const who = await me.json();

    const sr = await fetch(url + "/api/tracked-sites", { headers: { "X-Api-Key": key } });
    const sites = sr.ok ? (await sr.json()).sites : [];
    await ext.storage.local.set({ sites });
    renderSites(sites);
    setStatus(`Connesso come ${who.name}. ${sites.length} siti tracciati.`, "ok");
  } catch (e) {
    setStatus("Server non raggiungibile: controlla l'URL (e il certificato se HTTPS).", "err");
  }
}

$("save").addEventListener("click", saveAndVerify);
load();
