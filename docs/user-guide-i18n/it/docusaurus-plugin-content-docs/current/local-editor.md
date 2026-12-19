---
title: Esegui il motore locale, il runner e l'editor locale
sidebar_position: 12.6
description: Scarica il motore locale e il runner desktop dalle versioni pubbliche, controllali, avvia il motore, apri l'editor locale e scopri cosa resta sulla tua macchina.
i18n_source_sha: 087c9ea513f98fd05e0733a327cbf30909d01344
---

# Esegui il motore locale, il runner e l'editor locale {#run-the-local-engine-the-runner-and-the-local-editor}

Questa pagina è il percorso breve per lavorare sul tuo computer: scarica i file, controllali, avvia il motore locale, apri l'editor locale e scopri cosa resta in locale. [Esegui ReelBolt sulla tua macchina](local-engine.md) ha il riferimento completo.

## Cosa scaricare {#what-you-download}

Ogni file è nelle [versioni pubbliche di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases). Ogni programma ha una sua famiglia di tag, quindi non esiste una sola "ultima" versione. Apri l'elenco filtrato del programma che ti serve e prendi la voce più recente.

| Programma | Tag | File | Elenco |
| --- | --- | --- | --- |
| `reelbolt`, la riga di comando | `cli/vX.Y.Z` | `reelbolt_<versione>_<os>_<arch>.tar.gz` (`.zip` su Windows) | [versioni cli](https://github.com/ReelBolt/reelbolt/releases?q=cli%2Fv) |
| `reelbolt-engine`, il motore locale | `engine/vX.Y.Z` | `reelbolt-engine_<versione>_<rid>.tar.gz` (`linux-x64`, `linux-arm64` o `linux-musl-x64`), oppure `reelbolt-engine_<versione>_win-x64.zip` | [versioni del motore](https://github.com/ReelBolt/reelbolt/releases?q=engine%2Fv) |
| ReelBolt Runner, l'app desktop | `runner/vX.Y.Z` | `.msi` o `.zip` su Windows, `.deb` o `.tar.gz` su Linux | [versioni del runner](https://github.com/ReelBolt/reelbolt/releases?q=runner%2Fv) |

La prima versione pubblica include la riga di comando per macOS, Linux e Windows; il motore locale per Linux (`linux-x64`, `linux-arm64`, `linux-musl-x64`) e Windows x64 (`win-x64`); e il runner desktop per Linux e Windows x64. Il pacchetto del runner per Windows contiene anche il motore e l'editor locali. I download per Windows non sono firmati. Non ci sono un runner o un motore per macOS.

La riga di comando, l'engine e il runner sono pubblicati come release `cli/v*`, `engine/v*` e `runner/v*` (dalla 0.7.0 alla 0.7.2 e la 0.8.0), costruite e firmate dai workflow di rilascio pubblici, ciascuna con un bundle cosign. Le release precedenti `cli/v0.6.0` e `runner-v0.6.0` hanno solo la firma precedente e nessun bundle cosign, quindi gli installer non possono verificarle. Installa la 0.7.0 o successiva.

## Controlla cosa hai scaricato {#check-what-you-downloaded}

Ogni versione ha un elenco `SHA256SUMS` e la sua firma, `SHA256SUMS.sigstore.bundle`, fatta dalla build pubblica di ReelBolt. Scarica tutti e tre in una sola cartella, poi controlla l'elenco e i tuoi file:

Sostituisci `X.Y.Z` con il numero di versione della release che hai scaricato.

```sh
IDENTITY_CLI='https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z'
IDENTITY_ENGINE='https://github.com/ReelBolt/reelbolt/.github/workflows/engine-release.yml@refs/tags/engine/vX.Y.Z'
IDENTITY_RUNNER='https://github.com/ReelBolt/reelbolt/.github/workflows/runner-github-release.yml@refs/tags/runner/vX.Y.Z'
cosign verify-blob \
  --bundle SHA256SUMS.sigstore.bundle \
  --certificate-identity "$IDENTITY_CLI" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository ReelBolt/reelbolt \
  --certificate-github-workflow-trigger push \
  SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
```

Usa `$IDENTITY_CLI` per la riga di comando, `$IDENTITY_ENGINE` per il motore e `$IDENTITY_RUNNER` per il runner nel comando `cosign`.

Il primo comando stampa `Verified OK` quando l'elenco arriva dalla build di ReelBolt. Il secondo stampa `OK` per ogni file che hai scaricato. `cosign` è un programma gratuito di [Sigstore](https://docs.sigstore.dev/cosign/system_config/installation/). Se un controllo fallisce, elimina i file e scaricali di nuovo.

I programmi per Windows **non sono firmati**, quindi Windows SmartScreen mostra "Windows ha protetto il PC" quando ne avvii uno. È normale. I controlli qui sopra sono il modo per confermare che il file sia quello pubblicato da ReelBolt. Vedi [Installare su Windows](runner/install-windows.md).

## Cosa serve sulla macchina {#what-you-need-on-the-machine}

- **Il pacchetto del runner include `ffmpeg` e `ffprobe`.** Stanno accanto al programma del runner e sono le versioni con cui ReelBolt pubblica.
- **I render video nel runner richiedono Docker (24 o successivo) o Podman (5 o successivo).** Il runner non ne include uno. Senza, il runner prende comunque il lavoro media più leggero e dice a ReelBolt che non può fare render.
- **Il motore locale richiede `ffmpeg` e `ffprobe` nel tuo `PATH`.** Il download del motore non li include. Esegui `reelbolt-engine doctor` per controllare.
- **I pacchetti del runner includono il motore e l'editor locale.** Su Linux, il `.deb` e l'archivio desktop (`reelbolt-runner-desktop_<versione>_linux-amd64.tar.gz`, avviato con `start-desktop.sh`) impostano per te le impostazioni qui sotto. Su Windows x64, `.msi` e `.zip` mettono `reelbolt-engine.exe` e la cartella `editor-ui` accanto al runner, che li trova lì.
- **Altrimenti l'editor locale** è una cartella di file che il motore serve. La versione del motore non la contiene. È l'export statico che `npm run build:local-editor` scrive nella cartella `web/` del repository dei sorgenti (`web/.local-editor-out`).

## Avvia il motore e apri l'editor {#start-the-engine-and-open-the-editor}

Avvia il motore con una tua cartella come radice e la cartella dell'editor come `--ui`:

```sh
reelbolt-engine serve --root ~/ReelBolt --ui <cartella-editor>
```

Il motore ascolta solo su `127.0.0.1` e stampa una riga con il suo indirizzo. Apri `http://127.0.0.1:PORTA/app` da quella riga. Senza `--ui` il motore non serve nessun editor.

Se usi il runner desktop su Linux o Windows x64, il suo menu nella barra ha una voce **Open editor**, e la finestra dell'app ha un pulsante **Open editor** in cima alla barra laterale. Fanno la stessa cosa. Un clic avvia il motore se non è in esecuzione, poi apre l'editor in una finestra sua. Legge tre impostazioni. I pacchetti Linux le impostano per te e su Windows il runner trova il motore e l'editor accanto a sé:

| Variabile | Significato |
| --- | --- |
| `REELBOLT_ENGINE_PATH` | Il programma `reelbolt-engine`. |
| `REELBOLT_EDITOR_UI_DIR` | La cartella dell'editor locale. |
| `REELBOLT_ROOT` | La tua cartella ReelBolt. Il valore predefinito è `~/ReelBolt`. |

Se manca un'impostazione, la voce nella barra mostra il nome del problema, per esempio `engine_path_missing`. Su Windows la voce **Open editor** compare solo se è installato il runtime Microsoft Edge WebView2. Il pulsante nella finestra c'è sempre: quando l'editor non può aprirsi, è disattivato oppure mostra sotto il motivo.

Il runner e il motore sono programmi separati. Collegare il runner a uno spazio di lavoro è un passaggio diverso dall'avvio del motore: vedi [Collegare il Runner](runner/pairing.md).

## Windows {#windows}

- **Solo x64.** Windows su Arm non è supportato e non viene creato nessun pacchetto Arm. Un programma che avvia il motore tramite il suo protocollo riceve `ENGINE_PLATFORM_NOT_SUPPORTED`. Quando il runner non può aprire la finestra dell'editor, segnala `editor_window_unsupported`.
- **Un solo pacchetto.** Installa il [runner per Windows](runner/install-windows.md). Contiene il runner, il motore, l'editor, `ffmpeg.exe` e `ffprobe.exe`. Per eseguire il motore senza il runner, scarica `reelbolt-engine_<versione>_win-x64.zip` dalle versioni del motore. Lo zip non include `ffmpeg.exe` né `ffprobe.exe`, quindi metti entrambi nel tuo `PATH`.
- **Non firmato.** Windows SmartScreen mostra **"Windows ha protetto il PC"** con autore sconosciuto. [Controlla il download](#check-what-you-downloaded), poi fai clic su **Ulteriori informazioni** e **Esegui comunque**.
- **La finestra dell'editor usa WebView2.** L'editor ti chiede il permesso prima di usare il microfono, e i download dall'editor funzionano. Gli altri indirizzi sono bloccati e non si apre nessun popup.
- <a id="windows-fonts"></a>**Font.** Su Windows il motore legge DejaVu Sans dalla cartella `fonts` accanto a `reelbolt-engine.exe`. Tieni quella cartella insieme al programma. Un render con titoli o sottotitoli che non trova il font è rifiutato con `FONT_NOT_AVAILABLE`.
- **Tieni private le cartelle.** Usa cartelle temporanee e di output che solo il tuo account può modificare, mai una cartella condivisa. Un programma che passa al motore i percorsi di `ffmpeg` e `ffprobe` deve indicare file `.exe` in una cartella che gli altri utenti ordinari non possono modificare.
- **Le prestazioni non sono verificate.** Le prestazioni grafiche e la riproduzione della timeline non sono state provate su una GPU reale.

## Come l'editor prepara il tuo girato {#how-the-editor-prepares-your-footage}

Quando un video è sulla timeline, il motore ne crea una copia leggera per la riproduzione: un piccolo video di anteprima H.264, più la forma d'onda e la striscia di fotogrammi della timeline. Ne crea una alla volta, a bassa priorità, con lo stesso `ffmpeg` che usa per i render. Mentre una copia è in preparazione il visore dice "Preparing preview"; non lo dice mai per sempre. Ogni file finisce in uno di tre stati:

- **Pronta.** Il visore riproduce la copia leggera. La copia viene riusata alla prossima apertura del progetto, anche dopo il riavvio del motore, e viene rifatta solo quando il file cambia. Di un file eliminato o sostituito le copie vengono rimosse.
- **Non serve.** Un'immagine fissa o un file di solo audio non ha immagini da preparare, un video senza audio non ha forma d'onda e una clip molto breve non ha striscia di fotogrammi. L'editor lo dice e riproduce l'originale.
- **Non riuscita.** Il visore dice "Preview failed" e ne indica il motivo, per esempio `DERIVATIVE_TOOL_FAILED` quando `ffmpeg` non riesce a leggere il file, oppure `DERIVATIVE_TIMEOUT` quando la copia ha richiesto più tempo di quanto il motore consenta. Usa **Try again** nell'elenco del visore per rifare la copia.

## Dove stanno i tuoi file {#where-your-files-live}

I tuoi media restano nelle cartelle dei progetti sotto la radice, per esempio `~/ReelBolt/<nome-progetto>/`. Il motore non li copia e non li modifica. Tiene database, handshake, log e copie leggere in `<radice>/.reelbolt/` e scrive i render finiti nella cartella `renders/` del progetto. L'elenco completo è in [Dove finiscono i tuoi file](local-engine.md#where-your-files-land).

## Cosa resta sulla tua macchina e cosa viene inviato {#what-stays-on-your-machine-and-what-is-sent}

- **Il motore locale** tiene progetti, analisi dei filmati, timeline e render sul tuo disco. Non viene inviato nulla a ReelBolt, e nulla a un provider di modelli a meno che tu non aggiunga la tua chiave di trascrizione e la consenta per un progetto (vedi [Trascrivi con la tua chiave](#transcribe-with-your-own-key)). Non serve l'assistente né i flussi di lavoro degli agenti: rispondono `not_available_locally`.
- **Un runner collegato** prende i passaggi media delle tue esecuzioni ospitate. Quei passaggi girano sulla tua macchina e i risultati tornano al servizio ospitato. Le chiamate ai modelli AI e la fatturazione restano su ReelBolt. Dettagli: [Runner desktop](account/desktop-runner.md) e [Privacy del Runner](runner/privacy.md).

## Trascrivi con la tua chiave {#transcribe-with-your-own-key}

La scheda Analizza può trascrivere il parlato nell'editor locale con un fornitore di trascrizione che scegli e paghi tu.

1. **Aggiungi la chiave.** Nell'app ReelBolt apri **Settings > AI keys** (l'app del Runner è solo in inglese) e aggiungi la chiave del tuo fornitore di trascrizione. Finché non c'è una chiave, il pulsante di trascrizione è spento e la scheda Analizza dice: "Aggiungi una chiave di trascrizione nell'app ReelBolt: Settings > AI keys."
2. **Consentilo per il progetto.** La prima volta che trascrivi in un progetto, l'editor chiede conferma. Spunti la casella e scegli **Consenti e trascrivi**. La scelta riguarda l'audio dei video di quel progetto e vale solo per quel progetto. Annullando non viene inviato nulla. Per ritirarla, usa **Non consentire più la trascrizione per questo progetto** nella scheda Analizza.
3. **Leggi il risultato.** Le parole compaiono negli strumenti Trascrizione e Sottotitoli come qualsiasi altra trascrizione.

Cosa esce dal tuo PC: solo l'audio del video che trascrivi, inviato all'indirizzo del tuo fornitore, che la conferma mostra. La tua chiave è conservata nell'archivio delle credenziali del computer (per esempio Gestione credenziali di Windows) e mai in file, e l'editor non la mostra mai. Non viene inviato nulla a ReelBolt.

Quanto costa: nessun credito ReelBolt. Paghi direttamente il tuo fornitore, al suo prezzo, per la durata dell'audio.

Se avvii il motore da solo, all'avvio legge `REELBOLT_TRANSCRIPTION_ENDPOINT` (l'indirizzo base del fornitore, `https` a meno che non sia sulla tua macchina), `REELBOLT_TRANSCRIPTION_MODEL` (predefinito `whisper-1`) e `REELBOLT_TRANSCRIPTION_API_KEY`.

## Voci fuori campo, clip e immagini generate {#voice-overs-and-generated-clips}

L'archivio media ha un menu **Crea** con **Voce fuori campo**, **Genera una clip** e **Immagine**. Ognuna funziona con la tua chiave personale o sul cloud di ReelBolt, come hai scelto nell'app ReelBolt in **Settings > Voice and video** (l'app del Runner è solo in inglese). L'accesso a ReelBolt per il cloud è in **Settings > This computer**. Una voce che non può funzionare è disattivata e ne dice il motivo.

1. **Descrivila.** Scrivi il testo per la voce, descrivi la clip e scegli durata, risoluzione e formato, oppure descrivi l'immagine e scegli il formato.
2. **Consentilo per il progetto.** Prima della prima stima l'editor indica dove va la tua richiesta: l'indirizzo del tuo fornitore oppure il cloud di ReelBolt. Spunti la casella e scegli **Consenti**. La scelta vale per quel progetto e solo per quella funzione.
3. **Guarda la stima e accettala.** Nulla parte prima che tu lo faccia. Con la tua chiave la stima è un addebito approssimativo del tuo fornitore, in dollari, e non si usano crediti ReelBolt. Sul cloud di ReelBolt è un numero di crediti, con il tuo saldo. Se in **Settings > Voice and video** hai fissato un limite per una singola azione, una stima sopra il limite viene rifiutata.
4. **Aspetta.** La finestra mostra l'avanzamento e un pulsante **Ferma**. Al termine l'audio, il video o l'immagine è nel tuo archivio media come qualsiasi altro file.

I rifiuti hanno un nome e dicono cosa fare:

- `ai_not_configured`: aggiungi una chiave nell'app ReelBolt (Settings > Voice and video).
- `ai_not_signed_in`: accedi a ReelBolt nell'app ReelBolt (Settings > This computer) per usare il cloud di ReelBolt.
- `ai_consent_required`: prima consentilo per questo progetto.
- `ai_spend_cap_exceeded`: la stima supera il tuo limite per una singola azione.
- `INSUFFICIENT_CREDITS`: acquista crediti nella dashboard di ReelBolt.
- `PLAN_NOT_ENTITLED`: il tuo piano non lo include; cambia piano nella dashboard di ReelBolt.
- `ai_image_source_too_large` e `ai_image_source_invalid`: l'immagine scelta da modificare è troppo grande, oppure non è un'immagine PNG, JPEG o WebP (un'immagine WebP viene convertita sul tuo PC in JPEG, o in PNG se ha trasparenze, prima dell'invio).
- `ai_price_unavailable`: con la tua chiave possono funzionare solo modelli con un prezzo noto, così il limite di spesa si può controllare; scegli un modello con prezzo o usa il cloud di ReelBolt.
- `CONTENT_BLOCKED`: la descrizione è stata bloccata dalle regole sui contenuti; cambiala.

Le immagini che arrivano dal risultato di un passaggio di workflow non si possono modificare così. Per modificare un'immagine che hai già, apri il menu sul suo riquadro nell'archivio media e scegli **Modifica con l'IA**, descrivi la modifica e segui gli stessi passaggi. Ogni volta che la apri devi anche spuntare **Questa immagine verrà inviata a** all'indirizzo mostrato, anche se avevi già consentito la generazione; Il prezzo appare solo dopo la spunta e prima non viene inviato nulla; Avvia resta disattivato finché non lo fai. Il risultato è una nuova immagine nella cartella `AI/` del progetto; l'originale non cambia. Sul cloud di ReelBolt l'immagine da modificare può pesare al massimo 2,95 MB.

Cosa esce dal tuo PC: il testo o la descrizione che hai scritto e, con **Modifica con l'IA**, l'immagine scelta, inviati all'indirizzo che la conferma mostra. La tua chiave resta nell'archivio delle credenziali del computer e l'editor non la mostra mai.

## Avanti {#next}

- [Esegui ReelBolt sulla tua macchina](local-engine.md) per target, server MCP e limiti.
- [Installare la riga di comando](cli/install.md).
- [ReelBolt Runner](runner/index.md).
