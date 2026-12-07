---
title: Fissa un'immagine su uno schermo
sidebar_position: 20
description: Metti un'immagine o un video su uno schermo tracciato in una clip, perché l'anteprima è approssimativa e cosa significa render richiesto.
i18n_source_sha: dece98fa350299f4c5d88a7ff68357c0ded893aa
---

# Fissa un'immagine su uno schermo {#pin-a-picture-to-a-screen}

Se una clip mostra un telefono, uno schermo di un portatile, un televisore o un poster, l'editor può sostituire ciò che c'è sopra con un'immagine o un video del tuo progetto. Lo schermo mantiene la sua forma, anche se è curvo o inclinato.

## Prima di iniziare {#before-you-start}

Il file della clip deve essere stato analizzato con il rilevamento schermi attivo. Se non lo è, il controllo dice **Serve l'analisi degli schermi** e ti dice di eseguire l'analisi video della clip con gli inserti su schermo attivi. Poi torna alla clip.

## Fissa uno schermo {#pin-a-screen}

1. Seleziona la clip e scegli **Fissa uno schermo**.
2. Scegli uno degli **schermi tracciati** della clip. Il controllo elenca ciascuno con la parte della clip in cui compare.
3. Scegli il contenuto: un'immagine o un video del progetto, oppure digita un riferimento (`ProjectFile:id` o `StepResult:id`).
4. Imposta **Superficie** (automatica, piatta o mesh per uno schermo curvo), **Matte** e **Riflessi** (come fa il render, oppure nessuno), e **Adattamento** (immagine intera, riempi lo schermo o allunga). **Overscan** tiene un piccolo margine attorno al bordo.
5. Premi **Fissa schermo**.

Il risultato è una sola azione annullabile. Se la timeline non ha una traccia Inserti, l'editor ne aggiunge una.

## L'anteprima è approssimativa {#the-preview-is-approximate}

Il controllo disegna gli angoli dello schermo tracciato sopra l'immagine, segnati **Approssimativo: il render risolve lo schermo esattamente.** L'inserto porta solo un intento — quale schermo, quale contenuto e come — e il renderer calcola gli angoli esatti, la mesh su uno schermo curvo, il matte e i riflessi quando esporta. Per questo l'inserto non ha maniglie degli angoli modificabili: trascinarle descriverebbe uno schermo diverso da quello che usa il render.

Un inserto a intento è segnato **render richiesto**: il visualizzatore non può mostrarne la geometria finale, quindi il video finito è l'autorità.

## Se rifiuta {#if-it-refuses}

- **Quello schermo non è nell'analisi di questa clip.** Scegli un altro schermo tracciato, oppure analizza di nuovo la clip con il rilevamento schermi attivo.
- **Lo schermo non è nella parte della clip che il taglio mostra.** Lo schermo compare solo in una parte tagliata via; riportala dentro o scegli un altro schermo.
- **Una timeline non ha la cronologia dei passaggi di un'esecuzione.** Usa un file del progetto o un risultato di un passaggio come contenuto; qui un passaggio non può essere usato come riferimento.

## Chiedi all'assistente {#ask-the-assistant}

Un assistente collegato a ReelBolt può fissare uno schermo con lo stesso strumento. Dà le stesse risposte e crea lo stesso tipo di inserto, così puoi continuare a mano.
