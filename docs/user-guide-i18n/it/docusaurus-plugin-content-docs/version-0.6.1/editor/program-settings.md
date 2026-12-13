---
title: "Impostazioni del programma: fade, loudness e adattamento dell'uscita"
sidebar_position: 22
description: Imposta i fade all'inizio e alla fine dell'intero video, controlla la sua loudness, capisci le sovrapposizioni solo del render e scegli come l'immagine si adatta al fotogramma.
i18n_source_sha: fca284db389a88fc738a1d8fe0cbdc1807cdff03
---

# Impostazioni del programma: fade, loudness e adattamento dell'uscita {#program-settings-fades-loudness-and-output-fit}

Queste impostazioni valgono per tutta la timeline, non per una singola clip. Apri **Impostazioni** nella pagina della timeline.

## Fade del programma {#program-fades}

I **Fade del programma** mettono un fade all'inizio e alla fine del video finito, con immagine e suono separati:

- **Immagine in** e **Immagine out**, in millisecondi.
- **Suono in** e **Suono out**, in millisecondi.
- **Colore del fade dell'immagine**: nessun colore, nero o bianco.

Ogni fade va da 0 a 600.000 ms, e 0 è nessuno. Un valore più lungo o negativo è rifiutato nel campo con il suo messaggio. **Applica** scrive una sola modifica annullabile. Un render di un intervallo, come l'anteprima di una parte della timeline, non ha un inizio o una fine propri e non disegna fade del programma.

## Loudness {#loudness}

La pagina Audio misura la loudness dell'intero mix, non del misuratore dal vivo, e la confronta con un obiettivo per dove si sentirà il video: streaming online, broadcast o social.

- **Allinea all'obiettivo** sposta i fader delle tracce della differenza e misura di nuovo. È un solo passo di annullamento.
- La timeline può portare una parola di loudness: off, streaming, broadcast o social.
- **Normalizza loudness** nella pagina Deliver imposta l'obiettivo per quel render.

Il render finito riporta la loudness misurata, il picco reale e l'intervallo. Vedi [Pulisci l'audio](./clean-your-audio.md) per il mixer stesso.

## Sovrapposizioni {#overlays}

Una sovrapposizione di media, come una scheda o un picture-in-picture, è composta nel render. Il visualizzatore la mostra in modo approssimativo (o segna la clip come render richiesto) e il video finito è il risultato esatto. Per aggiungerne una, usa **Metti sopra** come descritto in [Metti un video sopra un altro](./layer-videos.md); l'audio e l'opacità della sovrapposizione si impostano sulla clip.

## Adattamento dell'uscita {#output-fit}

**Politica di aspetto** dice cosa succede quando la forma di una clip è diversa dal fotogramma della timeline:

| Scelta | Cosa fa |
| --- | --- |
| **Adatta (letterbox)** | Mostra l'immagine intera e aggiunge bande ai lati o sopra e sotto. |
| **Riempi (ritaglia)** | Copre il fotogramma e taglia i bordi. |
| **Allunga** | Comprime o allunga l'immagine fino al fotogramma. |

La scelta è una sola modifica annullabile. Il compositore mostra in anteprima la nuova dimensione; il render è l'autorità. Risoluzione e frame rate si impostano nella stessa pagina.
