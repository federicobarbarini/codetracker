# CodeTracker Server ASP.NET — deploy sotto IIS (Windows)

Guida per pubblicare il server `server-aspnet` (.NET 8, minimal API) come
applicazione **IIS** su Windows, al posto dell'avvio diretto con `dotnet run`
o come servizio. IIS fa da reverse proxy / host gestendo binding, porte,
certificato HTTPS e avvio automatico del processo .NET tramite il modulo
**ASP.NET Core Module (ANCM)**.

> In sintesi: si installa l'Hosting Bundle, si pubblica l'app in una cartella,
> si crea un Application Pool *No Managed Code* e un sito/applicazione che punta
> a quella cartella. Il `web.config` con il modulo ANCM viene generato
> automaticamente dalla pubblicazione.

---

## 1. Prerequisiti sul server

1. **Ruolo IIS** attivo (Server Manager → *Web Server (IIS)*, oppure
   *Pannello di controllo → Funzionalità di Windows → Internet Information
   Services*). Sono sufficienti i componenti base di IIS più *Gestione IIS*.

2. **.NET 8 Hosting Bundle** — è il pacchetto che installa il runtime ASP.NET
   Core **e** il modulo ANCM dentro IIS. **Non** basta il solo runtime .NET.

   Download: <https://dotnet.microsoft.com/download/dotnet/8.0> → *ASP.NET Core
   Runtime → Hosting Bundle*.

   Dopo l'installazione riavviare IIS per caricare il modulo:

   ```powershell
   net stop was /y
   net start w3svc
   ```

   Verifica che il modulo sia registrato:

   ```powershell
   & "$env:windir\system32\inetsrv\appcmd.exe" list modules | Select-String AspNetCoreModuleV2
   ```

---

## 2. Pubblicazione dell'applicazione

Dalla cartella del progetto (`server-aspnet/`), su una macchina con l'SDK .NET 8:

```powershell
dotnet publish -c Release -o C:\inetpub\wwwroot\CodeTracker
```

La cartella `C:\inetpub\wwwroot\CodeTracker` conterrà `CodeTracker.Server.dll`,
`appsettings.json`, `index.html` e un **`web.config`** generato
automaticamente con la configurazione del modulo ANCM (hosting *in-process*).

Copiate quella cartella sul server IIS (oppure pubblicate direttamente lì).

---

## 3. Configurazione `appsettings.json` per IIS

Aprite `C:\inetpub\wwwroot\CodeTracker\appsettings.json`:

- **`ConnectionStrings:Default`** — impostate la stringa di connessione al
  vostro SQL Server. Vedi la nota sui permessi al §6.

- **Sezione `Kestrel:Endpoints`** — **viene ignorata** sotto IIS in *in-process*:
  porte, URL e certificato HTTPS si configurano a livello di **binding del sito
  IIS** (§4 e §5), non qui. Potete lasciarla com'è (è innocua) o svuotarla per
  evitare confusione.

- `DbLog` — invariato: il log applicativo continua a finire nella tabella
  `dbo.server_log`.

---

## 4. Creazione del sito in IIS

Con **Gestione IIS** (`inetmgr`):

1. **Application Pool** — *Pool di applicazioni → Aggiungi*:
   - Nome: `CodeTracker`
   - **Versione runtime .NET CLR: `Nessun codice gestito`** (l'app .NET gira in
     un processo a parte avviato da ANCM, non nel CLR di IIS).
   - Pipeline: *Integrata*.

2. **Sito** (o applicazione sotto il *Default Web Site*) — *Siti → Aggiungi sito*:
   - Nome: `CodeTracker`
   - Percorso fisico: `C:\inetpub\wwwroot\CodeTracker`
   - Pool di applicazioni: `CodeTracker`
   - Binding: vedi §5.

3. Assegnate all'identità del pool i permessi di **lettura** sulla cartella
   pubblicata (di default `IIS AppPool\CodeTracker`):

   ```powershell
   icacls C:\inetpub\CodeTracker /grant "IIS AppPool\CodeTracker:(OI)(CI)RX"
   ```

In alternativa, tutto da riga di comando con `appcmd`:

```powershell
$ic = "$env:windir\system32\inetsrv\appcmd.exe"
& $ic add apppool /name:CodeTracker /managedRuntimeVersion:""
& $ic add site /name:CodeTracker /physicalPath:"C:\inetpub\CodeTracker" /bindings:"http/*:8077:"
& $ic set app "CodeTracker/" /applicationPool:CodeTracker
```

---

## 5. Porte e HTTPS

Il binding del sito IIS sostituisce la sezione Kestrel.

- **HTTP** — aggiungete un binding `http` sulla porta desiderata (es. `8077`,
  come la config attuale).

- **HTTPS** — aggiungete un binding `https` sulla porta (es. `443` o `8443`) e
  selezionate un **certificato** dal repository certificati della macchina:
  - certificato aziendale o Let's Encrypt in produzione;
  - per test, un self-signed creato da IIS (*Certificati server → Crea
    certificato autofirmato*) o:
    ```powershell
    New-SelfSignedCertificate -DnsName "server.azienda.local" -CertStoreLocation "Cert:\LocalMachine\My"
    ```
  Con certificati self-signed, le macchine dei dev devono fidarsi del
  certificato (installatelo tra le *Autorità di certificazione radice
  attendibili*).

- Aprite la porta sul **firewall di Windows**:
  ```powershell
  New-NetFirewallRule -DisplayName "CodeTracker 8077" -Direction Inbound -Protocol TCP -LocalPort 8077 -Action Allow
  ```

Le tabelle del database vengono create automaticamente al primo avvio, quindi
la prima richiesta HTTP fa partire l'app e inizializza lo schema.

---

## 6. Accesso al database (identità del pool)

Il processo gira con l'identità dell'Application Pool. Due opzioni:

- **SQL Authentication** (più semplice): lasciate `User Id`/`Password` nella
  connection string. L'identità del pool è irrilevante per SQL.

- **Integrated Security (Windows)**: serve che l'identità del pool sia un
  account Windows abilitato su SQL Server. O cambiate l'identità del pool in un
  account di dominio dedicato (*Pool → Impostazioni avanzate → Identità*), o
  concedete l'accesso al login di macchina `IIS AppPool\CodeTracker`, e create
  il relativo `USER` nel database `CodeTracker` con i permessi necessari.

---

## 7. Creazione utenti / API key sotto IIS

I comandi CLI (`add-user`, `list-users`) **non** passano da IIS: si eseguono a
mano dalla cartella pubblicata invocando direttamente la DLL con il runtime
.NET. IIS resta il server web vero e proprio (avviato senza argomenti).

```powershell
cd C:\inetpub\CodeTracker
dotnet CodeTracker.Server.dll add-user "Mario Rossi"   # stampa la API key
dotnet CodeTracker.Server.dll list-users
```

(Usano la stessa `ConnectionStrings:Default` del sito, quindi scrivono sullo
stesso database.)

---

## 8. Verifica e troubleshooting

- Aprite `http://server:8077/` → deve comparire la dashboard (login con API key).
- Endpoint sotto `/api` (header `X-Api-Key` obbligatorio), incluso il nuovo
  `GET /api/report/issues?days=30` per i tempi di sviluppo per singola issue.

Se l'app non parte (errore **HTTP 500.30 / 500.31** dal modulo ANCM):

1. Controllate il log applicativo nella tabella `dbo.server_log`.
2. Abilitate temporaneamente lo **stdout log** nel `web.config` per vedere
   l'eccezione di avvio:
   ```xml
   <aspNetCore processPath="dotnet" arguments=".\CodeTracker.Server.dll"
               stdoutLogEnabled="true" stdoutLogFile=".\logs\stdout"
               hostingModel="inprocess" />
   ```
   Create la cartella `logs` (con permessi di scrittura per l'identità del
   pool), riproducete l'errore, leggete il file in `logs\stdout_*.log`, poi
   **ridisabilitate** `stdoutLogEnabled` (i file crescono indefinitamente).
3. Causa tipica: Hosting Bundle non installato / IIS non riavviato dopo
   l'installazione (vedi §1), oppure connection string errata.

---

## 9. Aggiornamenti

Per aggiornare il server: ripubblicate (`dotnet publish -c Release -o ...`)
sopra la cartella. ANCM rileva il file `app_offline.htm` per fermare l'app
durante la copia; in alternativa fermate il sito/pool prima di sovrascrivere i
file e riavviatelo dopo.
