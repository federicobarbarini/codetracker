# CodeTracker

Sistema completo di time tracking per team di sviluppo, con durata di
sviluppo calcolata **per ogni commit Git**. Più client che inviano dati a un
server centrale:

```
┌─────────────────┐     heartbeats + commit     ┌──────────────────┐
│  VS Code ext.   │ ──────────────────────────► │                  │
└─────────────────┘        (HTTP, API key)      │  Server centrale │──► SQL Server
┌─────────────────┐                             │  ASP.NET :8443   │
│ Visual Studio   │ ──────────────────────────► │  + dashboard web │
│ ext. (VSIX)     │                             └──────────────────┘
└─────────────────┘                                      ▲
┌─────────────────┐   tempo sui siti + issue GitHub      │
│ Browser ext.    │ ─────────────────────────────────────┤
│ (Chrome/Firefox)│   ◄── lista siti da tracciare (GET /api/tracked-sites)
└─────────────────┘                                      │
┌─────────────────┐   tempo delle sessioni di prompt     │
│ Claude Code     │ ─────────────────────────────────────┘
│ (hook terminale)│
└─────────────────┘
```

**Come funziona.** Le estensioni inviano un "heartbeat" (timestamp, progetto,
repo, branch, file, linguaggio) quando rilevano attività nell'editor, con
throttling di 2 minuti per file. Quando rilevano un nuovo commit, lo
segnalano al server, che attribuisce al commit tutti gli heartbeat non ancora
assegnati di quell'utente/repo/branch e ne calcola la durata con l'algoritmo
a timeout in stile WakaTime (i gap > 15 minuti non vengono conteggiati).
I dati restano interamente sul vostro server.

---

## 1. Server centrale (`server-aspnet/`)

Server in C# (.NET 8, minimal API) su **Microsoft SQL Server**, con **HTTPS** e
**log applicativo nel database** azzerato mensilmente. Tutto si configura in
`appsettings.json`. Espone la dashboard web e le API usate dalle estensioni.

- Dashboard web: `https://server:8443/` (login con la propria API key)
- API principali (header `X-Api-Key` obbligatorio):
  - `POST /api/heartbeats` — batch di heartbeat
  - `POST /api/commits` — segnala un commit, ritorna la durata calcolata
  - `GET /api/report/commits?days=30&repo=...&user_name=...` — commit con durate di tutto il team
  - `GET /api/report/issues?days=30` — tempo per issue, distinto in *coding* (commit) e *browsing* (estensione web)
  - `GET /api/report/summary?days=7` — totali per utente e progetto
  - `GET /api/today` — totale odierno (usato dalla status bar)
  - `GET /api/tracked-sites` — lista dei siti che l'estensione browser deve tracciare

Preparazione del database (una volta sola, da SSMS o sqlcmd):

```sql
CREATE DATABASE CodeTracker;
CREATE LOGIN codetracker WITH PASSWORD = 'UnaPasswordRobusta!';
USE CodeTracker;
CREATE USER codetracker FOR LOGIN codetracker;
ALTER ROLE db_owner ADD MEMBER codetracker;  -- o permessi più granulari
```

Le tabelle (`users`, `heartbeats`, `commits`, `server_log`) vengono create
automaticamente al primo avvio.

Configurazione in `appsettings.json`:

- `ConnectionStrings:Default` — stringa di connessione (SQL auth o
  Integrated Security).
- `Kestrel:Endpoints:Https` — URL e certificato PFX. Per un certificato di
  sviluppo: `dotnet dev-certs https -ep codetracker.pfx -p <password>`;
  in produzione usate un certificato aziendale. Se non vi serve l'endpoint
  HTTP in chiaro, rimuovete la voce `Http`.
- `DbLog` — log nella tabella `dbo.server_log`: `Enabled`, `MinimumLevel`,
  `MonthlyReset` (azzeramento mensile), `ResetDayOfMonth` (giorno in cui
  scatta), `FlushSeconds` (frequenza di scrittura del buffer).
- `TrackedSites` — siti tracciati dall'estensione browser, comunicati ai
  client via `GET /api/tracked-sites`. Ogni voce ha `domain` (i sottodomini
  sono inclusi), `type` (`github` per il linking issue/PR dall'URL, `plain`
  per il solo conteggio del tempo) e `label` (nome mostrato come "progetto").
  Aggiungere/togliere un sito qui e riavviare il server lo abilita/disabilita
  su tutte le estensioni installate.

Avvio:

```bash
cd server-aspnet
dotnet run -- add-user "Mario Rossi"   # crea un dev e stampa la API key
dotnet run -- list-users
dotnet run                             # HTTPS su :8443 (+ HTTP :8077)
```

Per il deploy: `dotnet publish -c Release` e avviate l'eseguibile come
servizio (systemd o Windows Service). Nelle estensioni impostate l'URL
`https://server:8443`; con certificati self-signed i client devono fidarsi
del certificato (installatelo tra le CA attendibili delle macchine dev).

## 2. Estensione VS Code (`vscode-extension/`)

È già compilata e impacchettata: installate `codetracker-1.1.0.vsix` con
*Extensions → ⋯ → Install from VSIX*, oppure:

```bash
code --install-extension codetracker-1.1.0.vsix
```

Poi nelle impostazioni (`Ctrl+,`, cercare "codetracker"):

- `codetracker.serverUrl` → `http://server:8077`
- `codetracker.apiKey` → la API key personale del dev
- `codetracker.trackWindowFocusTime` (default **attivo**) → conta anche il
  tempo in cui la finestra di VS Code è a fuoco, non solo l'editing dei file:
  include così la chat di Copilot/AI, la lettura e la navigazione. Disattivalo
  per tornare al solo conteggio delle modifiche ai file.

La status bar mostra il tempo di coding di oggi; il comando
*CodeTracker: apri il cruscotto del team* apre la dashboard. I commit
vengono rilevati tramite l'estensione Git integrata di VS Code.

Per ricompilare da sorgente: `npm install && npm run compile`, poi
`npx vsce package`.

## 3. Estensione Visual Studio (`vs-extension/`)

Sorgente completo C# (VSIX per Visual Studio 2022, .NET Framework 4.7.2).
**Va compilata su Windows**: aprite `CodeTracker.VS.csproj` in Visual Studio
con il workload *Visual Studio extension development* installato e fate la
build in Release → ottenete `bin/Release/CodeTracker.VS.vsix` da distribuire
al team (doppio clic per installare).

Configurazione per ogni dev, file `%APPDATA%\CodeTracker\config.json`:

```json
{ "serverUrl": "http://server:8077", "apiKey": "ct_xxxxxxxx" }
```

I commit vengono rilevati osservando il reflog (`.git/logs/HEAD`), quindi
funziona con qualsiasi client git (riga di comando, Team Explorer, ecc.).

## 4. Estensione browser (`browser-extension/`) — Chrome e Firefox

Estensione **Manifest V3** unica per Chrome e Firefox (109+). Traccia il tempo
trascorso sui siti configurati lato server (`TrackedSites` in `appsettings.json`,
scaricati via `GET /api/tracked-sites`) e, sui siti di tipo `github`, collega il
tempo alle issue/PR leggendo l'URL (`github.com/owner/repo/issues/123` →
repo `owner/repo`, issue `123`). Il tempo di *browsing* compare nel report per
issue accanto al tempo di *coding* dei commit (vedi sezione "Tempo per issue"
della dashboard).

Come funziona: un service worker invia un heartbeat circa ogni minuto mentre la
finestra del browser è a fuoco e l'utente è attivo (oltre 60 s di inattività il
tracking si ferma), oltre che al cambio di scheda/navigazione. Gli heartbeat
vengono accodati e reinviati se il server è momentaneamente irraggiungibile.
Non è installato alcun *content script*: l'estensione legge solo l'URL della
scheda attiva, mai il contenuto delle pagine.

Installazione in sviluppo:

- **Chrome/Edge**: `chrome://extensions` → *Modalità sviluppatore* → *Carica
  estensione non pacchettizzata* → seleziona la cartella `browser-extension/`.
- **Firefox**: `about:debugging#/runtime/this-firefox` → *Carica componente
  aggiuntivo temporaneo* → seleziona `browser-extension/manifest.json`.

Configurazione (icona dell'estensione → *Impostazioni*):

- *URL del server* → es. `https://server:8443`
- *API key* → la stessa API key personale usata dall'estensione VS Code

Il pulsante *Salva e verifica* controlla la connessione e mostra l'elenco dei
siti tracciati ricevuto dal server. Il popup mostra il tempo tracciato oggi.

## 5. Tracciare Claude Code da terminale (`claude-code-hook/`)

Claude Code usato nel terminale (anche dentro VS Code) non viene visto né
dall'estensione editor (che osserva solo gli eventi dell'editor) né da quella
browser. Per tracciarlo si usano gli **hook di Claude Code**: ad ogni
`UserPromptSubmit`, `PostToolUse` e `Stop` viene lanciato `heartbeat.js`, che
ricava repo/branch dalla cartella corrente via git e invia un heartbeat con
`editor: "claude-code"`. Non essendo `browser`, il server lo attribuisce al
commit/issue come normale tempo di sviluppo, sommandosi senza doppi conteggi
agli heartbeat dell'editor (la durata è basata sull'arco temporale, non sul
numero di heartbeat). Un throttle di 2 minuti per repo evita righe ridondanti.

Installazione su un PC (richiede Node.js e git nel PATH):

```bat
cd claude-code-hook
install-hook.bat "http://server/CodeTracker" "ct_la-tua-api-key"
```

L'installer (`install-hook.bat` → `install.js`) è idempotente e:

- copia `heartbeat.js` in `%APPDATA%\CodeTracker\` (posizione stabile,
  indipendente dal percorso del repo);
- salva `serverUrl` e `apiKey` in `%APPDATA%\CodeTracker\config.json` (lo
  stesso file usato dall'estensione Visual Studio);
- registra i tre hook in `%USERPROFILE%\.claude\settings.json` senza toccare le
  altre impostazioni e senza duplicarli se già presenti.

Senza argomenti, `install-hook.bat` chiede URL e API key in modo interattivo.
Dopo l'installazione, riavvia Claude Code (o apri una volta `/hooks`) per
attivare il tracking.

## Note e limiti

- La durata per commit è una stima dell'attività *nell'editor*. Con
  `codetracker.trackWindowFocusTime` attivo (default) include anche il tempo a
  finestra di VS Code a fuoco (chat AI, lettura); non include comunque ricerche
  nel browser, riunioni, design. Nota: la modalità a finestra conta il tempo in
  primo piano anche se non stai digitando, quindi può includere brevi pause con
  la finestra ancora a fuoco.
- Il primo commit dopo l'installazione assorbe tutto il tempo tracciato
  fino a quel momento sul branch.
- Se un dev lavora offline, gli heartbeat restano in coda e vengono
  reinviati appena il server torna raggiungibile (entro la sessione).
- Privacy: vengono inviati solo percorsi relativi dei file e metadati,
  mai il contenuto del codice.
