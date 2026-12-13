---
title: Aggiornamenti
sidebar_position: 5
description: Come aggiornare il ReelBolt Runner. Le build delle release su GitHub non si aggiornano da sole, quindi scarichi e installi a mano ogni nuova versione.
i18n_source_sha: eb453177eedbee681fb07666f3d9833b48817aee
---

# Aggiornamenti {#updates}

Il Runner delle release su GitHub non si aggiorna da solo, né su Windows né su Linux. Per aggiornare, scarica la versione più recente e installala sopra la vecchia. Dopo un aggiornamento il Runner non va collegato di nuovo.

L'impostazione dell'app **installa gli aggiornamenti automaticamente** non ha effetto su queste build, perché ReelBolt non pubblica per loro nessun canale di aggiornamento.

## Aggiornare su Windows {#update-on-windows}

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

Mostra la versione che stai usando. Confrontala con la versione più recente nella pagina delle release.

## Tornare a una versione precedente {#go-back-to-an-older-version}

Installa il file più vecchio nello stesso modo. Windows rifiuta di installare una versione più vecchia sopra una più recente, quindi disinstalla prima.
