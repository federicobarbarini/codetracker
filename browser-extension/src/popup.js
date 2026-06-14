const ext = (typeof browser !== "undefined") ? browser : chrome;
const $ = (id) => document.getElementById(id);

async function init() {
  const { serverUrl, apiKey, sites } = await ext.storage.local.get(["serverUrl", "apiKey", "sites"]);
  const url = (serverUrl || "").replace(/\/+$/, "");

  $("sites").textContent = (sites && sites.length)
    ? `${sites.length} siti tracciati`
    : "";

  $("dash").addEventListener("click", () => {
    ext.tabs.create({ url: url || "http://localhost:8077" });
  });
  $("opts").addEventListener("click", () => ext.runtime.openOptionsPage());

  if (!url || !apiKey) {
    $("state").textContent = "non configurato — apri le impostazioni";
    return;
  }

  try {
    const r = await fetch(url + "/api/today", { headers: { "X-Api-Key": apiKey } });
    if (r.ok) {
      const t = await r.json();
      $("time").textContent = t.text || "0h 0m";
      $("dot").className = "dot on";
      $("state").innerHTML = "attivo";
    } else {
      $("state").textContent = `API key rifiutata (HTTP ${r.status})`;
    }
  } catch {
    $("state").textContent = "server non raggiungibile";
  }
}

init();
