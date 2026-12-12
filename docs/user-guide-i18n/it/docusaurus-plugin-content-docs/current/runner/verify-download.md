---
title: Verificare un download
sidebar_position: 7
description: Controlla che un download del ReelBolt Runner sia il file pubblicato da ReelBolt, usando l'elenco firmato dei checksum SHA-256 della release.
i18n_source_sha: ccbd9dc86224e7ce59ab953a59ee1ebe27d61024
---

# Verificare un download {#verify-a-download}

Ogni release del runner su [GitHub](https://github.com/ReelBolt/reelbolt/releases) (tag `runner-vX.Y.Z`) ha un file `SHA256SUMS`, e [reelbolt.ai/download](https://reelbolt.ai/download) mostra gli stessi checksum. Confronta il checksum del tuo file con quello indicato. Se sono diversi, elimina il file e scaricalo di nuovo.

L'elenco è firmato con la chiave di rilascio di ReelBolt (`SHA256SUMS.sig`). Controlla prima la firma, così sai che l'elenco è di ReelBolt, poi controlla il tuo file rispetto all'elenco. I file per Windows in sé non sono firmati come codice.

Le release sono firmate anche con cosign, quando il job di rilascio lo aveva a disposizione: ogni file e `SHA256SUMS` hanno un bundle `*.sigstore.json`. Se usi cosign, puoi controllare l'elenco rispetto al workflow di rilascio del repository:

```sh
cosign verify-blob SHA256SUMS --bundle SHA256SUMS.sigstore.json \
  --certificate-identity "https://github.com/ReelBolt/reelbolt/.github/workflows/runner-release.yml@refs/tags/runner-vX.Y.Z" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

Se una release non ha il bundle, usa il controllo con `SHA256SUMS.sig` qui sopra.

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

Usa il nome esatto del file che hai scaricato (`.msi` o `.zip`). Le release Windows non firmate hanno `-unsigned` nel nome del file, per esempio `reelbolt-runner-<version>-windows-amd64-unsigned.msi`.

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
