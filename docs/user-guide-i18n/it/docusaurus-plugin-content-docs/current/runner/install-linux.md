---
title: Installare su Linux
sidebar_position: 3
description: Installa il ReelBolt Runner su Linux da un pacchetto .deb o da un archivio tar.gz, scaricati dalle release pubbliche su GitHub.
i18n_source_sha: e4e98661c729915c98a3ec387312489b1f853786
---

# Installare su Linux {#install-on-linux}

Scarica un formato da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases) (release con tag `runner/vX.Y.Z`; la release elenca anche un file `SHA256SUMS`, vedi [Verificare un download](verify-download.md)). Sostituisci `<version>` qui sotto con la versione che compare nel nome del file scaricato.

## .deb (Ubuntu 24.04 o successivo, e release Debian equivalenti) {#deb-ubuntu-2404-or-newer-and-equivalent-debian-releases}

Il pacchetto richiede GTK 4 e WebKitGTK 6.0 (`libgtk-4-1`, `libwebkitgtk-6.0-4`), che Ubuntu 22.04 non fornisce. Su un sistema più vecchio usa invece l'archivio.

```sh
sudo apt install ./reelbolt-runner_<version>_amd64.deb
reelbolt-runner pair
```

Il pacchetto installa il Runner in `/opt/reelbolt/runner`. Questi file sono gestiti dal tuo gestore di pacchetti. Il Runner non si aggiorna da solo: per aggiornare, scarica il nuovo `.deb` ed esegui di nuovo lo stesso comando `apt install`.

## Archivio tar.gz {#targz-archive}

L'archivio non ha una cartella di primo livello, quindi estrailo in una cartella tua:

```sh
mkdir -p ~/.local/opt/reelbolt-runner
tar -xzf reelbolt-runner-<version>-linux-amd64.tar.gz -C ~/.local/opt/reelbolt-runner
~/.local/opt/reelbolt-runner/opt/reelbolt/runner/reelbolt-runner pair
~/.local/opt/reelbolt-runner/opt/reelbolt/runner/reelbolt-runner run
```

Il programma è `opt/reelbolt/runner/reelbolt-runner` dentro quella cartella. Eseguilo da lì, oppure aggiungi quella cartella al `PATH` se vuoi eseguire `reelbolt-runner` da qualsiasi punto.

Questa build non si aggiorna da sola. Per aggiornare, scarica il nuovo archivio ed estraillo sopra la stessa cartella.

## Dopo l'installazione {#next}

[Collega il Runner](pairing.md) al tuo spazio di lavoro. Se vuoi che il Runner parta da solo, eseguilo come servizio utente (per esempio un'unità **utente** di systemd, così può raggiungere il tuo portachiavi). Prima verifica il download con [Verificare un download](verify-download.md).
