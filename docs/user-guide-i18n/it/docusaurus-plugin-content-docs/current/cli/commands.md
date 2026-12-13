---
title: Comandi per argomento
sidebar_position: 3
description: Come si chiamano i comandi reelbolt, con i comandi per timeline, media, eventi video e flussi di lavoro e cosa aspettarti quando qualcosa è cambiato sul server.
i18n_source_sha: aeb77a96e7bf3a9bd4e77d03f431abab585b7916
---

# Comandi per argomento {#commands-by-topic}

Ogni operazione dell'[API](/api/index.md) ha un comando: `reelbolt <argomento> <azione> [opzioni]`. Esegui `reelbolt <argomento> --help` per vedere le azioni di un argomento e `reelbolt <argomento> <azione> --help` per le sue opzioni, un esempio e i permessi necessari.

## Come funzionano i nomi {#how-the-names-work}

- L'argomento è la prima parola: `projects`, `files`, `timelines`, `pictures`, `media`, `workflows`, `runs`.
- Un'azione più lunga si scrive con i trattini: `reelbolt timelines ops-apply`.
- Un id è un'opzione che porta il nome di ciò che è: `--project`, `--timeline`, `--workflow`. Se preferisci, aggiungi `-id`: `--project-id`. L'id di un file è `--file-id`, perché `--file` legge una richiesta da un file.
- Il corpo di una richiesta arriva da `--file`, `--stdin` o `--body`. Usa `--file` per i corpi grandi; il file deve stare nella cartella indicata da `--payload-root`, obbligatoria per i corpi da file.

## Target {#targets}

Per impostazione predefinita la riga di comando parla con il server ReelBolt ospitato. Un target con nome può puntarla al servizio ospitato o a un motore locale sul tuo computer. `reelbolt target list`, `add`, `use` e `remove` li gestiscono; `--target` o `REELBOLT_TARGET` ne sceglie uno per un singolo comando. Vedi [Esegui ReelBolt sulla tua macchina](../local-engine.md) per entrambi, compresi i comandi propri del motore locale (`reelbolt engine start`, `status`, `logs` e `stop`) e ciò che non serve.

## Timeline {#timelines}

- `reelbolt timelines get --project <id> --timeline <id>` mostra una timeline e la sua revisione.
- `reelbolt timelines ops-apply --project <id> --timeline <id> --file ops.json` applica le modifiche. Il file deve indicare quale revisione hai letto (`baseRevision`). Se nel frattempo qualcuno ha cambiato la timeline, il comando si ferma con il codice `STALE_REVISION` e la revisione attuale, ed esce con 4. Rileggi la timeline e riprova.
- `reelbolt timelines render` avvia un render e `reelbolt renders watch <execution> --project <id> --timeline <id>` lo segue.

## Media {#media}

- `reelbolt media beats --project <id> --media-ref <ref>` restituisce i battiti di una clip. Se la clip non è ancora stata analizzata, si ferma con `analysis_not_ready` ed esce con 4. Riprova più tardi; il comando non aspetta.
- `reelbolt media events-list` e `reelbolt media events-window` leggono gli eventi video.

## Immagini {#pictures}

L'argomento è `picture-documents`; funzionano anche `picture` e `pictures`.

- `reelbolt pictures list --project <id>` elenca le immagini di un progetto, dalla più recente. Accetta `--limit` (predefinito 50, al massimo 200) e `--cursor`; quando ce ne sono altre, la risposta contiene `nextCursor` e lo passi come `--cursor`. `reelbolt pictures exports-list` si sfoglia allo stesso modo.
- `reelbolt pictures ops-apply --project <id> --document <id> --file ops.json` applica fino a 100 modifiche come un'unica modifica che avviene tutta o per nulla. Il file deve indicare quale revisione hai letto (`baseRevision`). La risposta include `inverse`; inviala come corpo del successivo `ops-apply` per annullare il gruppo. Come gli altri file di corpo, deve stare dentro `--payload-root`.
- `reelbolt pictures check --project <id> --document <id>` è un controllo gratuito per testo fuori dall'area dell'immagine o poco leggibile, e per livelli nascosti o vuoti.
- Altri verbi: `create`, `get`, `canvas-update`, `duplicate`, `delete`, `layers-add-text`, `layers-add-from-file`, `layers-edit`, `layers-delete`, `layers-delete-many`, `layers-image`, `layers-matte-set`, `layers-matte-delete`, `exports-create`, `tools`, `look`, `operations-quote`, `operations-run`, `subjects-quote`, `subjects-cut-out`, `graphics-quote`, `graphics-create` e `graphics-get`. Esegui un verbo di stima prima del suo corrispondente a pagamento.
- `reelbolt files picture-usage --project <id> --file-id <id>` dice quante immagini mostrano la foto di un file.

## Flussi di lavoro {#workflows}

- `reelbolt workflows get` legge un flusso di lavoro e `reelbolt workflows update` ne salva le modifiche.

## Se manca un comando {#if-a-command-is-missing}

Un server più recente può offrire operazioni che questa versione non conosce ancora. `reelbolt api list` mostra tutte le operazioni offerte dal server e `reelbolt api call <operazione>` le esegue. `reelbolt doctor` dice se i comandi su cui si basano i tuoi strumenti esistono sul server.
