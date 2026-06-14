import * as vscode from "vscode";
import * as log from "./log";

/**
 * CodeTracker — estensione VS Code.
 *
 * 1. Ascolta l'attività dell'editor (digitazione, cambio file, salvataggio)
 *    e invia "heartbeat" al server centrale, con throttling per file.
 * 2. Osserva i repository tramite l'API dell'estensione Git integrata:
 *    quando l'HEAD cambia (nuovo commit), segnala il commit al server,
 *    che gli attribuisce il tempo accumulato.
 * 3. Mostra il totale di oggi nella status bar.
 */

interface Heartbeat {
  ts: number;
  project: string;
  repo: string;
  branch: string;
  file: string;
  language: string;
  editor: string;
}

let queue: Heartbeat[] = [];
let lastBeat: { file: string; ts: number } = { file: "", ts: 0 };
let statusBar: vscode.StatusBarItem;
let lastCommitByRepo = new Map<string, string>();

function cfg() {
  const c = vscode.workspace.getConfiguration("codetracker");
  return {
    url: (c.get<string>("serverUrl") || "").replace(/\/$/, ""),
    key: c.get<string>("apiKey") || "",
    interval: (c.get<number>("heartbeatIntervalSeconds") || 120) * 1000,
    logLevel: c.get<string>("logLevel") || "Info",
    trackWindow: c.get<boolean>("trackWindowFocusTime") ?? true,
    windowInterval: (c.get<number>("windowActivityIntervalSeconds") || 120) * 1000,
  };
}

async function post(path: string, body: unknown): Promise<any> {
  const { url, key } = cfg();
  if (!url || !key) {
    log.warn(`POST ${path} saltata: serverUrl o apiKey non configurati`);
    return null;
  }
  try {
    const r = await fetch(url + path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Api-Key": key },
      body: JSON.stringify(body),
    });
    if (!r.ok) {
      log.error(`POST ${url}${path} → HTTP ${r.status} ${r.statusText}`);
      return null;
    }
    log.debug(`POST ${path} → ${r.status} OK`);
    return r.json();
  } catch (e) {
    log.error(`POST ${url}${path} fallita`, e);
    return null; // offline: gli heartbeat in coda verranno ritentati al flush successivo
  }
}

async function get(path: string): Promise<any> {
  const { url, key } = cfg();
  if (!url || !key) return null;
  try {
    const r = await fetch(url + path, { headers: { "X-Api-Key": key } });
    return r.ok ? r.json() : null;
  } catch {
    return null;
  }
}

// ----------------------------------------------------------- git helpers

function gitApi(): any | null {
  const ext = vscode.extensions.getExtension("vscode.git");
  return ext?.exports?.getAPI ? ext.exports.getAPI(1) : null;
}

function repoInfoFor(uri: vscode.Uri): { repo: string; branch: string } {
  const api = gitApi();
  if (api) {
    for (const r of api.repositories) {
      if (uri.fsPath.startsWith(r.rootUri.fsPath)) {
        const remote = r.state.remotes?.[0]?.fetchUrl || r.rootUri.fsPath;
        return {
          repo: normalizeRepo(remote),
          branch: r.state.HEAD?.name || "",
        };
      }
    }
  }
  return { repo: "", branch: "" };
}

function normalizeRepo(remote: string): string {
  // git@github.com:team/demo.git -> team/demo ; https://github.com/team/demo.git -> team/demo
  return remote
    .replace(/^git@[^:]+:/, "")
    .replace(/^https?:\/\/[^/]+\//, "")
    .replace(/\.git$/, "")
    .replace(/\\/g, "/");
}

// ----------------------------------------------------------- heartbeats

function onActivity(doc: vscode.TextDocument | undefined) {
  if (!doc || doc.uri.scheme !== "file") return;
  const now = Date.now();
  const { interval } = cfg();
  if (doc.fileName === lastBeat.file && now - lastBeat.ts < interval) return;
  lastBeat = { file: doc.fileName, ts: now };

  const ws = vscode.workspace.getWorkspaceFolder(doc.uri);
  const { repo, branch } = repoInfoFor(doc.uri);
  queue.push({
    ts: now / 1000,
    project: ws?.name || "",
    repo,
    branch,
    file: vscode.workspace.asRelativePath(doc.uri),
    language: doc.languageId,
    editor: "vscode",
  });
  log.debug(`Heartbeat accodato: ${vscode.workspace.asRelativePath(doc.uri)} (repo='${repo}', branch='${branch}'), coda=${queue.length}`);
}

// Contesto corrente per gli heartbeat "a tempo": preferisce il file aperto
// nell'editor attivo; se non c'è (es. sei sul pannello di chat AI, sul
// terminale o su una webview) ricade sulla prima cartella del workspace, così
// il tempo viene comunque attribuito al progetto/repo giusto.
function currentContext() {
  const ed = vscode.window.activeTextEditor;
  if (ed && ed.document.uri.scheme === "file") {
    const ws = vscode.workspace.getWorkspaceFolder(ed.document.uri);
    const { repo, branch } = repoInfoFor(ed.document.uri);
    return {
      project: ws?.name || "",
      repo, branch,
      file: vscode.workspace.asRelativePath(ed.document.uri),
      language: ed.document.languageId,
    };
  }
  const folder = vscode.workspace.workspaceFolders?.[0];
  if (folder) {
    const { repo, branch } = repoInfoFor(folder.uri);
    return { project: folder.name, repo, branch, file: "", language: "" };
  }
  return { project: "", repo: "", branch: "", file: "", language: "" };
}

// Heartbeat periodico mentre la finestra dell'editor è a fuoco: cattura anche
// il tempo che non produce modifiche ai file (chat di Copilot/AI, lettura,
// navigazione). Disattivabile con codetracker.trackWindowFocusTime.
function onWindowTick() {
  if (!cfg().trackWindow) return;
  if (!vscode.window.state.focused) return;
  const ctx = currentContext();
  queue.push({ ts: Date.now() / 1000, ...ctx, editor: "vscode" });
  log.debug(`Heartbeat finestra (a fuoco): repo='${ctx.repo}', file='${ctx.file || "(nessun file)"}', coda=${queue.length}`);
}

async function flush() {
  if (!queue.length) return;
  const batch = queue;
  queue = [];
  log.debug(`Flush di ${batch.length} heartbeat verso il server...`);
  const ok = await post("/api/heartbeats", batch);
  if (!ok) {
    queue = batch.concat(queue); // ritenta più tardi
    log.warn(`Flush fallito: ${batch.length} heartbeat rimessi in coda`);
  } else {
    log.info(`Inviati ${batch.length} heartbeat`);
  }
}

// ----------------------------------------------------------- commit detection

function watchCommits(context: vscode.ExtensionContext) {
  const api = gitApi();
  if (!api) {
    log.warn("API Git non disponibile: commit non rilevabili");
    return;
  }

  const hook = (r: any) => {
    const repoKey = r.rootUri.fsPath;
    lastCommitByRepo.set(repoKey, r.state.HEAD?.commit || "");
    context.subscriptions.push(
      r.state.onDidChange(async () => {
        const head = r.state.HEAD?.commit || "";
        const prev = lastCommitByRepo.get(repoKey);
        if (!head || head === prev) return;
        lastCommitByRepo.set(repoKey, head);
        if (!prev) return; // primo rilevamento, non è un nuovo commit
        let message = "";
        try {
          message = (await r.getCommit(head))?.message?.split("\n")[0] || "";
        } catch { /* commit non ancora leggibile */ }
        const remote = r.state.remotes?.[0]?.fetchUrl || r.rootUri.fsPath;
        const repoName = normalizeRepo(remote);
        const branchName = r.state.HEAD?.name || "";
        log.info(`Invio commit al server: ${head.slice(0, 8)} su ${repoName} (${branchName}) "${message}"`);
        const res = await post("/api/commits", {
          repo: repoName,
          branch: branchName,
          hash: head,
          message,
          ts: Date.now() / 1000,
        });
        if (res) log.info(`Commit ${head.slice(0, 8)} registrato dal server`);
        refreshStatusBar();
      })
    );
  };

  api.repositories.forEach(hook);
  context.subscriptions.push(api.onDidOpenRepository(hook));
}

// ----------------------------------------------------------- status bar

async function refreshStatusBar() {
  const today = await get("/api/today");
  statusBar.text = today ? `$(watch) ${today.text}` : "$(watch) CodeTracker";
  statusBar.tooltip = "CodeTracker — tempo di coding di oggi";
  statusBar.show();
}

// ----------------------------------------------------------- activate

export function activate(context: vscode.ExtensionContext) {
  log.setLevelFromString(cfg().logLevel);
  log.info(`=== CodeTracker (VS Code) in avvio === log: ${log.filePath}`);

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(e => {
      if (e.affectsConfiguration("codetracker.logLevel")) {
        log.setLevelFromString(cfg().logLevel);
        log.info(`Livello di log impostato a ${cfg().logLevel}`);
      }
    })
  );

  statusBar = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Right, 100);
  statusBar.command = "codetracker.openDashboard";
  context.subscriptions.push(statusBar);

  context.subscriptions.push(
    vscode.workspace.onDidChangeTextDocument(e => onActivity(e.document)),
    vscode.workspace.onDidSaveTextDocument(d => onActivity(d)),
    vscode.window.onDidChangeActiveTextEditor(e => onActivity(e?.document)),
    vscode.commands.registerCommand("codetracker.openDashboard", () =>
      vscode.env.openExternal(vscode.Uri.parse(cfg().url || "http://localhost:8077"))
    )
  );

  const flushTimer = setInterval(flush, 30_000);
  const statusTimer = setInterval(refreshStatusBar, 5 * 60_000);
  const windowTimer = setInterval(onWindowTick, cfg().windowInterval);
  context.subscriptions.push({ dispose: () => { clearInterval(flushTimer); clearInterval(statusTimer); clearInterval(windowTimer); } });

  watchCommits(context);
  refreshStatusBar();

  if (!cfg().key) {
    log.warn("apiKey non configurata: il tracking è disattivato");
    vscode.window.showInformationMessage(
      "CodeTracker: imposta codetracker.serverUrl e codetracker.apiKey nelle impostazioni per iniziare il tracking."
    );
  } else {
    log.info("Eventi editor agganciati, tracking attivo");
  }
}

export function deactivate() {
  log.info("CodeTracker in chiusura, flush finale");
  return flush();
}
