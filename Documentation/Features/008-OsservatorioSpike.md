# eCommerce.Inventory - 008 Osservatorio degli spike Cardmarket → Card Trader

> Stato: **Fase 0 in produzione** dal 2026-12-09, filtri verificati il 2026-12-16. Solo raccolta dati, nessun acquisto
> né avviso. Valutazione a inizio gennaio 2027.
>
> Implementazione: `SpikeWatchService` (segnali dal listino, letture CT), chiamato da `CardmarketImportWorker`
> dopo l'import (segnali) e a fine giro (letture CT); il listino arriva da `CardmarketPriceImportService.LastPriceGuide`,
> senza riscaricarlo. Migration `AddSpikeWatch`. Configurazione in `SpikeWatch` di `appsettings.json`.

---

## 1. Descrizione

**Titolo feature:** Osservatorio degli spike
**Priorità:** Media

Quando una carta singola schizza su Cardmarket, si vuole sapere se su Card Trader il prezzo resta indietro
abbastanza a lungo da comprare su Cardmarket e rivendere su Card Trader con un guadagno. Oggi non si può
misurare: lo storico dei prezzi Card Trader esiste solo per le carte che l'utente ha in vendita (scritto
dall'autopricer in `PriceChangeLogs`).

La Fase 0 raccoglie i dati per 3-4 settimane e risponde a una sola domanda: **dopo uno spike su CM,
quanto vale la differenza fra il prezzo di vendita su CT (netto) e il prezzo d'acquisto su CM, giorno per
giorno, per 14 giorni?** Le fasi successive si decidono solo se la finestra c'è.

### Cosa ha mostrato l'analisi del 2026-12-09

- Regola provata: `Avg1 ≥ 2 × Avg30`, `Avg30 ≥ 1 €`, `Trend ≥ 1 €`. Circa **12 segnali al giorno** sulle
  singole seguite (espansioni degli ultimi 12 mesi), 249 carte dal 08/10 al 09/12.
- **Come segnale per comprare e tenere, il listino CM arriva tardi**: su 200 carte, solo il 9% ha visto
  il trend CM salire di un altro 30% nei 14 giorni dopo il segnale; il 38% è rientrato sotto il +10%.
  Molti segnali sono una sola vendita anomala (`Avg1` a 10,00 € tondi). Con conferma su `Avg7 ≥ 1,5 × Avg30`
  il rumore cala molto (14 carte, 1 rientrata) ma il segnale arriva ancora più tardi.
- **Abbinamento CM → CT già possibile**: 242 carte su 249 hanno il blueprint (`Blueprints.CardMarketIds`).
- **Lo scarto CT/CM non è misurabile oggi**: prezzi CT nel tempo solo per 29 carte, utili per 5.

---

## 2. Componenti Coinvolti

- [x] Backend (Infrastructure: servizio e worker)
- [ ] Frontend (non in Fase 0: si analizza con query)
- [x] Database (nuova migration)
- [x] Integrazione esterna (Card Trader API, sola lettura del marketplace)

---

## 3. Modello Dati

### `SpikeWatch` — una riga per carta segnalata

| Campo | Tipo C# | Note |
|-------|---------|------|
| Id | int | |
| IdProduct | int | Prodotto Cardmarket |
| BlueprintId | int | Blueprint locale (da `CardMarketIds`) |
| SignalDate | DateOnly | Giorno del listino che ha fatto scattare il segnale |
| Avg1, Avg7, Avg30, Trend, Low | decimal? | Valori CM del giorno del segnale |
| EndsOn | DateOnly | `SignalDate + 14` |

Una carta già osservata non riparte finché la finestra precedente non è chiusa.

### `SpikeWatchReading` — una lettura al giorno per carta osservata

| Campo | Tipo C# | Note |
|-------|---------|------|
| Id | int | |
| SpikeWatchId | int | |
| Date | DateOnly | |
| CmTrend, CmLow, CmAvg1 | decimal? | Dal listino del giorno (anche per le carte vecchie, che oggi non hanno storico) |
| CtLowest, CtSecond | decimal? | Prima e seconda offerta CT, scala vetrina |
| CtZeroLowest, CtZeroSecond | decimal? | Le stesse, solo venditori Card Trader Zero |
| CtOffers | int | Numero di offerte comparabili |

Offerte comparabili: **non foil, in qualsiasi lingua e condizione** (dal 13/12; prima solo NM inglese).
Quando una carta sale si vendono bene anche le copie meno belle, e conta il prezzo d'acquisto; il listino CM
mescola comunque lingue e condizioni. Fuori gradate, firmate e alterate. Il foil resta fuori dalla Fase 0: il
listino CM non ha `Avg1` per il foil.

### Migration necessaria
- [x] Sì — `AddSpikeWatch`

---

## 4. Endpoint API

Nessuno in Fase 0. Al massimo un `POST /api/spike-watch/run` per lanciare il giro a mano.

---

## 5. Approccio Tecnico

1. **Segnali**: alla fine dell'import delle 07:00 (`CardmarketImportWorker`), sul listino **completo**
   del giorno, già in memoria, non solo sulle singole seguite. Così entrano anche le carte vecchie, dove
   le speculazioni sono più frequenti. Si tengono solo le carte con un blueprint CT, fino a un **tetto di
   30 nuove al giorno** (prima quelle con `Avg30` più alto) e con `Avg30` fino a **100 €** (`MaxAvg30`).
   Il primo giro (11/12) ha trovato 874 segnali sul listino completo, 769 con un blueprint CT; senza il tetto
   di prezzo i 30 posti sono andati tutti a Power e dual di Alpha/Beta (Avg30 500-7.600 €), senza offerte NM
   inglesi su CT. Il 12/12, col tetto, 30 carte da 43-97 € ma ancora pezzi da collezione (Alpha/Beta, terre
   cinesi alternative, Oversized, promo): solo 9 con offerte NM inglesi su CT. Dal 13/12 solo carte di
   **espansioni uscite dall'inizio del formato Modern** (`MinReleaseDate` 2003-07-28, Ottava Edizione). Le
   espansioni Card Trader senza data che sono varianti di un set (Collectors "c", promo "p", prerelease "pre")
   prendono la data del set base; le altre senza data (The List, Mystery Booster) restano fuori.
   Il 15/12, col filtro Modern: 881 segnali, 389 abbinati, 15 carte su 30 con offerte CT, ma 12 posti alle
   Art Series. Dal 15/12 sono escluse le espansioni con "Art Series" nel nome (40 espansioni).
   Il 16/12: 15 carte su 30 con offerte CT, ma 16 posti a varianti Prerelease e Collectors, che esistono
   quasi solo foil e quindi non hanno offerte non foil da confrontare. Dal 17/12 sono escluse anche le
   espansioni il cui nome finisce con "Prerelease", "Collectors" o "Collector". Il 18/12: 140 abbinati,
   27 carte su 30 con offerte CT, 26 con la seconda offerta CT Zero.
2. **Letture CT**: per ogni carta osservata, `GetMarketplaceProductsAsync(blueprint)` nei giorni 0, 1, 2,
   3, 5, 7, 10, 14 dal segnale (8 letture invece di 15). A regime circa 100 chiamate al giorno, 5 minuti
   del limite di 20 al minuto, con la stessa coda e la precedenza alla maschera già esistenti.
3. **Letture CM**: dal listino del giorno, per ogni carta osservata, senza chiamate in più.
4. **Orario**: subito dopo l'import delle 07:00, lontano dalla notturna dell'autopricer (01:00).

### File da creare
- `eCommerce.Inventory.Domain/Entities/SpikeWatch.cs`, `SpikeWatchReading.cs`
- `eCommerce.Inventory.Infrastructure/Services/SpikeWatchService.cs` (segnali + letture)
- Migration `AddSpikeWatch`

### File da modificare
- `CardmarketImportWorker.cs` (chiamata a fine giro), `CardmarketPriceImportService.cs` (esporre il listino del giorno)
- `ApplicationDbContext.cs`, `Program.cs` (registrazione del servizio)
- `appsettings.json`: `SpikeWatch:Enabled`, `MaxNewPerDay`, `ReadDays`, soglie

---

## 6. Criteri di Accettazione

- [ ] Ogni mattina nel log: segnali trovati sul listino completo, quanti abbinati a CT, quanti presi
- [ ] Le letture CT stanno nel limite senza rallentare la maschera "Nuovo Prodotto" più di oggi
- [ ] Dopo 3-4 settimane una query dice, per giorno dal segnale, quante carte avevano
      `CtZeroSecond × (1 − commissione) − CmTrend` sopra 0 e sopra il 20%

---

## 7. Note Tecniche

- **Il prezzo d'acquisto CM è approssimato**: `Trend` e `Low` del listino mescolano condizioni e lingue
  (in vari casi il `Low` è sopra il `Trend`). Il prezzo vero di una NM inglese si vede solo sul sito. Per la
  valutazione si usa il `Trend`, e i casi promettenti si controllano a mano su Cardmarket.
- **Costi non nei dati**: spedizione CM per singola carta e tempo di lavoro. Il risultato va letto con un
  margine (proposta: guadagno netto ≥ 20% e ≥ 2 € a carta).
- **Solo lettura**: niente acquisti, niente avvisi, niente modifiche alle inserzioni.
- **Fasi successive (solo se i dati mostrano la finestra)**: avviso con la lista delle carte; poi, a parte,
  il controllo delle carte già in vendita sottoprezzate su CT quando CM schizza; poi le notizie e i rumor
  come segnale anticipato.
