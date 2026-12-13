---
title: Verificare un download
sidebar_position: 7
description: Controlla che un download del ReelBolt Runner sia il file pubblicato da ReelBolt, usando l'elenco firmato dei checksum SHA-256 della release.
i18n_source_sha: 295b70031101e8f8bf98984421d402b84b303f25
---

# Verificare un download {#verify-a-download}

Ogni release del runner su [GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner-vX.Y.Z`) ha un file `SHA256SUMS`, e [reelbolt.ai/download](https://reelbolt.ai/download) mostra gli stessi checksum. Confronta il checksum del tuo file con quello indicato. Se sono diversi, elimina il file e scaricalo di nuovo.

L'elenco è firmato con la chiave di rilascio di ReelBolt (`SHA256SUMS.sig`). Controlla prima la firma, così sai che l'elenco è di ReelBolt, poi controlla il tuo file rispetto all'elenco. I file per Windows in sé non sono firmati come codice.

## Controlla la firma dell'elenco {#check-the-signature-of-the-list}

Scarica `SHA256SUMS` e `SHA256SUMS.sig` dalla release, e `release-signing.pub` dalla cartella `cli` del repository del codice sorgente. Poi esegui:

```sh
ssh-keygen -Y verify -f release-signing.pub -I release@reelbolt.ai -n reelbolt-release \
  -s SHA256SUMS.sig < SHA256SUMS
```

Stampa "Good signature" quando l'elenco è autentico. Altrimenti elimina i file e scaricali di nuovo.

## Windows (PowerShell) {#windows-powershell}

```powershell
Get-FileHash .\reelbolt-runner-<version>-windows-amd64.msi -Algorithm SHA256
```

Usa il nome esatto del file che hai scaricato (`.msi` o `.zip`).

## Linux {#linux}

```sh
sha256sum reelbolt-runner_<version>_amd64.deb
sha256sum reelbolt-runner-<version>-linux-amd64.tar.gz
```

Oppure, con `SHA256SUMS` nella stessa cartella, controlla in una volta tutti i file scaricati:

```sh
sha256sum -c --ignore-missing SHA256SUMS
```

Il lungo valore esadecimale deve coincidere esattamente con quello indicato.

## Firma di Windows {#windows-signature}

I file per Windows non sono firmati come codice, quindi la scheda **Firme digitali** nelle proprietà del file è vuota. Per l'avviso di SmartScreen vedi [Installare su Windows](install-windows.md).
