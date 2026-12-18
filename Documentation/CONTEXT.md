# eCommerce.Inventory - Contesto di Sessione

> Punto di partenza per ogni nuova sessione con Claude.
> Aggiornare dopo ogni sessione significativa.
> **Non è un documento di architettura** (quello è ARCHITECTURE.md) né uno storico (quello è CHANGELOG.md): è lo stato di oggi, per riprendere velocemente senza rileggere tutto. Quando una voce è chiusa, va tolta da qui.

---

## Stato Attuale

**Branch principale:** `master`
**Ultimo aggiornamento:** 2026-12-16
**Fase:** In produzione (uso quotidiano attivo)

### Cosa funziona adesso

**Piattaforma**
- Backend API come servizio Windows su `http://localhost:5152`, frontend Angular su IIS (`http://inventory.local`), SQL Server Express. Backup giornaliero automatico di database e applicazione
- Utente unico `admin` con JWT. **Ogni endpoint richiede il ruolo `Admin`** per criterio globale (`FallbackPolicy` in `Program.cs`). Le eccezioni sono dichiarate una per una: login, webhook Card Trader (firma HMAC obbligatoria), `/health`, `/health-ui`, `/metrics` e l'hub SignalR. La registrazione non esiste: gli account si creano a mano sul database. La password si cambia da `POST /api/auth/change-password`
- Le migration si applicano da sole all'avvio, in ogni ambiente
- Osservabilità: `/health` (database, Card Trader, Redis), `/metrics` Prometheus, tracing OpenTelemetry su console, Correlation ID nei log Serilog
- Rate limiter verso Card Trader (20 richieste al minuto, condiviso da tutta l'applicazione), con precedenza alle richieste della maschera "Nuovo Prodotto"

**Card Trader: sincronizzazione, inserzioni, ordini**
- Sincronizzazione di giochi, espansioni, blueprint, inserzioni e ordini, notturna (`ScheduledProductSyncWorker`) e manuale. Un fallimento di sezione marca l'intera sincronizzazione come fallita
- "Nuovo Prodotto": ricerca per nome, nome italiano e numero di raccolta; prezzo delle regole dell'autopricer già nel campo quando si sceglie la carta; descrizione Card Trader; pannello "Le mie inserzioni" per modificare quelle esistenti o chiuderle (cestino: su Card Trader subito, senza coda), con grafico dello storico prezzi e riferimento di mercato; link a Card Trader. Il prezzo d'acquisto si riempie dal Tag dell'acquisto
- Coda della maschera: un invio a Card Trader alla volta (PC o telefono); un secondo invio riceve un avviso
- Storico prezzi (`PriceHistoryEntries`) alimentato dalla sincronizzazione notturna, solo quando prezzo o quantità cambiano
- Ordini con griglia "Articoli da preparare". Card Trader Zero: le carte si preparano giorno per giorno dagli ordini `hub_pending`, e l'ordine "Ct connect" raccolto eredita la preparazione riga per riga
- **Lotti venduti fuori** (08/11, verificato con un lotto vero): pulsante "Lotto venduto fuori" nella pagina Ordini (sito, data, incasso, carte per Tag). Diventa un ordine pagato con ID negativo e stato `external`, senza commissione, che conta in report, "Venduto", Aperture e quota venduta del bulk
- Il webhook Card Trader non è raggiungibile dall'esterno (scelta, vedi sotto): al suo posto `OrderPollingWorker` legge gli ordini ogni 15 minuti, e le vendite nuove scalano la giacenza e riprezzano le copie rimaste

**Autopricer** (`/layout/pricing`), in modalità reale. Dettaglio in ARCHITECTURE.md
- Regole per fascia di prezzo con collocazione fra i venditori, scarto delle offerte anomale (MAD e rapporto sulla mediana), conversione fra prezzo di vetrina e incasso (sovrapprezzo Card Trader ricavato come differenza), guardrail asimmetrico con soglia in euro sotto cui non scatta
- Regole a ripiego: più regole sulla stessa fascia, provate in ordine di priorità quando il mercato non basta, con minimo di offerte e filtro venditori propri
- Carte "nuove", cioè mai prezzate: fascia ricalcolata sul prezzo proposto, niente guardrail
- Notturna alle 01:00 (`AutoPricing:RunTime`, si cambia solo nel file e serve un riavvio): carte di valore ogni notte, bulk a rotazione (2.000 blueprint a notte, ciclo di circa 9 giorni). Riprezzo subito dopo la pubblicazione dalla maschera, solo per le carte inviate a un prezzo diverso da quello delle regole. Esecuzione manuale in background con indicatore in alto
- Schede Regole, Anteprima (filtrabile, "Applica le selezionate"), Esecuzioni (filtro per Origine), Storico (griglia dei calcoli carta per carta, "Applica comunque" sulle bloccate dal guardrail)
- **Profilo in produzione, scelto dall'utente:** rialzo massimo 10.000%, ribasso massimo 80%, variazione libera 0,15 €, minimo 4 offerte comparabili, solo venditori Card Trader Zero. "N-esima più bassa" in tutte le fasce (2ª offerta, 3ª sopra 100 €), con ripieghi configurati

**Pagina "Acquisti": analisi dei prodotti sigillati.** Dettaglio in `Documentation/Features/004-AnalisiAcquistoProdotti.md`
- Dati: listino pubblico Cardmarket ogni mattina alle 07:00 (`CardmarketImportWorker`); catalogo sigillati e composizione delle buste da MTGJSON. Se il listino del giorno non è ancora uscito (succede circa un giorno su cinque, a volte per due giorni di fila), l'import si ritenta ogni 2 ore fino alle 20:00 (`CardmarketImport:RetryEveryMinutes`, `RetryUntil`, dal 10/12, verificato); un tentativo a vuoto non rifà il resto del giro
- Analisi uscita: convenienza fra formati, valore atteso dell'apertura (prezzi CM e CT affiancati, fattore "prezzo realizzato", quota venduta per fascia, costo per carta, costi di vendita 15%), decisione Apri / Tieni sigillato / Dati incompleti / Prezzo CM dubbio / Non giocabili. Trend CM fino a 0,05 € = prezzo di riempimento, quindi "Prezzo CM dubbio"
- Opportunità: classifica giornaliera di tutte le uscite, filtro "Resa massima %", piano d'acquisto su Card Trader per venditore, con "Metti nel carrello Card Trader" (via API, non compra) e "Apri tutti" su Card Trader o Cardmarket
- Aperture (bilancio reale per Tag) e Registro acquisti (ricerca su tutto il catalogo per nome Cardmarket, costo per carta, previsione salvata all'apertura, colonna "Oggi conviene" per i non aperti, sul prezzo pagato e aggiornata ogni mattina con la classifica delle 07:00: Apri o Vendi sigillato appena la strada migliore ripaga il prezzo, altrimenti Tieni; colonna "Venduto": incassato netto delle carte vendute col Tag, diviso in proporzione al costo fra gli acquisti con lo stesso Tag, verde se ha ripagato il Totale e rosso se no, con le vendite CT Zero che entrano a settimana con l'ordine "Ct connect" pagato; colonna "Ripagato %" per ordinare e filtrare i ripagati; link CT e CM accanto al nome del prodotto)
- Avvisi: regole per prodotto o per gruppo, campanella ed email di riepilogo (SMTP configurato) con i link Card Trader e Cardmarket di ogni prodotto. Gli avvisi di apertura ignorano le rese oltre il 300%. Dal 14/12 (verificato): un prodotto uscito dalla condizione resta ricordato 14 giorni e se rientra prima non si rinotifica; "prezzo al minimo" solo con un calo di almeno l'1%; i prodotti già comprati e chiusi si segnalano lo stesso, con "ne hai già N chiusi"
- Carte Secret Lair con già 5 o più copie in vendita (foil e non foil insieme): nel valore dell'apertura contano zero (`Purchasing:Analysis:SecretLairOverstockCopies`, dal 20/11, verificato). Vale per classifica, Opportunità, Budget, avvisi e "Oggi conviene"
- Secret Lair: retrospettiva dei drop comprati; negozio Wizards letto alle 8, 14 e 20 con avviso per ogni superdrop nuovo; valutazione del drop prima dell'acquisto (Compra / Al limite / Lascia). I drop con la vendita finita sono "Vendita chiusa" (il catalogo Wizards li tiene con una scorta di comodo); "In negozio" mostra solo i drop acquistabili, e per gli altri la stima dice "Non acquistabile"
- Magazzino: sigillati segnati "Da tenere" nel registro, con valore di oggi e guadagno latente (feature 005)

**Pianificatore del budget** (scheda "Budget" della pagina Acquisti, il fulcro del blocco Acquisti per l'utente). Dettaglio in `Documentation/Features/007-PianificatoreBudget.md`
- **Per venditore** (vista principale): per ogni venditore Card Trader (offerte di 110 espansioni lette in circa 7 minuti), il carrello Card Trader Zero e ogni venditore Cardmarket incollato, l'ordine da fare con una sola spedizione: traino ≥ 50%, altre aperture ≥ 33%, tenuti a non oltre il trend +10% solo insieme a un'apertura, guadagno netto ≥ 20% della spesa per aprire, dentro il budget. Venditori per guadagno netto, "nel budget" quelli che ci stanno in quell'ordine; Wizards a parte con il suo importo (500 €). Soglie, budget, negozi e spedizioni modificabili con ricalcolo immediato ("Aggiorna"). "Scelgo questo" con il totale della combinazione e i prodotti che si comprerebbero due volte ("anche in"). L'ultima lettura è salvata nel database e si riapre dopo i riavvii, con la sua data
- **Venditori Cardmarket incollati**: dal campo si aprono le pagine delle offerte del venditore in inglese; l'utente copia e incolla, o tocca il preferito "Manda all'app" sulla pagina aperta (dal 28/11; la lettura automatica è bloccata da Cloudflare e vietata, anche lo scorrere delle pagine da solo). Si leggono prezzo, spedizione dell'articolo, quantità, commento; il venditore resta finché non lo si toglie, la pagina 1 reincollata sostituisce la sua categoria. Il riquadro "Da X ti conviene" usa le stesse regole e dice perché un venditore resta fuori. I venditori incollati stanno in cima al riquadro; ovunque un prodotto è mostrato con un venditore Cardmarket, il nome apre la ricerca nelle sue offerte (`/Users/<venditore>/Offers/Search?search=`) e la lente la ricerca su tutto Cardmarket
- **"Tutte le sue offerte"** (20/11, verificato) su ogni ordine di un venditore Card Trader: tutti i suoi sigillati delle espansioni lette, con il carrello in verde, i convenienti rimasti fuori in giallo e quelli di possibile interesse in azzurro. Il suo carrello si valuta su tutto quello che ha, come per Cardmarket
- **"Chi lo vende"** (20/11, verificato): dal pulsante con il negozio nella griglia "Analisi uscita", per un prodotto da comprare comunque, ogni venditore che lo ha (Card Trader letto al momento, CT Zero, Cardmarket incollati) con l'ordine "prodotto + aggiunte" secondo le regole del Budget, in ordine di costo effettivo (prezzo + spedizione − guadagno delle aggiunte). Gli altri prodotti dei venditori vengono dall'ultima "Cerca i venditori"
- **Piano automatico**: il miglior insieme di prodotti per il budget (per prodotto, non per venditore), con cursore aprire/tenere e carrelli per negozio
- **Acquisti già fatti** (08/11, verificato): in "Per venditore" ogni prodotto già nel registro mostra venduto sul costo e "ripagato"; quelli già comprati e non ancora ripagati (anche se non ancora aperti) non si propongono da aprire e sono elencati nel riepilogo. Se le aperture deboli portano il netto di un venditore sotto la soglia, si tolgono quelle invece di scartare il venditore
- **"Registra l'acquisto"** (dal 21/10, verificato con un ordine vero): su ogni ordine e su ogni riga, anche nel piano d'acquisto di Opportunità. Una finestra con le righe dell'ordine, già compilate e modificabili, scrive il registro acquisti in un colpo solo: spedizione ripartita sui prezzi, Tag con la data d'acquisto (non per i "Tieni"), "Da tenere" per i tenuti. Wizards escluso

**Osservatorio degli spike** (feature 008, Fase 0, dal 09/12: solo raccolta dati, niente pagine né avvisi). Dettaglio in `Documentation/Features/008-OsservatorioSpike.md`
- Ogni mattina, sul listino Cardmarket completo, le singole con `Avg1 ≥ 2 × Avg30`, `Avg30` da 1 a 100 €, di espansioni dal 28/07/2003 (formato Modern), senza Art Series né varianti Prerelease e Collectors (quasi solo foil): le prime 30 per `Avg30` si seguono per 14 giorni (`SpikeWatches`, `SpikeWatchReadings`). Ogni giorno il prezzo CM dal listino; nei giorni 0, 1, 2, 3, 5, 7, 10, 14 le prime due offerte Card Trader non foil, in qualsiasi lingua e condizione, di tutti e dei soli CT Zero. Configurazione in `SpikeWatch`
- Domanda a cui risponde: dopo uno spike su CM, il prezzo di vendita su CT resta abbastanza sopra quello d'acquisto su CM? Valutazione con una query a inizio gennaio 2027

**App per smartphone** (sezione `/m`, PWA su Android, da fuori casa con Tailscale Serve). Dettaglio in `Documentation/Features/006-AppSmartphone.md`, guida d'accesso in `DEPLOY.md`
- Scansiona (riconoscimento della carta dalla foto con Claude Sonnet 5.5 dal 17/10, circa 0,65 centesimi a carta; Opus 5.5 di riserva quando il set non si legge, cioè sulle carte vecchie, e ancora in confronto nel log per qualche giorno) e Cerca
- Scheda di valutazione: prezzo delle regole, mercato Card Trader, listino Cardmarket, mie inserzioni; scorrimento del set con ‹ ›, swipe e "Vai al numero"
- Stima della condizione dalle foto con Claude Opus 5.5 (`Grading:Model`; solo proposta, nel dubbio la peggiore, 4-6 centesimi a stima)
- "Aggiungi alla coda" e pagina Coda con "Invia a Card Trader": la stessa coda della maschera del PC. La stima di Claude si salva con l'inserzione (`GradingConditionCode`, `GradingNotes`) accanto alla condizione scelta: è l'archivio per far imparare la stima (idea da rivalutare, doc 006 "Fuori da queste fasi")
- Chiave Anthropic solo in `appsettings.Production.json` (credito prepagato, tetto 10 $ al mese)

**Griglia Inventario** (04-05/12, verificata): lo strumento per sistemare molte inserzioni
- Ordinamento lato server su ogni colonna principale (il numero di raccolta, dentro `FixedProperties`, con `JSON_VALUE` e come numero); colonna Sigla filtrabile; a parità di valore le righe vanno per espansione e numero. Filtri lato server su nome, espansione, sigla, Coll. #, condizione, lingua, Tag, quantità e prezzi (condizioni numeriche di AG Grid con AND/OR, `NumberFilter`); foil, firmata e alterata senza filtro
- Doppio clic su quantità, prezzo, condizione, lingua, foil, firmata, tag: la modifica va in coda (`POST pending-listings/inventory-edit`), come dalla maschera, e parte con "Sincronizza tutto su Card Trader". Righe con una modifica in coda in arancione, con i valori in attesa; pulsante "N modifiche in coda"
- Colonna fissa "Suggerito": l'ultimo calcolo dell'autopricer per la riga (`PriceChangeLogs`, niente chiamate a Card Trader; bulk fino a una decina di giorni). Arancione con ▲/▼ se diverso, clic per metterlo in coda; "poche offerte" quando il mercato non bastava
- Selezione delle righe e barra: Applica il suggerito, Imposta prezzo, Imposta tag, in coda in un colpo (`inventory-edit/bulk`, tutte o nessuna). Niente "seleziona tutto" (limite del modello a blocchi di AG Grid)
- Cestino: chiude l'inserzione su Card Trader subito, come in "Le mie inserzioni"
- Bandiera della lingua (flag-icons dal CDN in `index.html`), riconosciuta sia dal codice (`en`, `zh-CN`, `kr`) sia dal nome (`English`), con la scritta se la lingua non è nota; icone per foil, firmata e alterata, come negli Articoli da preparare

**Report e altre pagine**
- Dashboard (Overview e Redditività per Tag), Report Vendite, Report Inventario (slow-movers), Redditività per Tag con dettaglio per espansione. Il costo d'acquisto viene da un servizio unico (`PurchaseCostService`): delle modifiche fatte dalla maschera contano solo le copie aggiunte
- Espansioni: calcolatore box con colonna ROI Box%, "Sync Box Prices" da Card Trader, icone e date da Scryfall
- Copia del valore di una cella con doppio clic in tutte le griglie. Colonne salvate in automatico, tranne Inventario, Ordini e Articoli da preparare (salvataggio da menu)

### Cosa è in sospeso / da verificare

- **Osservatorio degli spike (dal 09/12):** a inizio gennaio 2027 query di valutazione (doc 008, criteri di accettazione): per giorno dal segnale, quante carte hanno `CtZeroSecond × (1 − commissione) − CmTrend` sopra 0 e sopra il 20%. Dal 17/12 escluse le varianti Prerelease e Collectors (quasi solo foil, senza offerte non foil su CT): il 18/12 27 carte su 30 con offerte CT
- **Pianificatore del budget in prova dall'utente (dal 17/10):** l'utente lo usa qualche giorno e poi si rivede: sistemazioni e migliorie, taratura delle soglie (traino 50%, altri 33%, netto 20%). "Registra l'acquisto" fatto il 21/10; resta facoltativo il budget che si scala con gli acquisti. Da sapere: durante "Cerca i venditori" la maschera "Nuovo Prodotto" può aspettare una decina di secondi (17/10: due attese di 12 s), perché la lettura lascia alla maschera solo 5 richieste al minuto; "Metti nel carrello Card Trader" aggiunge una copia per offerta; Cardmarket si compra a mano dal sito; i venditori incollati con più di 7 giorni sono in arancione
- **Avvio del servizio dopo il riavvio del PC (24/10):** Windows l'ha dato due volte per fallito dopo 30 s di attesa (eventi 7009/7000), perché il controllo delle migration in `Program.cs` arriva prima che il servizio risponda. Impostato il riavvio automatico (`sc failure`, 3 tentativi a 1 minuto, `failureflag` attivo). Al prossimo riavvio del PC controllare che riparta da solo; se no, far rispondere il servizio prima delle migration
- **Confronto Sonnet/Opus sul riconoscimento:** dal 17/10 il riconoscimento usa Sonnet 5.5 e Opus 5.5 gira in confronto (`Scan:CompareModels`, righe `Confronto modelli` nel log). Al 21/10 solo 4 scansioni: 2 uguali e giuste, 1 carta vecchia passata a Opus di riserva come previsto, 1 Iron Star italiana sbagliata da tutti e due in modo diverso (Sonnet FBB, Opus 4ED, era FWB). Opus non ha fatto meglio. Se non ci sono differenze, togliere `Scan:CompareModels` da `appsettings.Production.json` (serve un riavvio)
- **Secret Lair, stima congelata:** dopo l'uscita dei Masters of the Universe (03/11) confrontare la stima con i prezzi reali, colonna "Scarto stima"
- **Box Star Trek (uscita 13/11):** MTGJSON non ha ancora la composizione delle buste TRK/TRC, quindi niente previsione. All'apertura l'utente segna la data sull'acquisto e usa il Tag `#TRK_PB_AAAAMMGG` / `#TRK_CB_AAAAMMGG`, anche sulle inserzioni
- **Revisione settimanale degli avvisi:** il lunedì alle 08:00 un'attività di Claude scrive il rapporto in `Revisioni-avvisi/` (locale, fuori da git). Le regole nuove si creano solo dopo l'ok dell'utente. Da seguire:
  - la regola 4 è a 30 giorni in via temporanea: riportarla a 90 a gennaio 2027; i primi segnali sono attesi verso il 06/11
  - dal 19/10: Mazzi Commander sulle uscite degli ultimi 3 anni, Da tenere a punteggio 80, email attiva sui Secret Lair. Alla revisione del 26/10 controllare il rumore della regola Da tenere: i prodotti al confine con "da aprire" (resa intorno a 0) entrano ed escono e vengono rinotificati; se resta fastidioso, valutare con l'utente di non rinotificare un prodotto segnalato negli ultimi 7 giorni
  - l'abbinamento Cardmarket dei prodotti di Mystery Booster Commander (MBC, uscito il 19/10): senza, nessuna valutazione né avviso. Al 21/10 MTGJSON non dà ancora il codice Cardmarket; il listino Cardmarket ha già busta e box, ma senza trend. Non abbinarli a mano: l'import giornaliero del catalogo riscrive `CardmarketId` da MTGJSON
- **Prezzi messi a mano e riprezzo (04/12, segnalato, nessuna decisione):** dopo l'invio della coda, una carta a un prezzo diverso da quello delle regole viene riprezzata subito, anche se il prezzo l'ha scelto l'utente dalla griglia o dalla maschera. Applicando il suggerito il riprezzo ricalcola lo stesso valore
- **Riserva dell'utente sul grafico in "Le mie inserzioni":** sulle carte con molte inserzioni diverse la colonna è affollata. Nessuna modifica programmata
- **Webhook Card Trader in stand-by:** esporlo richiederebbe di aprire una porta sul router di casa. Non vale il rischio finché il polling basta. Come riprenderlo è in ROADMAP
- **Redis non installato** (`Redis:Enabled = false`): il codice di caching è intatto, si riattiva installando Redis e rimettendo il flag
- **OpenTelemetry solo su console:** nessun backend di raccolta dei trace
- **Backfill dei Tag sugli ordini storici:** copertura parziale, molti `CardTraderId` non hanno un blueprint locale

---

## Decisioni Recenti

> Solo le ultime settimane. Le decisioni tecniche durature sono in ARCHITECTURE.md ("Decisioni Tecniche Rilevanti"), il percorso in CHANGELOG.md.

| Data | Decisione | Perché |
|------|-----------|--------|
| 2026-12-09 | Osservatorio degli spike CM → CT come sola raccolta dati per 3-4 settimane, prima di qualsiasi avviso; carte del formato Modern sotto i 100 €, offerte CT in ogni lingua e condizione | L'analisi del 09/12 ha mostrato che il listino CM come segnale "compra e tieni" arriva tardi (solo il 9% sale ancora del 30%) e che lo scarto CT/CM non è misurabile con i dati esistenti. Senza filtri i posti andavano a Power, Alpha/Beta, terre cinesi e Art Series, senza mercato su CT. Lingua e condizione larghe per scelta dell'utente: quando una carta sale si vendono bene anche le copie meno belle, conta il prezzo d'acquisto |
| 2026-12-14 | Avvisi: silenzio di 14 giorni sulle rinotifiche, nuovo minimo solo sotto l'1%, già comprati annotati e non esclusi | Dalla revisione avvisi del 14/12: rinotifiche a 2-9 giorni per prodotti che oscillano sulla soglia, minimi di pochi centesimi. Gli acquisti chiusi restano negli avvisi per scelta dell'utente, che a volte compra più copie |
| 2026-12-10 | Import del listino Cardmarket ritentato in giornata | Cardmarket a volte pubblica il listino tardi o salta il giorno: col solo giro delle 07:00 si perdeva la giornata di storico, classifica e avvisi |
| 2026-12-04 | Griglia Inventario: modifiche in coda come dalla maschera, cancellazione immediata; prezzo suggerito dall'ultimo calcolo salvato, non dal vivo | Scelte dell'utente: le modifiche si confermano dalla coda. Un calcolo dal vivo costa una chiamata a Card Trader per carta: con 20 al minuto, 5 minuti per 100 righe |
| 2026-11-24 | Prezzo Card Trader letto sia da `price_cents` sia dall'oggetto `price`, su mercato ed export | Card Trader ha cambiato il mercato senza preavviso; se cambia anche l'export, la sincronizzazione scriverebbe 0 su ogni inserzione |
| 2026-11-20 | "Chi lo vende": il prodotto voluto entra sempre, senza traino né netto minimo; venditori per costo effettivo | L'utente compra certi prodotti a prescindere dalla resa: la spedizione la paga quello, e un venditore un po' più caro con altro da rivendere può convenire di più |
| 2026-11-20 | Carte Secret Lair con 5 o più copie in magazzino contate zero nel valore dell'apertura, invece di escludere il drop | Vendite a 90 giorni: con 1-4 copie se ne vende il 12-22%, con 5 o più il 6%. Escludere il drop intero perderebbe le carte che si vendono |
| 2026-11-09 | "Oggi conviene" nel registro acquisti per acquisto, sul prezzo pagato: Apri / Vendi sigillato appena ripaga (la strada migliore), altrimenti Tieni | La decisione della classifica confronta solo apertura e rivendita, senza il costo: dava "Apri" sui mazzi Final Fantasy comprati da tenere, che aperti oggi perdono. L'utente guarda questa colonna per sapere cosa fare dei sigillati chiusi |
| 2026-11-08 | Lotti venduti fuori da Card Trader registrati come ordini (ID negativo, una riga per Tag, incasso diviso sulle carte, senza commissione) | L'utente vende bulk a lotti su Subito: deve contare come una vendita Card Trader per giudicare se un prodotto si può ricomprare. Le carte del lotto non sono note una per una, il Tag sì |
| 2026-11-08 | "Per venditore" non ripropone da aprire i prodotti già comprati e non ancora ripagati; i ripagati restano, con la nota | Scelta dell'utente: non ricomprare ciò di cui ha ancora carte che non hanno reso; un prodotto che si è ripagato è la conferma che rende |
| 2026-11-04 | "Venduto" nel registro acquisti: netto della commissione, vendite da un giorno prima dell'acquisto, Tag condiviso diviso in proporzione al costo | Più prodotti aperti insieme hanno lo stesso Tag e le carte vendute non dicono da quale prodotto vengono; il filtro sulla data tiene fuori gli ordini storici dei Tag generici come `_OLD` |
| 2026-11-02 | Chiusura di un'inserzione dalla maschera immediata, non in coda; riga con ordini collegati azzerata invece che cancellata | Chi la chiude ha appena venduto a mano: l'inserzione deve sparire subito dal sito. Le righe d'ordine puntano al magazzino senza cascata |
| 2026-10-28 | Un invio della coda alla volta; la sincronizzazione tiene la riga più recente di un prodotto doppio e toglie le altre | Un solo doppione faceva fallire tutta la sezione Inventario: dieci giorni senza foil, condizioni e inserzioni sparite aggiornati a database |
| 2026-10-24 | Link ai prodotti dei venditori Cardmarket sulla ricerca nelle offerte del venditore, ricerca generica come secondo link | L'utente guarda le offerte di un venditore anche fuori dalle soglie; il formato `Offers/Search?search=` è quello verificato dall'utente |
| 2026-10-21 | "Registra l'acquisto" dagli ordini proposti: spedizione ripartita sui prezzi, Tag con la data d'acquisto solo per le aperture, finestra di conferma, Wizards escluso | Scelte dell'utente: il costo per carta deve comprendere la spedizione; all'acquisto la data d'apertura non si conosce; si compra spesso solo una parte dell'ordine; i drop Wizards non sono ancora nel catalogo quando si comprano |
| 2026-10-19 | Negozio Wizards: niente "Compra" sui drop non acquistabili, "In negozio" = Disponibile, Preordine, In arrivo | Un suggerimento d'acquisto su un drop esaurito è rumore; gli esauriti restano consultabili scegliendo lo stato |
| 2026-10-19 | Regole di avviso: Mazzi Commander a 3 anni, Da tenere a 80, email sui Secret Lair | Proposte della revisione settimanale approvate dall'utente: il prezzo realizzato aveva ammutolito la regola dei mazzi, Da tenere mandava un'email al giorno |
| 2026-10-17 | Acquisti "per venditore": traino ≥ 50% che paga la spedizione, altre aperture ≥ 33%, tenuti al trend +10% solo con un'apertura, netto ≥ 20%, dentro il budget; Wizards a parte | L'utente compra per venditore: con più venditori le spedizioni si mangiano il guadagno. Soglie scelte dall'utente, modificabili |
| 2026-10-17 | Venditori Cardmarket da pagine copiate e incollate dall'utente, senza scadenza | La lettura automatica è bloccata dalla verifica di Cloudflare (provato) e vietata; dal Chrome dell'utente si rischierebbe l'account da venditore. L'utente preferisce tenerli finché non li toglie, con la data in vista |
| 2026-10-17 | Riconoscimento della carta con Sonnet 5.5, Opus 5.5 di riserva quando il set non si legge | Prova su 9 carte: Sonnet come Opus, più veloce e a metà costo; sulle carte vecchie senza sigla Sonnet rinuncia al set. Stima della condizione su Opus |
| 2026-10-17 | Dal telefono la stessa coda e lo stesso invio del PC; stima di Claude salvata con le motivazioni accanto alla condizione scelta; scorrimento del set con l'elenco letto una volta | Un solo percorso di pubblicazione, con il riprezzo già ottimizzato; le differenze proposta/scelta diventano l'archivio per migliorare la stima; ‹ › immediati e una sola lettura del mercato per carta su cui ci si ferma |
| 2026-10-16 | App per smartphone come PWA, raggiunta da fuori con Tailscale Serve; riconoscimento della carta con Claude, condizione solo proposta | Riusa tutto il frontend; nessuna porta aperta sul router e HTTPS, che fotocamera e PWA richiedono; una condizione sbagliata su Card Trader costa un reclamo |
| 2026-10-16 | Carrello dal piano d'acquisto via API Card Trader (`/cart/add`, mai `/cart/purchase`); "Apri tutti" con elenco di link per le schede bloccate; venditori Cardmarket non ricavabili | L'acquisto si conclude sul sito per vedere spedizione e totale. Chrome apre una sola scheda per clic senza il permesso dei popup. Su Cardmarket lo Shopping Wizard lavora sulle liste dei desideri, che non accettano i sigillati (provato il 16/10): il raggruppamento per venditore resta manuale |
| 2026-10-16 | Prezzo delle regole già nella maschera; niente riprezzo dopo la pubblicazione se il prezzo inviato è quello; precedenza alla maschera nel limite di Card Trader | Listando a blocchi di 20, il riprezzo del blocco appena pubblicato occupava il limite per 2-3 minuti e la maschera aspettava fino a 55 s per carta (log del 15/10) |
| 2026-10-16 | Prezzo realizzato per tipo di carta (buste, mazzi, Secret Lair) dal set MTGJSON, vendite CT Zero non ancora pagate comprese | Il fattore unico (116,8%) veniva dalle buste di un'uscita recente; sui mazzi Commander si incassa il 95% del trend, e il valore dei mazzi era gonfiato di circa il 20% |
| 2026-10-15 | Resa dell'apertura sul trend, o sul low se è più alto; "Nessuna offerta" se su Cardmarket nessuno vende il prodotto | Al trend non si può comprare se l'offerta più bassa è sopra, e senza offerte non si può comprare affatto: le rese del 100–500% di Duel Deck e mazzi Salvat venivano da qui |
| 2026-10-15 | Magazzino da tenere con orizzonte di 1–3 anni, punteggio dal "pavimento" (valore delle carte / prezzo), dall'età dell'uscita e dalla posizione nello storico | Scelte dell'utente. Le medie a 30 giorni di Cardmarket non esistono per i sigillati e il nostro storico parte dal 07/10: il pavimento è il segnale affidabile già oggi |
| 2026-10-12 | Trend Cardmarket fino a 0,05 € trattato come prezzo di riempimento ("Prezzo CM dubbio") e avvisi di apertura con tetto al 300% di resa | Cardmarket mette 0,02 € sui prodotti che non si scambiano da anni: finivano in "Apri" con rese di milioni di % e negli avvisi |
| 2026-10-12 | "Apri" anche con resa negativa | Non è un difetto: la decisione confronta il netto dell'apertura con il netto della rivendita del sigillato (per chi il prodotto ce l'ha già), la resa confronta l'apertura con il prezzo d'acquisto. Gli avvisi chiedono una resa positiva |
| 2026-10-09 | Ordini `hub_pending` di "Ct connect" esclusi da venduto e quote vendute | Sono doppioni degli ordini "Ct connect" pagati: raddoppiavano il venduto delle uscite recenti |
| 2026-10-08 | Secret Lair: drop comprato intero = tutte le carte caricate (almeno 3), o registrato; prezzo standard per tipo (34,99 / 44,99 / 149 / 179 €) | L'utente compra i drop interi da Wizards; le carte dei drop incompleti arrivano da lotti o scambi. Il prezzo pagato non è nei dati, e un prezzo da inserire a mano per 86 drop non sarebbe mai stato compilato |
| 2026-10-08 | Negozio Secret Lair: catalogo da StoreSearch di Scalefast, carte dall'HTML della pagina prodotto; un avviso per superdrop nuovo, nessuno alla prima lettura | Il catalogo non è nell'HTML. Fonte non documentata, scelta consapevole dell'utente. Le carte sono nella pagina prima dell'uscita: è l'unico modo di valutare un drop prima di comprarlo |
| 2026-10-08 | Nessuna penalità specifica per i mazzi Commander | Le vendite reali non mostrano che rendano meno; quello che mancava era il lavoro per carta, ora coperto dal costo per carta |
| 2026-10-08 | Prodotti `memorabilia` di MTGJSON con decisione "Non giocabili" | Carte dal bordo dorato o non ammesse a torneo: nessuna vendita conferma il trend CM |
| 2026-10-08 | Carta "nuova" per l'autopricer = mai prezzata secondo lo storico; fascia ricalcolata una volta sul prezzo proposto; le modifiche dalla maschera restano col guardrail | Scelte dell'utente: se il riprezzo dopo la pubblicazione salta, la notturna deve trattarla ancora da nuova; una carta già in vendita va protetta dai ribassi bruschi |
| 2026-10-08 | Regole a ripiego come catena sulla stessa fascia; il ripiego scatta solo per mercato insufficiente, mai per guardrail | Il minimo di 4 offerte Card Trader Zero lasciava ferme 483 carte. Aggirare il guardrail con un'altra regola lo svuoterebbe di senso |
| 2026-10-07 | Analisi acquisti: listino pubblico Cardmarket (niente API né scraping), contenuto da MTGJSON, classifica salvata ogni giorno, avvisi con stato e un'unica email per giro, piano d'acquisto su Card Trader solo a richiesta | Le motivazioni complete sono nel documento 004 |
| 2026-10-07 | Tag delle inserzioni per apertura, formato `CODICE_TIPO_AAAAMMGG` | Il tag fisso per espansione (es. `#FRA_OLD`) non dice quanti box sono stati aperti né cosa ne è uscito, e mescola Play e Collector |
| 2026-10-07 | Acquisti dell'utente scritti direttamente a database, mai in una migration | Il repository è pubblico |
| 2026-10-07 | Nuove regole di avviso proposte dalla revisione settimanale, create solo dopo l'ok dell'utente | Scrivono in produzione e decidono quali email arrivano |

---

## Punti di Attenzione

- **Il database di sviluppo è quello di produzione** (`eCommerceInventory` anche in `appsettings.Development.json`). Per provare codice con migration, o un'operazione rischiosa, si lavora su una copia ripristinata dal backup (procedura in fondo)
- **Un fix fatto in un worktree va pubblicato dopo averlo portato sul `master` di `C:\Lavoro\eCommerce.Inventory`.** `publish.ps1` compila la cartella da cui parte, e il servizio gira da `Publish\api` di quella cartella. Il 12/10 una pubblicazione dal checkout principale, rimasto indietro, ha lasciato fuori dalla produzione fino al 15/10 un fix già "verificato". Prima di lavorare: `git log master..origin/master`
- **`publish.ps1` cancella e ricrea la cartella `Publish`, ma dal 2026-10-17 conserva `Publish/api/logs` e `serilog-selflog.txt`** (li sposta in `Publish.logs-keep` e li rimette subito). I log dei giorni precedenti al 17/10 sono solo negli zip di backup (`InventoryBackup_Complete_*.zip`, cartella `Logs/`). Lo script ferma il servizio prima di compilare: durante la pubblicazione (qualche minuto) il servizio non risponde
- **Pubblicare a sincronizzazione notturna finita** (riga "Sync completed" o "Sync FAILED" nel log di oggi): il riavvio del servizio la interrompe. Il 09/12 è finita alle 11:33, il 14 e il 15/12 era ancora in corso alle 10:00 e alle 08:49, quindi l'orario fisso non basta. Se si pubblica prima, rilanciare dalla pagina della sincronizzazione la sincronizzazione completa
- **Le migration si applicano da sole all'avvio.** Il log elenca quelle da applicare prima di farlo. Generarle con `dotnet ef migrations add ... --context ApplicationDbContext` (il progetto ha due contesti per via di Health Checks UI)
- **⚠️ Migration con colonne bool o con default:** EF le aggiunge con default `false`/0, quindi le righe già a database non ereditano il default definito in C#. Serve un `UPDATE` esplicito o il default scritto a mano nella migration
- **⚠️ `POST /api/cardtrader/sync/products` e `/orders` non scrivono a database:** restituiscono solo un conteggio. Per una sincronizzazione reale serve `POST /api/cardtrader/sync` con i flag della sezione (`{"syncInventory": true, ...}`)
- **Ogni endpoint nuovo nasce protetto.** Uno che deve stare aperto (probe, webhook, callback) va marcato `[AllowAnonymous]`, ed è lì che va deciso cosa lo autentica al posto del token
- **⚠️ Il dry-run si decide in due punti:** `AutoPricingService.RunAsync` calcola la modalità, ma `PricingEngine` guarda `profile.DryRun` per conto suo. Chi tocca la modalità di scrittura deve considerarli entrambi. `forceApply` non prevale mai su `forceDryRun`, così l'anteprima non scrive mai; «Applica» invece scrive anche col profilo in dry-run, ed è voluto
- **Foil, condizione e lingua delle inserzioni arrivano a database solo dalla sincronizzazione dell'inventario.** L'autopricer, prima di calcolare, riallinea dall'export di Card Trader solo il prezzo. Se la sezione Inventario fallisce, una carta corretta su Card Trader viene prezzata con le caratteristiche vecchie: controllare "Sync FAILED" nel log
- **Una sola esecuzione dell'autopricer alla volta** (`PricingRunCoordinator` singleton): il limite di 20 richieste al minuto è condiviso, due esecuzioni si dimezzerebbero a vicenda. Una richiesta rifiutata riceve `409`
- **⚠️ I servizi one-shot chiudono il processo:** `PopulateItalianNamesService` e `SealedProductPriceService` terminano con `Environment.Exit(0)`. **Mai abilitarli in `appsettings.Production.json`**, pena lo spegnimento del servizio a ogni avvio: si lanciano dagli endpoint dedicati (es. `POST /api/expansions/sync-sealed-prices`)
- **⚠️ Non commentare il wiring di produzione in `Program.cs` per i test locali** (`UseWindowsService`, `UseUrls`, `BackupService`, `ScheduledProductSyncWorker`): si usa `ASPNETCORE_ENVIRONMENT=Development` (porta 5155). Commentarlo una volta ha lasciato la produzione senza servizio e senza backup per due giorni
- **Il seed crea `admin` solo se è configurata `Seed:AdminPassword`**, e solo in Development. Il profilo di pricing predefinito invece si crea in ogni ambiente, in dry-run
- **Il JWT dura 7 giorni e non è revocabile.** La chiave di firma non è nei file versionati, e una validazione all'avvio rifiuta il segnaposto o una chiave troppo corta
- **SQL a mano:** `DATEADD` su una stringa `'AAAA-MM-GG'` dipende dalla lingua del server (12/10 letto come 10/12). Usare `CAST('AAAAMMGG' AS date)`
- **Repository pubblico:** mai acquisti, prezzi pagati o venditori dell'utente in documentazione, test o migration
- Il nome italiano dei blueprint si chiede a Scryfall durante la sincronizzazione solo per i blueprint nuovi (dal 18/12: prima lo richiedeva ogni notte per i ~50.000 senza traduzione e la notturna durava 10 ore); i mancanti si riempiono con `PopulateItalianNamesService`
- Il file `debug_expansion_{id}.csv` generato da `ExpansionAnalyticsService` non va committato
- La stima della condizione ("AI Grading") si fa con Claude dalla Fase 2 della feature 006 (`Grading:Provider`, predefinito Claude); non c'è più un grading finto con voti casuali

---

## Come Riprendere il Lavoro

Prompt consigliato per iniziare una nuova sessione:

```
Leggi CONTEXT.md, ARCHITECTURE.md e ROADMAP.md per capire dove siamo.
Poi [descrivi il task da fare].
```

---

## File Chiave da Conoscere

| File | Perché è importante |
|------|---------------------|
| `eCommerce.Inventory.Api/Program.cs` | Bootstrap DI, middleware, configurazione |
| `eCommerce.Inventory.Infrastructure/Persistence/ApplicationDbContext.cs` | DbContext + DbSet |
| `eCommerce.Inventory.Infrastructure/DependencyInjection.cs` | Registrazione servizi Infrastructure |
| `eCommerce.Inventory.Infrastructure/CardTrader/CardTraderSyncOrchestrator.cs` | Orchestrazione sync completa Card Trader |
| `eCommerce.Inventory.Infrastructure/Persistence/Repositories/BlueprintRepository.cs` | `SearchByNameAsync` — ricerca blueprint (nome, espansione, collector_number, nome IT) |
| `eCommerce.Inventory.Infrastructure/ExternalServices/Scryfall/ScryfallApiClient.cs` | Client Scryfall (set + card per `ItalianName`) |
| `eCommerce.Inventory.Api/Controllers/CardTrader/CardTraderBlueprintsController.cs` | Endpoint blueprint (search) |
| `eCommerce.Inventory.Api/Controllers/ReportingController.cs` | Endpoint reporting (query SQL pesanti) |
| `eCommerce.Inventory.Api/Controllers/ExpansionsController.cs` | Gestione espansioni + calcolatore box (BoxConfigDto, BoxRoiPercentage); costo da `PurchaseCostService` |
| `eCommerce.Inventory.Api/Controllers/PurchasingController.cs` | Analisi acquisti: uscite, analisi, opportunità, piano d'acquisto, aperture, registro, avvisi |
| `eCommerce.Inventory.Infrastructure/Services/SealedProductAnalysisService.cs` | Scomposizione dei sigillati in buste, convenienza fra formati, valore atteso e decisione |
| `eCommerce.Inventory.Infrastructure/Services/OpeningValueCalculator.cs` | Valore atteso di una busta e di un prodotto (probabilità × prezzo, bulk, fattore prezzo realizzato) |
| `eCommerce.Inventory.Infrastructure/Services/PurchaseCostService.cs` | Unica fonte del costo d'acquisto: delle modifiche dalla maschera contano solo le copie aggiunte |
| `eCommerce.Inventory.Infrastructure/Services/AlertService.cs` | Valutazione delle regole di avviso e invio delle notifiche |
| `eCommerce.Inventory.Infrastructure/BackgroundJobs/CardmarketImportWorker.cs` | Giro giornaliero: listino CM, catalogo e dati buste MTGJSON, classifica opportunità, avvisi |
| `eCommerce.Inventory.Infrastructure/Services/CardScanService.cs` | App per smartphone: dalla foto alle carte, scheda di valutazione, elenco del set |
| `ecommerce-inventory-ui/src/app/features/mobile/` | Sezione `/m` per il telefono: Scansiona, Cerca, scheda (`mobile-card`), Coda (`mobile-queue`) |
| `eCommerce.Inventory.Api/HealthChecks/` | Health check endpoint `/health` (DatabaseHealthCheck, CardTraderApiHealthCheck, RedisHealthCheck) |
| `eCommerce.Inventory.Api/appsettings.json` | Configurazione (senza segreti) |
| `publish.ps1` | Script deploy automatizzato (richiede permessi Admin) |
| `ecommerce-inventory-ui/src/app/shared/components/blueprint-selector/blueprint-selector.component.ts` | Selector carta in "Nuovo Prodotto" (autocomplete con nome IT) |
| `ecommerce-inventory-ui/src/app/features/expansions/pages/expansions-page.component.ts` | Pagina espansioni con calcolatore box e stato dell'import del listino Cardmarket |
| `ecommerce-inventory-ui/src/app/features/purchasing/pages/purchasing-page.component.ts` | Pagina "Acquisti" a schede (componenti delle schede in `features/purchasing/components/`) |
| `ecommerce-inventory-ui/src/app/features/inventory/pages/dashboard/` | Dashboard principale (2 tab) |
| `ecommerce-inventory-ui/src/app/features/reporting/pages/` | Report Vendite, Inventario, Tag |

---

## Ambiente di Sviluppo

| Voce | Valore |
|------|--------|
| Database | `eCommerceInventory` su `.\SQLEXPRESS` (lo stesso della produzione) |
| Backend (prod) | `http://localhost:5152`, servizio da `Publish\api` |
| Backend (dev) | `http://localhost:5155` |
| Frontend (prod) | `http://inventory.local` (IIS) |
| Frontend (dev) | `http://localhost:4200` |
| Log backend | `Publish/api/logs/` (livello `Information` in produzione, `Debug` in dev) |
| Diagnostica Serilog | `Publish/api/serilog-selflog.txt` — riporta il motivo per cui un sink non parte |
| Servizio Windows | `eCommerce.Inventory`, avvio automatico, account `NT AUTHORITY\NetworkService` |

> **Diagnosticare su una copia, senza toccare la produzione:**
>
> 1. Ripristinare l'ultimo `.bak` da `E:\Applicazioni\eCommerce.Inventory\Backups` come database
>    separato, con `MOVE` dei file su nomi nuovi.
> 2. Puntarci `appsettings.Development.json` e disattivare `Backup:Enabled`, per non sporcare i
>    backup veri.
> 3. Lanciare l'operazione sospetta sull'istanza di sviluppo (porta 5155). Il servizio Windows di
>    produzione resta intatto.
> 4. **Rimettere a posto**: ripristinare la connection string di sviluppo ed eliminare la copia.
>    Sono circa 650 MB, e senza questo passo restano lì a tempo indeterminato.
>
> Attenzione: le migration si applicano da sole, quindi avviare l'istanza di sviluppo contro la
> copia la aggiorna allo schema corrente. Va bene per riprodurre un problema sul codice nuovo,
> non per esaminare lo stato in cui era il database.
