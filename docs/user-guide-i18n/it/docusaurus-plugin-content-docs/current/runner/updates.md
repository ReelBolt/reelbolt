---
title: Aggiornamenti
sidebar_position: 5
description: Come si aggiorna da solo il ReelBolt Runner, quali installazioni aggiorni a mano e come disattivare gli aggiornamenti o scegliere il canale.
i18n_source_sha: a8591285ca512cd52eed95affcf6d6c1ae2f30a5
---

# Aggiornamenti {#updates}

Un Runner installato dalle release su GitHub si aggiorna da solo se usa l'installer di Windows (.msi) o uno degli archivi per Linux (.tar.gz). Il pacchetto .deb e lo zip per Windows no: li aggiorni a mano. Dopo un aggiornamento il Runner non va collegato di nuovo.

Le versioni 0.6.x e precedenti non si aggiornano da sole. Installa una volta a mano una versione più recente; da quel momento le installazioni elencate qui sotto si aggiornano da sole.

## Cosa si aggiorna da solo {#what-updates-itself}

| Installazione | Si aggiorna da sola | Cosa succede |
| --- | --- | --- |
| Installer di Windows (.msi) | Sì | Installa in silenzio quando l'app è inattiva, poi riavvia il Runner. |
| Zip per Windows | No | Il Runner ti avvisa che esiste una nuova versione. |
| Archivio desktop per Linux (`reelbolt-runner-desktop_…tar.gz`) | Sì | Sostituisce l'intero pacchetto, poi l'app si riavvia da sola. |
| Archivio da riga di comando per Linux (`reelbolt-runner-…tar.gz`) | Sì | Sostituisce l'intero pacchetto, poi si ferma. Lo riavvia il tuo gestore di servizi. |
| Pacchetto .deb | No | Il Runner ti avvisa che esiste una nuova versione. |

Il Runner fa il primo controllo entro pochi minuti dall'avvio, poi ogni sei ore per impostazione predefinita. Non interrompe mai un job. L'app desktop aspetta anche che nessuna finestra dell'editor sia aperta e che l'engine locale sia inattivo. Su Windows l'aggiornamento aspetta anche finché un altro processo del Runner della stessa installazione è occupato.

## Tenere in esecuzione un Runner senza interfaccia su Linux {#keep-a-headless-runner-running-on-linux}

Dopo un aggiornamento, `reelbolt-runner run` si ferma e non si riavvia da solo. Eseguilo con un gestore di servizi che lo riavvii, come un'unità **utente** di systemd con `Restart=always`. Salva questo file come `~/.config/systemd/user/reelbolt-runner.service` e cambia i percorsi se hai estratto l'archivio altrove:

```ini
[Unit]
Description=ReelBolt Runner

[Service]
Environment=PATH=%h/.local/opt/reelbolt-runner:/usr/local/bin:/usr/bin:/bin
ExecStart=%h/.local/opt/reelbolt-runner/reelbolt-runner run
Restart=always

[Install]
WantedBy=default.target
```

Poi abilitalo:

```sh
systemctl --user daemon-reload
systemctl --user enable --now reelbolt-runner
```

## Cosa viene controllato {#what-is-checked}

La nuova versione arriva dalle release su GitHub. Prima di installare qualsiasi cosa, il Runner controlla che l'elenco dei file sia firmato da ReelBolt e che lo SHA-256 del download corrisponda. Non installa mai una versione più vecchia sopra una più recente. Un file che non supera un controllo viene scartato. Gli installer per Windows non hanno la firma del codice.

## Scegliere il canale o disattivare gli aggiornamenti {#choose-a-channel-or-turn-updates-off}

- **Nell'app desktop:** in **Impostazioni**, disattiva **installa gli aggiornamenti automaticamente**, oppure attiva **Ricevi le versioni anticipate** per il canale `beta`.
- **In `runner.json`** (`%AppData%\ReelBolt` su Windows, `~/.config/ReelBolt` su Linux): imposta `"autoUpdate": false` per disattivare gli aggiornamenti, oppure `"updateChannel"` su `stable` (predefinito) o `beta`.
- **Per una sola esecuzione da riga di comando:** `reelbolt-runner run --no-auto-update`.

Per vedere cosa è disponibile e come è installata la tua copia:

```sh
reelbolt-runner update --check
```

## Aggiornare a mano {#update-by-hand}

- **Windows:** chiudi il Runner, scarica il nuovo file da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release su GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner/vX.Y.Z`), [controlla il suo checksum](verify-download.md) e installalo. Se Windows rifiuta di installare sopra la vecchia versione, disinstalla prima quella vecchia (vedi [Disinstallare](uninstall.md)).
- **.deb:** scarica il nuovo pacchetto ed esegui di nuovo `sudo apt install ./reelbolt-runner_<version>_amd64.deb`.
- **tar.gz:** scarica il nuovo archivio ed estrailo sopra la vecchia cartella.

## Se un aggiornamento fallisce {#if-an-update-fails}

Il Runner continua a funzionare. Un controllo o un download non riuscito viene ritentato più tardi. Se un'installazione fallisce, il Runner prova quella versione fino a tre volte, poi aspetta una release più recente. Se l'installer di Windows chiede un riavvio, riavvia il computer per completare l'aggiornamento. `reelbolt-runner update --check` indica quale di questi casi si è verificato.

## Tornare a una versione precedente {#go-back-to-an-older-version}

Con un'installazione da archivio su Linux, ripristina la versione sostituita dall'ultimo aggiornamento:

```sh
reelbolt-runner update --rollback
```

Negli altri casi, installa a mano il file più vecchio. Windows rifiuta di installare una versione più vecchia sopra una più recente, quindi disinstalla prima. Per restare su quella versione, disattiva gli aggiornamenti.

## Controlla la tua versione {#check-your-version}

```sh
reelbolt-runner version
```
