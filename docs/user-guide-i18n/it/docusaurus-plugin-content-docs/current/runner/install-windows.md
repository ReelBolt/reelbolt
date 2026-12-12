---
title: Installare su Windows
sidebar_position: 2
description: Installa il ReelBolt Runner su Windows 10 o 11 e cosa aspettarti dall'avviso di Windows SmartScreen.
i18n_source_sha: 148fcbf663de1983c7453d4367060b303de0f93d
---

# Installare su Windows {#install-on-windows}

1. Scarica il file per Windows (si chiama `reelbolt-runner-<version>-windows-amd64` e termina in `.msi` o `.zip`) da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases) (release con tag `runner-vX.Y.Z`).
2. Facoltativo ma consigliato: [controlla il download](verify-download.md).
3. Apri il file e segui le indicazioni. Il Runner si installa solo per il tuo utente, in `%LOCALAPPDATA%\ReelBolt\Runner`. Non chiede i diritti di amministratore e non installa un servizio in background.
4. Avvia **ReelBolt Runner** dal menu Start, poi [collegalo](pairing.md).

## L'avviso di SmartScreen {#the-smartscreen-warning}

I file per Windows **non sono ancora firmati**. Windows SmartScreen avvisa per i programmi senza firma dell'editore, quindi probabilmente vedrai **"Windows ha protetto il PC"**. È normale per queste build e di per sé non significa che qualcosa non vada.

I file hanno `-unsigned` nel nome, così lo vedi prima ancora di aprirli. Poiché non c'è una firma da controllare, il [checksum](verify-download.md) è il modo per confermare che il file sia quello pubblicato da ReelBolt. Confrontalo prima di installare.

Se il checksum coincide e vuoi andare avanti:

1. Clicca **Ulteriori informazioni**. L'editore risulta sconosciuto.
2. Clicca **Esegui comunque**.

Se il checksum non coincide, elimina il file e non installarlo.

## Aggiorna {#update}

Queste build non si aggiornano ancora da sole. Per aggiornare, scarica il nuovo file, disinstalla la vecchia versione se Windows lo chiede e installa quella nuova. Vedi [Aggiornamenti](updates.md).
