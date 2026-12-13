---
title: Installare su Linux
sidebar_position: 3
description: Installa il ReelBolt Runner su Linux da un pacchetto .deb o da un archivio tar.gz, scaricati dalle release pubbliche su GitHub.
i18n_source_sha: 3e55c370e64768620481db6ce5e40b196f535ed3
---

# Installare su Linux {#install-on-linux}

Scarica un formato da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases) (release con tag `runner/vX.Y.Z`; la release elenca anche un file `SHA256SUMS`, vedi [Verificare un download](verify-download.md)). Sostituisci `<version>` qui sotto con la versione che compare nel nome del file scaricato.

## .deb (Ubuntu 24.04 o successivo, e release Debian equivalenti) {#deb-ubuntu-2404-or-newer-and-equivalent-debian-releases}

Il pacchetto richiede GTK 4 e WebKitGTK 6.0 (`libgtk-4-1`, `libwebkitgtk-6.0-4`), che Ubuntu 22.04 non fornisce. Su un sistema più vecchio usa invece l'archivio.

```sh
sudo apt install ./reelbolt-runner_<version>_amd64.deb
reelbolt-runner pair
```

Il pacchetto installa il Runner in `/opt/reelbolt/runner`. Questi file sono gestiti dal tuo gestore di pacchetti. Il Runner non si aggiorna da solo da un `.deb`: per aggiornare, scarica il nuovo `.deb` ed esegui di nuovo lo stesso comando `apt install`.

## Archivio tar.gz {#targz-archive}

Questi passaggi installano il Runner da riga di comando. L'archivio contiene una sola cartella di primo livello, quindi estrai il suo contenuto in una cartella tua:

```sh
mkdir -p ~/.local/opt/reelbolt-runner
tar -xzf reelbolt-runner-<version>-linux-amd64.tar.gz -C ~/.local/opt/reelbolt-runner --strip-components=1
export PATH="$HOME/.local/opt/reelbolt-runner:$PATH"
reelbolt-runner pair
reelbolt-runner run
```

L'app desktop è in `reelbolt-runner-desktop_<version>_linux-amd64.tar.gz`: estrailo ed esegui `start-desktop.sh` nella sua cartella.

Entrambi gli archivi [si aggiornano da soli](updates.md). Il Runner da riga di comando si ferma dopo un aggiornamento, quindi eseguilo con un gestore di servizi che lo riavvii.

## Dopo l'installazione {#next}

[Collega il Runner](pairing.md) al tuo spazio di lavoro. Se vuoi che il Runner parta da solo, eseguilo come servizio utente (per esempio un'unità **utente** di systemd, così può raggiungere il tuo portachiavi; vedi l'[unità di esempio](updates.md#keep-a-headless-runner-running-on-linux)). Prima verifica il download con [Verificare un download](verify-download.md).
