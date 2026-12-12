---
title: Aggiornamenti
sidebar_position: 5
description: Come aggiornare il ReelBolt Runner. Le build attuali non si aggiornano da sole; scarichi e installi la nuova versione.
i18n_source_sha: ffd675c09f4cb6b2baa436f024a9a4998dc40e64
---

# Aggiornamenti {#updates}

Le build attuali del Runner **non si aggiornano ancora da sole**. Per avere una versione più recente, scaricala e installala sopra la vecchia. Dopo un aggiornamento il Runner non va collegato di nuovo.

## Aggiornare su Windows {#update-on-windows}

Un Runner compilato come release Windows non firmata può scaricare da solo gli aggiornamenti. Accetta comunque solo file elencati in un manifest firmato con la chiave di rilascio di ReelBolt e il cui SHA-256 coincide; salta solo il controllo della firma dell'editore di Windows, perché i file non ne hanno una. Su una build di questo tipo `reelbolt-runner version` mostra `authenticode: skipped (unsigned release build)`. Per aggiornare invece a mano, segui i passaggi qui sotto.

1. Chiudi il Runner.
2. Scarica il nuovo file per Windows da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release su GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner-vX.Y.Z`) e [controlla il suo checksum](verify-download.md).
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
