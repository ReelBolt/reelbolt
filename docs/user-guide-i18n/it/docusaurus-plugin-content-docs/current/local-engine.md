---
title: Esegui ReelBolt sulla tua macchina
sidebar_position: 12.5
description: Installa e collega un runner desktop, installa la riga di comando e il motore locale, avvia il motore, scegli un target locale, esegui il lavoro sulla tua macchina, trova i file e scopri cosa non è disponibile in locale.
i18n_source_sha: 333b096ba034b82fb1fe18b0a38ce7e9a1126032
---

# Esegui ReelBolt sulla tua macchina {#run-reelbolt-on-your-own-machine}

Per il percorso breve (cosa scaricare, come controllarlo, come aprire l'editor locale) parti da [Esegui il motore locale, il runner e l'editor locale](local-editor.md).

Puoi tenere il lavoro sui media di ReelBolt su un computer che possiedi, senza rinunciare al servizio ospitato. Questa pagina copre entrambi i modi per farlo: un **runner desktop collegato**, che prende i passaggi pesanti sui media delle tue esecuzioni ospitate, e il **motore locale**, che tiene su disco un indice di progetti, l'analisi del girato, le timeline di montaggio e i render, e si pilota dalla riga di comando o da un client MCP.

## Due modi per lavorare in locale {#two-ways-to-work-locally}

| | Runner desktop collegato | Motore locale |
| --- | --- | --- |
| Cos'è | Una piccola app che collega il tuo computer a uno spazio di lavoro ReelBolt | Un programma autonomo che gestisce un proprio indice di progetti e file |
| Serve il servizio ospitato | Sì: l'esecuzione, i passaggi AI e la fatturazione restano su ReelBolt | No: funziona da solo, su `127.0.0.1` |
| Cosa gira lì | I passaggi sui media di un'esecuzione ospitata: render, compilazioni ed estrazione dell'analisi | Progetti, analisi del girato, timeline, render e gli strumenti MCP della timeline |
| Crediti ReelBolt | Nessuno per il lavoro fatto sulla macchina | In locale non viene addebitato nulla |
| Piattaforme | Windows (x64) e Linux (x64 o arm64); non macOS | Windows (solo x64) e Linux (x64, arm64, musl x64); nessun download per macOS |
| A cosa serve | Rendere le esecuzioni ospitate più economiche e veloci | Lavorare sul tuo girato e con i tuoi agenti, offline, senza la dashboard |

Puoi usare entrambi. Un runner collegato ha bisogno di uno spazio di lavoro e del servizio ospitato. Il motore locale ha bisogno di una cartella e della riga di comando o di un client MCP.

## Installa il runner desktop {#install-the-desktop-runner}

1. Scarica l'installer da [reelbolt.ai/runner](https://reelbolt.ai/runner), oppure dalle [release di ReelBolt](https://github.com/ReelBolt/reelbolt/releases).
2. Installalo: [Windows](runner/install-windows.md) o [Linux](runner/install-linux.md).
3. Se vuoi, verifica il download: [verificare un download](runner/verify-download.md).
4. Per i render video il computer ha bisogno di Docker (24 o successivo) o Podman (5 o successivo). Senza un container runtime il runner accetta comunque il lavoro sui media più leggero e comunica a ReelBolt che non può fare render.

Il runner non ascolta su nessuna porta. Fa solo connessioni in uscita.

## Collega il runner desktop {#pair-the-desktop-runner}

Il collegamento parte dalla macchina, non dalla dashboard.

1. Avvia il ReelBolt Runner. Mostra un codice breve, otto caratteri come `7HQD-4M2R`, e apre la pagina di approvazione con quel codice nell'indirizzo.
2. Nello spazio di lavoro, apri **Runner → Collega un dispositivo**, oppure digita il codice nella schermata **Collega un runner**.
3. Controlla che il codice corrisponda carattere per carattere a quello sulla macchina, scegli lo spazio di lavoro e approva. Puoi approvare nel tuo spazio di lavoro Personale o in un Team in cui sei Proprietario o Amministratore.
4. Tutti i Proprietari dello spazio di lavoro ricevono un'email sull'approvazione, così un errore si vede dopo.

Approva solo un codice mostrato su una macchina che possiedi. La procedura completa è in [Collega il Runner](runner/pairing.md). Per fermare una macchina in seguito, revocala in **Runner**; per usarla di nuovo, collegala da capo dalla macchina.

## Scegli dove gira il lavoro sui media {#choose-where-media-work-runs}

In **Spazio di lavoro → Impostazioni**, sotto **Dove gira il tuo lavoro**, un Proprietario o un Amministratore sceglie cosa fa il lavoro sui media quando una macchina collegata è disponibile:

- **Automatico** (predefinito) usa una macchina collegata quando ce n'è una online, altrimenti il passaggio gira su ReelBolt.
- **Non usare mai le mie macchine** usa sempre ReelBolt.
- **Preferisci le mie macchine** usa una macchina collegata quando è online e può prendere il passaggio, altrimenti lo esegue ReelBolt.
- **Solo le mie macchine** esegue il lavoro sui media solo sulle macchine collegate. Se nessuna è online e può prendere il passaggio, il passaggio fallisce con `NO_RUNNER_ONLINE` e l'esecuzione si ferma; non ripiega silenziosamente su ReelBolt.

Le chiamate ai modelli AI, la trascrizione, i sottotitoli, il tracciamento degli oggetti, il controllo dell'input e la fatturazione restano sempre su ReelBolt, qualunque scelta tu faccia. Le altre impostazioni del runner e i dettagli sulla privacy sono nella pagina [Runner desktop](account/desktop-runner.md).

## Installa la riga di comando e il motore locale {#install-the-command-line-and-the-local-engine}

Installa `reelbolt`, la riga di comando, con l'installer da una riga di [Installare la riga di comando](cli/install.md).

Il motore locale è un programma separato, `reelbolt-engine`. Scarica `reelbolt-engine_<versione>_<rid>.tar.gz` (`linux-x64`, `linux-arm64` o `linux-musl-x64`) oppure, su Windows x64, `reelbolt-engine_<versione>_win-x64.zip` (nella prima versione non c'è un motore per macOS) dalle [versioni del motore](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) (tag `engine/vX.Y.Z`), controllalo come descritto in [Esegui il motore locale, il runner e l'editor locale](local-editor.md#check-what-you-downloaded) e metti il programma nel tuo `PATH`, oppure tieni il suo percorso per il target che aggiungi qui sotto.

Per compilarlo tu, esegui questo nella cartella `inference/` dei sorgenti con l'SDK .NET 10:

```bash
cd inference
dotnet publish src/ReelBolt.Engine.Host -c Release -r linux-x64 --self-contained
```

Il risultato è un unico file, `reelbolt-engine`, in `src/ReelBolt.Engine.Host/bin/Release/net10.0/linux-x64/publish/`. Usa `linux-arm64` al posto di `linux-x64` per Arm.

Il motore ha bisogno di `ffmpeg` e `ffprobe` nel tuo `PATH`. Sottotitoli e titoli usano DejaVu Sans in `/usr/share/fonts/dejavu/DejaVuSans.ttf`, il percorso abituale su Linux. Su Windows il motore usa il font nella cartella `fonts` accanto al programma: vedi [i font su Windows](local-editor.md#windows-fonts). Controlla entrambi gli strumenti prima di avviare:

```bash
reelbolt-engine doctor
```

## Avvia il motore locale {#start-the-local-engine}

Esegui il motore direttamente:

```bash
reelbolt-engine serve --root ~/ReelBolt
```

`serve` analizza ogni progetto sotto la radice, poi ascolta solo su `127.0.0.1`. Senza `--port` sceglie una porta libera. Stampa una riga e scrive lo stesso JSON in `~/ReelBolt/.reelbolt/engine.json`:

```json
{"url":"http://127.0.0.1:PORT","token":"...","pid":1234}
```

Il token è nuovo a ogni avvio e il file è leggibile solo da te. Ferma il motore con `Ctrl+C`; a un arresto pulito rimuove il file di handshake. `reelbolt-engine version` stampa la versione.

La riga di comando può anche avviarlo e fermarlo per te. Un target locale avvia il motore al primo utilizzo:

```bash
reelbolt target add local --kind local --root ~/ReelBolt
reelbolt engine start
reelbolt engine status
reelbolt engine logs --lines 100
reelbolt engine stop
```

Se `reelbolt-engine` non è nel tuo `PATH`, aggiungi `--engine /percorso/di/reelbolt-engine` a `target add`. La riga di comando verifica l'identità del motore prima di inviare il token e rifiuta un file di handshake che non sia privato.

## Punta la riga di comando sul motore locale {#point-the-command-line-at-the-local-engine}

Un target indica dove parla la riga di comando. Aggiungi un target ospitato e uno locale, poi scegline uno:

```bash
reelbolt target add cloud --kind hosted --server https://reelbolt.ai
reelbolt target add local --kind local --root ~/ReelBolt
reelbolt target use local

reelbolt target list
reelbolt projects list
```

Il target si sceglie con `--target`, poi `REELBOLT_TARGET`, poi il predefinito nel file di configurazione. Quindi questi comandi fanno la stessa cosa:

```bash
reelbolt --target local projects list
REELBOLT_TARGET=local reelbolt projects list
reelbolt projects list            # quando "local" è il predefinito
```

Il file di configurazione è `~/.config/reelbolt/config.toml` su Linux e macOS, e `%APPDATA%\reelbolt\config.toml` su Windows. Ha questo aspetto:

```toml
default = "local"

[targets.cloud]
kind = "hosted"
server = "https://reelbolt.ai"

[targets.local]
kind = "local"
root = "~/ReelBolt"
```

Su un target locale non c'è accesso: `reelbolt auth login` e `reelbolt auth logout` rifiutano con `auth_not_applicable_locally` e nessun comando legge una chiave API. Il token del motore è l'unica credenziale. I comandi che il motore non serve si fermano prima di inviare qualcosa, con `NOT_AVAILABLE_LOCALLY` e codice di uscita 6. `reelbolt api list` mostra solo le operazioni servite dal tuo target.

## Esegui un flusso di lavoro sulla tua macchina {#run-a-workflow-on-your-machine}

**Sul servizio ospitato, con un runner collegato.** Avvia l'esecuzione come al solito, dalla dashboard o con la riga di comando contro il tuo target ospitato:

```bash
reelbolt --target cloud runs create --project <id> --workflow <id>
```

Con l'impostazione di calcolo qui sopra, i passaggi sui media dell'esecuzione girano sulla macchina collegata e i passaggi AI restano su ReelBolt. `reelbolt runs watch <run> --project <id>` segue l'esecuzione e `reelbolt runs get` mostra il risultato. Un passaggio eseguito sulla tua macchina è contrassegnato nei dettagli dei passaggi dell'esecuzione.

**Con il motore locale.** Il motore locale non esegue i flussi di lavoro degli agenti, l'assistente o la fatturazione del servizio ospitato; quei comandi su un target locale rispondono `NOT_AVAILABLE_LOCALLY`. Quello che esegue è il lavoro locale: l'indice delle cartelle, l'analisi del girato senza provider, le timeline di montaggio e i loro render. Il primo lavoro più breve è:

```bash
# Un progetto è una cartella sotto la radice.
reelbolt projects create --body '{"name":"Demo"}'
reelbolt projects list

# Copia i tuoi media in ~/ReelBolt/Demo. Il motore li indicizza e li analizza in background.
reelbolt files list --project <id>

# Leggi quello che l'analisi ha trovato, quando è pronta.
reelbolt media events-list --project <id>
reelbolt media analysis-get --project <id> --media-ref file:<fileId> --kind shots

# Una timeline vuota, poi un montaggio. Il montaggio arriva dall'editor locale o da un client MCP.
reelbolt timelines create --project <id> --body '{"name":"Primo montaggio"}'
reelbolt timelines render --project <id> --timeline <id>
reelbolt timelines renders-get --project <id> --timeline <id> --execution <executionId>
reelbolt files content --project <id> --file-id <outputFileId> > film.mp4
```

I file non vengono mai caricati in un progetto locale: mettili nella cartella del progetto, oppure crea il progetto con `projects create` e copia i media dentro. Un render va in coda e gira in background; interroga `timelines renders-get` finché non finisce, poi scarica l'output con `files content` (in locale non c'è un link di download a scadenza). Se hai la build dell'editor locale, `reelbolt-engine serve --root ~/ReelBolt --ui <cartella-editor>` lo serve anche su `http://127.0.0.1:PORT/app` per montare una timeline nel browser.

## Collega un client MCP {#connect-an-mcp-client}

`reelbolt-engine mcp` parla MCP su stdio, quindi un client MCP lo avvia e parla con gli stessi progetti locali. Per Claude Code, aggiungi un server a `.mcp.json` nel tuo progetto, oppure esegui l'equivalente `claude mcp add`:

```json
{
  "mcpServers": {
    "reelbolt-local": {
      "command": "reelbolt-engine",
      "args": ["mcp", "--root", "/home/tu/ReelBolt", "--project", "Demo"]
    }
  }
}
```

`--root` è predefinito a `~/ReelBolt`. `--project` è facoltativo e sceglie un progetto per id o nome; senza, il server usa il progetto della timeline nella chiamata, poi la timeline più recente, poi il progetto più recente. Gli strumenti sono quelli della timeline: leggi la timeline e l'analisi del girato, prepara tagli, titoli, suoni, musica, look, movimenti, ramp, flash e note, accetta o rifiuta il set di modifiche preparato, e crea una timeline. Le modifiche aspettano che le accetti; niente sovrascrive una timeline da solo.

L'assistente ospitato e l'endpoint MCP ospitato sono una connessione diversa; vedi [Usare ReelBolt da Claude Code](assistant/claude-code.md).

## Dove finiscono i tuoi file {#where-your-files-land}

| Percorso | Cosa contiene |
| --- | --- |
| `<radice>/<nome-progetto>/` | Una cartella per progetto. I tuoi media restano qui e non vengono mai copiati. Cartelle e file il cui nome inizia con un punto sono ignorati. |
| `<radice>/<nome-progetto>/renders/` | I render finiti, registrati come file di progetto. Un nome già esistente riceve ` (2)`, ` (3)` e così via; niente viene sovrascritto. |
| `<radice>/.reelbolt/engine.db` | Il database SQLite: progetti, file, risultati dell'analisi, timeline, set di modifiche e lavori di render. |
| `<radice>/.reelbolt/engine.json` | L'handshake del motore in esecuzione: indirizzo loopback, token e id del processo. Rimosso a un arresto pulito. |
| `<radice>/.reelbolt/engine.log` | Il log del motore scritto dalla riga di comando quando avvia il motore. |
| `<radice>/.reelbolt/scratch/` | Spazio temporaneo per un render; rimosso dopo. |
| `<radice>/.reelbolt/derivatives/<id-progetto>/<id-file>/` | Le copie leggere che l'editor riproduce e disegna: un piccolo video di anteprima H.264, la forma d'onda e la striscia di fotogrammi di ogni file video o audio. Vengono create su richiesta, riusate finché il file non cambia ed eliminate quando il file cambia o esce dal progetto. |
| `<radice>/.reelbolt/cache/regions/<id-progetto>/` | La cache dei render. È best effort e non rompe mai un render. |
| `~/.config/reelbolt/config.toml` | I target della riga di comando (`%APPDATA%\reelbolt\config.toml` su Windows). |

Il motore non modifica mai i tuoi file media. Li legge, ne calcola l'hash, li sonda e scrive solo sotto `.reelbolt/` e nella cartella `renders/` di un progetto.

Un runner collegato tiene i suoi file altrove: le impostazioni sono in `runner.json` nella cartella di configurazione utente e i file temporanei dei lavori sono nella cartella cache utente, eliminati quando il lavoro termina. Vedi [Runner desktop](account/desktop-runner.md).

## Cosa funziona in locale e cosa no {#what-works-locally-and-what-does-not}

Il motore locale serve solo una parte dell'API ospitata. Tutto ciò che sta fuori risponde `404 not_available_locally`; sulla riga di comando lo stesso comando si ferma con `NOT_AVAILABLE_LOCALLY` e codice di uscita 6 prima di inviare qualcosa.

| Area | Sul motore locale |
| --- | --- |
| Progetti, file indicizzati, contenuto dei file | Sì |
| Analisi del girato: inquadrature, silenzio, movimento, eventi, battiti | Sì, senza provider e offline |
| Copie leggere per l'editor: video di anteprima, forma d'onda, striscia di fotogrammi | Sì, create una alla volta a bassa priorità con l'`ffmpeg` del motore |
| Trascrizioni e tempi delle parole | Sì, con la tua chiave di trascrizione, consentita per progetto: [Trascrivi con la tua chiave](local-editor.md#transcribe-with-your-own-key). Senza chiave l'editor dice dove aggiungerla |
| Descrizioni delle immagini | No: servono un provider di modelli e rispondono `not_available_locally` |
| Timeline: crea, leggi, modifica, cronologia, versioni, set di modifiche | Sì |
| Render di una timeline salvata | Sì, sulla macchina |
| Link di download di un render | No: scarica il file di output stesso |
| Flussi di lavoro degli agenti, assistente, proposte e suggerimenti | No |
| Fatturazione e crediti | No: in locale non viene addebitato nulla |
| Avatar, effetti sugli oggetti, oggetti e ancoraggi | No |
| Import da un URL, caricamento di file | No: metti i file nella cartella del progetto |
| Esportazione in OTIO, EDL o FCPXML e pacchetto di consegna | No |
| Render di anteprima | No: solo render di consegna |

Il server MCP pubblica gli strumenti della timeline. Otto sono rifiutati per nome perché servono il servizio ospitato o la sua analisi: `AskSpecialist`, `CreateEditTimelineFromRun`, `RenderTimeline`, `GetTimelineRender`, `FollowSubject`, `ApplyRegionEffect`, `PinScreen` e `ApplySilenceTrim`. Anche `ReadProjectTranscript` risponde `not_available_locally` finché in locale non esiste un provider di trascrizione. Gli altri strumenti della timeline funzionano, compresi la lettura dell'analisi, la preparazione delle modifiche, l'accettazione o il rifiuto, i tagli, i titoli, i suoni, la musica, i look, i movimenti, le ramp e i flash. Annullare un set di modifiche accettato non è ancora disponibile via MCP (`UNDO_NOT_AVAILABLE_LOCALLY`); con la riga di comando, `timelines update` può annullarlo con l'inverso salvato.

## Risoluzione dei problemi {#troubleshooting}

- **`ENGINE_NOT_FOUND`.** La riga di comando non ha trovato `reelbolt-engine`. Mettilo nel tuo `PATH`, oppure aggiungi `--engine /percorso/di/reelbolt-engine` quando aggiungi il target.
- **`ENGINE_NOT_STARTED`.** Il motore è uscito prima di essere pronto, o non ha risposto in tempo. `reelbolt engine logs --lines 100` stampa la fine del suo log, con il token rimosso.
- **`ENGINE_HANDSHAKE_INSECURE` o `ENGINE_STATE_INSECURE`.** `.reelbolt/`, `engine.json` o `engine.log` non è privato, oppure non è tuo. Su Linux e macOS la cartella deve avere permessi 700, i file devono essere tuoi e non leggibili o scrivibili da gruppo o altri. Correggi i permessi, oppure parti da una radice nuova.
- **`NOT_AVAILABLE_LOCALLY`.** Il comando ha bisogno del servizio ospitato. Passa al tuo target ospitato con `--target <nome>`.
- **`analysis_not_ready`.** L'analisi del girato non è finita. La risposta indica lo stato (`working`, `notAnalysed` o `failed`); riprova più tardi. Il comando non aspetta.
- **`FFPROBE_NOT_FOUND`.** `ffprobe` non è nel `PATH` con cui gira il motore. Installalo, oppure avvia il motore da una shell in cui si trova, e riesegui `reelbolt-engine doctor`.
- **`NO_RUNNER_ONLINE`.** Un'esecuzione ospitata ha bisogno di una macchina collegata sotto **Solo le mie macchine** e nessuna era online e in grado di prendere il passaggio. Avvia la macchina, oppure cambia l'impostazione di calcolo.
- **Una porta è già in uso.** Passa `--port` a `serve`, oppure lascia che ne scelga una con `--port 0`. Un handshake di un'esecuzione precedente viene sostituito al successivo avvio.

## Avanti {#next}

- [Installa la riga di comando](cli/install.md) e [comandi per argomento](cli/commands.md).
- [ReelBolt Runner](runner/index.md), [collegamento](runner/pairing.md) e [runner desktop](account/desktop-runner.md).
- [Usare ReelBolt da Claude Code](assistant/claude-code.md) per la connessione all'assistente ospitato.
- [Self-hosting di ReelBolt](self-hosting.md) quando vuoi l'intero servizio su un server invece che su una macchina.
