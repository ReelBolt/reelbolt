---
title: Installare su Windows
sidebar_position: 2
description: Installa il ReelBolt Runner su Windows 10 o 11 e cosa aspettarti dall'avviso di Windows SmartScreen.
i18n_source_sha: c4ee13728e8a0cb7cc32cfa7961468fb33dbe428
---

# Installare su Windows {#install-on-windows}

1. Scarica il file per Windows (si chiama `reelbolt-runner-<version>-windows-amd64` e termina in `.msi` o `.zip`) da [reelbolt.ai/download](https://reelbolt.ai/download) o dalle [release di ReelBolt su GitHub](https://github.com/ReelBolt/reelbolt/releases) (release con tag `runner/vX.Y.Z`).
2. Facoltativo ma consigliato: [controlla il download](verify-download.md).
3. Apri il file e segui le indicazioni. Il Runner si installa solo per il tuo utente, in `%LOCALAPPDATA%\ReelBolt\Runner`. Non chiede i diritti di amministratore e non installa un servizio in background.
4. Avvia **ReelBolt Runner** dal menu Start, poi [collegalo](pairing.md).

Il pacchetto è solo per Windows x64. Contiene il runner di calcolo, che prende il lavoro media delle tue esecuzioni ospitate, e il [motore locale e l'editor locale](../local-editor.md#windows).

## L'avviso di SmartScreen {#the-smartscreen-warning}

I file per Windows **non sono firmati** in questa release. Windows SmartScreen avvisa per i programmi senza firma dell'editore, quindi probabilmente vedrai **"Windows ha protetto il PC"**. È normale per queste build e di per sé non significa che qualcosa non vada.

Poiché non c'è una firma da controllare, il [checksum](verify-download.md) è il modo per confermare che il file sia quello pubblicato da ReelBolt. Confrontalo prima di installare. I file si chiamano con `-unsigned` nel nome, così lo vedi prima di aprirli.

Se il checksum coincide e vuoi andare avanti:

1. Clicca **Ulteriori informazioni**. L'editore risulta sconosciuto.
2. Clicca **Esegui comunque**.

Se il checksum non coincide, elimina il file e non installarlo.

## Aggiorna {#update}

La release Windows non firmata può scaricare da sola gli aggiornamenti: accetta solo file elencati in un manifest firmato con la chiave di rilascio di ReelBolt e il cui SHA-256 corrisponde. Per aggiornare a mano, scarica il nuovo file e installalo sopra il vecchio. Vedi [Aggiornamenti](updates.md).
