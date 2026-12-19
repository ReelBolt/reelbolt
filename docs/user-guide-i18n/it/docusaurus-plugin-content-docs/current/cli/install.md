---
title: Installare la riga di comando
sidebar_position: 2
description: Installa reelbolt su Linux, macOS o Windows con una riga, scegli una versione, controlla il download, accedi, aggiorna e disinstalla.
i18n_source_sha: 40a0ac29df089ea9f24f0a38b9cf00deb72c3987
---

# Installare la riga di comando {#install-the-command-line}

## Installa con una riga {#install-with-one-line}

Su Linux e macOS, esegui questo in un terminale:

```sh
curl -fsSL https://reelbolt.ai/install.sh | sh
```

Su Windows, esegui questo in PowerShell:

```powershell
irm https://reelbolt.ai/install.ps1 | iex
```

Lo script installa l'ultima versione di `reelbolt` per il tuo computer (Intel o Arm a 64 bit su Linux e macOS, Intel o AMD a 64 bit su Windows). Non servono i diritti di amministratore:

- Linux e macOS: `~/.local/bin/reelbolt`. Se quella cartella non è nel tuo `PATH`, lo script ti dice la riga da aggiungere.
- Windows: `%LOCALAPPDATA%\Programs\reelbolt\reelbolt.exe`.

I file arrivano dalle [versioni pubbliche di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `cli/vX.Y.Z`, file `reelbolt_<versione>_<os>_<arch>.tar.gz`, o `.zip` su Windows). Ogni versione ha un elenco `SHA256SUMS`. Lo script verifica con cosign la firma di quell'elenco, poi controlla il tuo file con l'elenco, e non installa nulla se un controllo fallisce. Puoi fare gli stessi controlli tu: vedi [Controlla tu il download](#check-the-download-yourself).

La riga di comando, l'engine e il runner sono pubblicati come release `cli/v*`, `engine/v*` e `runner/v*` (dalla 0.7.0 alla 0.7.2 e la 0.8.0), costruite e firmate dai workflow di rilascio pubblici, ciascuna con un bundle cosign. Le release precedenti `cli/v0.6.0` e `runner-v0.6.0` hanno solo la firma precedente e nessun bundle cosign, quindi gli installer non possono verificarle. Installa la 0.7.0 o successiva.

La prima versione pubblica include la riga di comando per macOS, Linux e Windows; il motore locale per Linux (`linux-x64`, `linux-arm64`, `linux-musl-x64`) e Windows x64 (`win-x64`); e il runner desktop per Linux e Windows x64. Il pacchetto del runner per Windows contiene anche il motore e l'editor locali. I download per Windows non sono firmati. Non ci sono un runner o un motore per macOS.

### Leggi prima lo script {#read-the-script-first}

Puoi leggere cosa fa lo script prima di eseguirlo. Si trova su [reelbolt.ai/install.sh](https://reelbolt.ai/install.sh) (e `install.ps1` accanto) e nel repository del codice sorgente. Per eseguire una copia salvata:

```sh
curl -fsSL https://reelbolt.ai/install.sh -o install.sh
less install.sh
sh install.sh
```

### Installa una versione precisa {#install-a-specific-version}

Su Linux e macOS:

```sh
curl -fsSL https://reelbolt.ai/install.sh | sh -s -- --version X.Y.Z
```

Su Windows:

```powershell
$env:REELBOLT_VERSION='X.Y.Z'; irm https://reelbolt.ai/install.ps1 | iex
```

Sostituisci `X.Y.Z` con la versione che vuoi. Ogni versione è una release sulla [pagina delle release](https://github.com/ReelBolt/reelbolt/releases) con il tag `cli/vX.Y.Z`.

## Controlla che funzioni {#check-it-works}

```sh
reelbolt --version
```

## Accedi {#sign-in}

```sh
reelbolt auth login
```

Si apre il browser, dove approvi l'accesso. Altri modi per accedere:

- `reelbolt auth login --device` mostra un indirizzo web e un codice. Usalo su un computer senza browser, per esempio via SSH.
- `reelbolt auth login --api-key` chiede una chiave API. Scrivila o incollala quando richiesto; non viene mostrata. Aggiungi `--token-stdin` per leggere una riga dallo standard input. Puoi anche impostare la variabile `REELBOLT_API_KEY`, che ha la precedenza.

Controlla con quale identità hai effettuato l'accesso:

```sh
reelbolt auth status
```

`reelbolt auth logout` ti fa uscire.

Se usi anche il motore locale, un target locale non richiede l'accesso: l'unica credenziale è il token del motore. Vedi [Esegui il motore locale, il runner e l'editor locale](../local-editor.md) e [Esegui ReelBolt sulla tua macchina](../local-engine.md).

## Primi comandi da provare {#first-commands-to-try}

```sh
reelbolt --help
reelbolt projects --help
reelbolt doctor
```

`reelbolt doctor` controlla che il programma raggiunga ReelBolt e che il server offra i comandi di cui hanno bisogno i tuoi strumenti. Per il resto vedi [Comandi per argomento](commands.md).

## Controlla tu il download {#check-the-download-yourself}

Un checksum mostra che il file non si è rovinato durante il download. La firma mostra chi lo ha pubblicato: `SHA256SUMS.sigstore.bundle` è una firma [Sigstore](https://docs.sigstore.dev/) fatta dalla build pubblica di ReelBolt su GitHub, senza nessuna chiave da custodire.

### Verifica la firma a mano {#verify-the-signature-by-hand}

Scarica `SHA256SUMS` e `SHA256SUMS.sigstore.bundle` dalla pagina della versione. La firma è stata fatta dal workflow di rilascio con cosign, senza una chiave conservata. Con [cosign](https://docs.sigstore.dev/cosign/installation/) installato, esegui (sostituisci `X.Y.Z` con la versione che hai scaricato):

Sostituisci `X.Y.Z` con il numero di versione della release che hai scaricato.

```sh
cosign verify-blob \
  --bundle SHA256SUMS.sigstore.bundle \
  --certificate-identity 'https://github.com/ReelBolt/reelbolt/.github/workflows/cli-release.yml@refs/tags/cli/vX.Y.Z' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository ReelBolt/reelbolt \
  --certificate-github-workflow-trigger push \
  SHA256SUMS
```

Stampa "Verified OK" quando l'elenco è autentico. Poi controlla il tuo file con l'elenco: `sha256sum -c --ignore-missing SHA256SUMS` su Linux, `shasum -a 256 -c --ignore-missing SHA256SUMS` su macOS.

### Senza cosign {#without-cosign}

Lo script di installazione ha bisogno di [cosign](https://docs.sigstore.dev/cosign/installation/) per verificare la firma di `SHA256SUMS` e controlla sempre lo SHA-256 del download con quell'elenco. Senza cosign, o con una firma mancante o non valida, non installa nulla. Se accetti consapevolmente di controllare solo lo SHA-256, aggiungi `--insecure-skip-signature` (Linux e macOS), `-InsecureSkipSignature` (PowerShell), oppure imposta `REELBOLT_INSECURE_SKIP_SIGNATURE=1` (`$env:REELBOLT_INSECURE_SKIP_SIGNATURE='1'` in PowerShell). Lo script stampa un avviso quando lo fai.

## Altri modi per installare {#other-ways-to-install}

- **Scarica a mano.** Apri la [pagina delle release](https://github.com/ReelBolt/reelbolt/releases), scegli la versione con il tag `cli/vX.Y.Z`, scarica il file per il tuo sistema (`reelbolt_<version>_linux_amd64.tar.gz`, `reelbolt_<version>_darwin_arm64.tar.gz`, `reelbolt_<version>_windows_amd64.zip` e così via) e `SHA256SUMS`, confronta il checksum (e controlla la firma come mostrato sopra), poi metti `reelbolt` in una cartella del tuo `PATH`. Su Windows:

  ```powershell
  (Get-FileHash .\reelbolt_0.6.0_windows_amd64.zip -Algorithm SHA256).Hash
  ```

  Il risultato deve coincidere con la riga di quel file in `SHA256SUMS`. Se è diverso, elimina il file e scaricalo di nuovo.
- **Pacchetti Linux.** Ogni versione ha pacchetti `.deb` e `.rpm`.
- **Go.** Se usi Go: `go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@v0.6.0`.

## Avviso su Windows {#windows-warning}

Il programma per Windows **non è firmato**. La prima volta che lo avvii, Windows può mostrare "Windows ha protetto il PC". È normale per un programma senza firma dell'editore e di per sé non significa che qualcosa non vada. I controlli di firma e checksum qui sopra, e il checksum che fa lo script di installazione, sono il modo per confermare che il file sia quello pubblicato.

## Aggiorna {#update}

Esegui di nuovo la riga di installazione. Senza versione installa l'ultima release sopra la vecchia. Per passare a una versione precisa, usa la forma con la versione qui sopra.

## Disinstalla {#uninstall}

Elimina il file del programma. L'accesso resta nell'archivio delle credenziali del computer finché non lo rimuovi, quindi esci prima:

```sh
reelbolt auth logout
rm ~/.local/bin/reelbolt
```

Su Windows:

```powershell
reelbolt auth logout
Remove-Item "$env:LOCALAPPDATA\Programs\reelbolt" -Recurse
```

Se hai aggiunto la cartella al `PATH` tu stesso, rimuovi anche quella voce.
