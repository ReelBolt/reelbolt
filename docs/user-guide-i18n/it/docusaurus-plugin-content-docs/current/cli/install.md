---
title: Installare la riga di comando
sidebar_position: 2
description: Installa reelbolt su Linux, macOS o Windows con una riga, scegli una versione, controlla il download, accedi, aggiorna e disinstalla.
i18n_source_sha: 7ad0c00d8093a98d092b6b33dae567542327675a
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

I file arrivano dalle [versioni pubbliche di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases). Ogni versione ha un elenco `SHA256SUMS` firmato con la chiave di rilascio di ReelBolt (`SHA256SUMS.sig`). Lo script controlla la firma, poi il checksum SHA-256 del file, e non installa nulla se uno dei due controlli fallisce. Serve `ssh-keygen`, che c'è su Linux, macOS e Windows 10 o successivo (il client OpenSSH).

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
curl -fsSL https://reelbolt.ai/install.sh | sh -s -- --version 0.6.0
```

Su Windows:

```powershell
$env:REELBOLT_VERSION='0.6.0'; irm https://reelbolt.ai/install.ps1 | iex
```

Sostituisci `0.6.0` con la versione che vuoi. Ogni versione è una release sulla [pagina delle release](https://github.com/ReelBolt/reelbolt/releases) con il tag `cli/vX.Y.Z`.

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

Se usi anche il motore locale, un target locale non richiede l'accesso: l'unica credenziale è il token del motore. Vedi [Esegui ReelBolt sulla tua macchina](../local-engine.md).

## Primi comandi da provare {#first-commands-to-try}

```sh
reelbolt --help
reelbolt projects --help
reelbolt doctor
```

`reelbolt doctor` controlla che il programma raggiunga ReelBolt e che il server offra i comandi di cui hanno bisogno i tuoi strumenti. Per il resto vedi [Comandi per argomento](commands.md).

## Controlla tu il download {#check-the-download-yourself}

Un checksum mostra che il file non si è danneggiato lungo la strada. La firma mostra chi l'ha pubblicato: è fatta con la chiave di rilascio di ReelBolt e lo script contiene la chiave pubblica corrispondente.

### Verifica la firma a mano {#verify-the-signature-by-hand}

Scarica `SHA256SUMS` e `SHA256SUMS.sig` dalla pagina della versione, e `release-signing.pub` dalla cartella `cli` del repository del codice sorgente. Poi esegui:

```sh
ssh-keygen -Y verify -f release-signing.pub -I release@reelbolt.ai -n reelbolt-release \
  -s SHA256SUMS.sig < SHA256SUMS
```

Stampa "Good signature" quando l'elenco è autentico. Poi controlla il tuo file rispetto all'elenco: `sha256sum -c --ignore-missing SHA256SUMS` su Linux, `shasum -a 256 -c --ignore-missing SHA256SUMS` su macOS.

### Se non puoi verificare la firma {#if-you-cannot-verify-the-signature}

Se una versione non ha una firma valida, o manca `ssh-keygen`, lo script non installa nulla. Se accetti il rischio e vuoi solo il controllo del checksum, aggiungi `--insecure-skip-signature` (Linux e macOS) oppure, in PowerShell, imposta `$env:REELBOLT_INSECURE_SKIP_SIGNATURE='1'` prima della riga di installazione.

## Altri modi per installare {#other-ways-to-install}

- **Scarica a mano.** Apri la [pagina delle release](https://github.com/ReelBolt/reelbolt/releases), scegli la versione con il tag `cli/vX.Y.Z`, scarica il file per il tuo sistema (`reelbolt_<version>_linux_amd64.tar.gz`, `reelbolt_<version>_darwin_arm64.tar.gz`, `reelbolt_<version>_windows_amd64.zip` e così via) e `SHA256SUMS`, confronta il checksum (e controlla la firma come mostrato sopra), poi metti `reelbolt` in una cartella del tuo `PATH`. Su Windows:

  ```powershell
  (Get-FileHash .\reelbolt_0.6.0_windows_amd64.zip -Algorithm SHA256).Hash
  ```

  Il risultato deve coincidere con la riga di quel file in `SHA256SUMS`. Se è diverso, elimina il file e scaricalo di nuovo.
- **Pacchetti Linux.** Ogni versione ha pacchetti `.deb` e `.rpm`.
- **Go.** Se usi Go: `go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@v0.6.0`.

## Avviso su Windows {#windows-warning}

Il programma per Windows **non è firmato**. La prima volta che lo avvii, Windows può mostrare "Windows ha protetto il PC". È normale per un programma senza firma dell'editore e di per sé non significa che qualcosa non vada. I controlli di firma e checksum qui sopra sono il modo per confermare che il file sia quello pubblicato.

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
