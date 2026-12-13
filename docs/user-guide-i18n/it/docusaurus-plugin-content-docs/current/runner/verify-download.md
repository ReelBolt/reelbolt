---
title: Verificare un download
sidebar_position: 7
description: Controlla che un download del ReelBolt Runner sia il file pubblicato da ReelBolt, usando l'elenco firmato dei checksum SHA-256 della release.
i18n_source_sha: ec6484791b18fdb98af5b3449d2a0514cf2b07b8
---

# Verificare un download {#verify-a-download}

Ogni release del runner su [GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner/vX.Y.Z`) ha un file `SHA256SUMS`, e [reelbolt.ai/download](https://reelbolt.ai/download) mostra gli stessi checksum. Confronta il checksum del tuo file con quello indicato. Se sono diversi, elimina il file e scaricalo di nuovo.

L'elenco è firmato dalla build pubblica di ReelBolt (`SHA256SUMS.sigstore.bundle`). Controlla prima la firma, così sai che l'elenco è di ReelBolt, poi controlla il tuo file con l'elenco. I file per Windows in sé non sono firmati.

## Controlla la firma dell'elenco {#check-the-signature-of-the-list}

Scarica `SHA256SUMS` e `SHA256SUMS.sigstore.bundle` dalla release. Poi esegui:

Sostituisci `X.Y.Z` con il numero di versione della release che hai scaricato.

```sh
cosign verify-blob \
  --bundle SHA256SUMS.sigstore.bundle \
  --certificate-identity 'https://github.com/ReelBolt/reelbolt/.github/workflows/runner-github-release.yml@refs/tags/runner/vX.Y.Z' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository ReelBolt/reelbolt \
  --certificate-github-workflow-trigger push \
  SHA256SUMS
```

Stampa `Verified OK` quando l'elenco è autentico. Se non lo stampa, elimina i file e scaricali di nuovo. `cosign` è un programma gratuito: [installalo da Sigstore](https://docs.sigstore.dev/cosign/system_config/installation/).

## Windows (PowerShell) {#windows-powershell}

```powershell
Get-FileHash .\reelbolt-runner-<version>-windows-amd64.msi -Algorithm SHA256
```


Usa il nome esatto del file che hai scaricato (`.msi` o `.zip`). Le release Windows non firmate hanno `-unsigned` nel nome, per esempio `reelbolt-runner-<versione>-windows-amd64-unsigned.msi`.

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
