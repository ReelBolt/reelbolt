---
title: Taglia i silenzi
sidebar_position: 19
description: Taglia, accorcia, imbottisci o silenzia le pause del tuo girato, e i limiti che tengono un taglio molto lungo veloce e sicuro.
i18n_source_sha: 10de57206819172d28b80daf79eedbb05c1937d7
---

# Taglia i silenzi {#trim-the-silences}

L'editor trova le pause del tuo girato e può rimuoverle, accorciarle, lasciare un po' d'aria intorno alla voce o silenziarle. Ogni modalità è un solo passo di annullamento.

## Prima di iniziare {#before-you-start}

I silenzi vengono dall'analisi del file stesso. Se una clip non è stata analizzata, l'editor lo dice e propone di analizzare prima il file; le pause compaiono qui quando l'analisi è finita. Vedi [Pulisci l'audio](./clean-your-audio.md).

## Rimuovi il silenzio {#remove-silence}

Seleziona una clip e scegli **Rimuovi il silenzio**. La finestra elenca i silenzi misurati sulla traccia della clip e ti lascia impostare quanti fotogrammi tenere su ogni lato della voce e quanto deve essere breve una pausa per essere ignorata. Il riepilogo dice quante pause, quanti fotogrammi e se il suono collegato viene tagliato con l'immagine. Premi **Rimuovi** e l'intero taglio è un solo annullamento.

**Taglia il silenzio** nel menu della clip offre quattro modalità:

| Modalità | Cosa fa |
| --- | --- |
| **Rimuovi il silenzio** | Taglia via le pause. |
| **Accorcia i silenzi lunghi** | Accorcia un silenzio più lungo del limite che imposti. |
| **Lascia un po' d'aria** | Tiene una quantità d'aria su entrambi i lati della voce. |
| **Silenzia il suono** | Silenzia il suono e lascia l'immagine dov'è. |

Puoi impostare il silenzio più breve su cui agire, l'aria da tenere, il silenzio più lungo per Accorcia e se agire su tutti i silenzi, solo su quelli prima della voce o solo su quelli dopo. **Solo le sorgenti delle clip selezionate** limita il taglio alle clip che hai selezionato. Niente cambia finché non applichi, e il risultato è riportato dopo.

## I limiti {#the-limits}

Un taglio è pianificato su un elenco limitato di pause, quindi una sorgente molto lunga non può far lavorare l'editor o il server senza fine:

- **20.000 pause per sorgente.**
- **50.000 pause per richiesta.**

Se la tua selezione supera uno dei due limiti, il taglio è rifiutato **prima di fare qualsiasi lavoro**. La risposta è un `422` che nomina il limite e il numero di pause (`SILENCE_TRIM_TOO_MANY_GAPS`), e non si taglia niente. Un elenco che era già stato limitato riporta il limite senza un conteggio. Le pause non vengono mai troncate in silenzio.

Se rimuovere così tante pause rendesse il documento della timeline troppo grande, il taglio si ferma ed è rifiutato allo stesso modo, con `SILENCE_TRIM_TOO_LARGE` che nomina il limite del documento.

Il limite per sorgente è generoso: un'ora di parlato fitto ha una pausa circa ogni mezzo secondo, all'incirca 7.200 pause, quindi 20.000 coprono circa due ore e mezza di una sorgente.

## Annulla {#undo}

Ogni modalità è un'azione nella lista Cronologia. **Annulla** riporta indietro l'intero taglio, compreso il suono collegato che ha tagliato o silenziato.
