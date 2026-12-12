---
title: Aggiornamenti
sidebar_position: 5
description: Come aggiornare il ReelBolt Runner. Una build Windows creata come release non firmata si aggiorna da sola da un manifest firmato; sulle altre build scarichi e installi la nuova versione.
i18n_source_sha: dc754a67fcdc0079a2283f974b2b8ff3cd700e20
---

# Aggiornamenti {#updates}

Un Runner Windows creato come release non firmata può aggiornarsi da solo (vedi sotto). Su Linux, e su ogni build senza quell'opzione, scarica la versione più recente e installala sopra la vecchia. Dopo un aggiornamento il Runner non va collegato di nuovo.

## Aggiornare su Windows {#update-on-windows}

Un Runner creato come release Windows non firmata può scaricare da solo gli aggiornamenti. Accetta solo file elencati in un manifest firmato con la chiave di rilascio di ReelBolt e il cui SHA-256 corrisponde; salta solo il controllo della firma dell'editore di Windows, perché i file non ne hanno una. `reelbolt-runner version` mostra `authenticode: skipped (unsigned release build)` su una build così. Per aggiornare invece a mano, segui i passaggi qui sotto.

1. Chiudi il Runner.
2. Scarica il nuovo file per Windows da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release su GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner/vX.Y.Z`) e [controlla il suo checksum](verify-download.md).
3. Installalo. Se Windows rifiuta di installare sopra la vecchia versione, disinstalla prima quella vecchia (vedi [Disinstallare](uninstall.md)).

## Aggiornare su Linux {#update-on-linux}

- **.deb:** scarica il nuovo pacchetto ed esegui di nuovo `sudo apt install ./reelbolt-runner_<version>_amd64.deb`.
- **tar.gz:** scarica il nuovo archivio ed estraillo sopra la vecchia cartella o in una nuova.

## Controlla la tua versione {#check-your-version}

```sh
reelbolt-runner version
```

Mostra la versione che stai usando. Queste build non cercano aggiornamenti, quindi confrontala con la versione più recente nella pagina delle release.

## Tornare a una versione precedente {#go-back-to-an-older-version}

Installa il file più vecchio nello stesso modo. Windows rifiuta di installare una versione più vecchia sopra una più recente, quindi disinstalla prima.
