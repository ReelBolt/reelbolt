---
title: Ancore, aggancio ed elementi non posizionati
sidebar_position: 18
description: A cosa può essere collegata una clip, come l'aggancio trova gli stessi punti e cosa significa l'etichetta Non posizionato.
i18n_source_sha: 482f65932bb53c2ba713437027f020b84ba39552
---

# Ancore, aggancio ed elementi non posizionati {#anchors-snapping-and-unplaced-items}

Un'ancora è un punto del tuo girato a cui un elemento può essere collegato: uno scatto, un evento, una parola, un battito, una pausa di silenzio o un marcatore. Collegare un titolo, un suono o una grafica a un'ancora lo tiene su quel momento quando il taglio attorno cambia.

## Aggancia a un'ancora {#snap-to-an-anchor}

Con l'aggancio attivo (`N`), il bordo di una clip, la testina e i punti di ingresso e uscita saltano alle ancore vicine mentre trascini, e un'etichetta dice a cosa si sono agganciati. La timeline si aggancia ai bordi delle clip, ai marcatori, alla testina, ai punti di ingresso e uscita e ai segni della corsia eventi quando è mostrata. Vedi [Pagine e pannelli](./pages-and-panels.md) e [La corsia eventi](./events-lane.md).

Un elemento che un assistente o uno script collega a un'ancora arriva sullo stesso fotogramma a cui si aggancia una persona, così puoi continuare a modificare a mano.

## Cosa succede quando il taglio si sposta {#what-happens-when-the-cut-moves}

- **L'ancora resta.** L'elemento si sposta con l'ancora e mantiene il suo posto nel montaggio.
- **L'ancora viene tagliata via.** L'elemento resta esattamente dove l'hai messo ed è segnato **Non posizionato**. Niente lo sposta automaticamente.

## L'etichetta Non posizionato {#the-unplaced-tag}

Una clip con l'etichetta Non posizionato la mostra sulla timeline. Seleziona la clip e apri le sue proprietà: l'ispettore dice che l'ancora non è più in questo taglio, la nomina, e dice che l'elemento resta dov'è. Lo stesso elenco è nella risposta `unplacedAnchors` della timeline.

Per posizionare di nuovo l'elemento, riporta l'ancora nel taglio. L'etichetta sparisce al salvataggio successivo; non devi modificare l'elemento.

## Su un telefono {#on-a-phone}

**Aggancio** è nel pannello **Altro** della clip. L'etichetta Non posizionato compare sulla clip quando c'è spazio; apri le proprietà della clip per leggere perché non è posizionata.
