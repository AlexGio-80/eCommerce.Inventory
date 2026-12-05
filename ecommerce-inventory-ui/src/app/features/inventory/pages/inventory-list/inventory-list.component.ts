import { Component, OnInit, ViewChild } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { MatMenuModule } from '@angular/material/menu';
import { MatSnackBar, MatSnackBarModule } from '@angular/material/snack-bar';
import { MatProgressSpinnerModule } from '@angular/material/progress-spinner';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatTooltipModule } from '@angular/material/tooltip';
import { AgGridAngular } from 'ag-grid-angular';
import { GridCellCopyDirective } from '../../../../shared/directives/grid-cell-copy.directive';
import { CellValueChangedEvent, ColDef, GridApi, IRowNode, GridReadyEvent, IDatasource, IGetRowsParams } from 'ag-grid-community';
import { forkJoin, of } from 'rxjs';
import { catchError, map, switchMap } from 'rxjs/operators';
import { CardTraderApiService, SuggestedPrice } from '../../../../core/services/cardtrader-api.service';
import { GridStateService } from '../../../../core/services/grid-state.service';
import { TabManagerService } from '../../../../core/services/tab-manager.service';
import { InventoryItem } from '../../../../core/models/inventory-item';
import { InventoryEditDto, PendingListingsService } from '../../../products/services/pending-listings.service';

import { ImageCellRendererComponent } from '../../../../shared/components/image-cell-renderer/image-cell-renderer.component';
import { ConditionCellRendererComponent } from '../../../../shared/components/condition-cell-renderer/condition-cell-renderer.component';
import { BoolIconCellRendererComponent } from '../../../../shared/components/bool-icon-cell-renderer/bool-icon-cell-renderer.component';
import { LanguageCellRendererComponent } from '../../../../shared/components/language-cell-renderer/language-cell-renderer.component';

/** Valori della maschera "Nuovo Prodotto", per le celle modificabili. */
const CONDITIONS = ['Near Mint', 'Slightly Played', 'Moderately Played', 'Played', 'Poor'];
const LANGUAGES = ['English', 'Italian', 'Japanese', 'French', 'German', 'Spanish', 'Chinese'];

@Component({
  selector: 'app-inventory-list',
  standalone: true,
  imports: [
    CommonModule,
    FormsModule,
    MatButtonModule,
    MatIconModule,
    MatMenuModule,
    MatSnackBarModule,
    MatProgressSpinnerModule,
    MatCheckboxModule,
    MatTooltipModule,
    AgGridAngular, GridCellCopyDirective
  ],
  templateUrl: './inventory-list.component.html',
  styleUrls: ['./inventory-list.component.scss']
})
export class InventoryListComponent implements OnInit {
  @ViewChild(AgGridAngular) agGrid!: AgGridAngular;

  private gridApi!: GridApi;
  private readonly GRID_ID = 'inventory-grid';

  // Infinite Scroll Settings
  cacheBlockSize = 100;
  maxBlocksInCache = 10;

  columnDefs: ColDef[] = [
    {
      headerName: 'Image',
      field: 'blueprint.imageUrl',
      sortable: false,
      filter: false,
      width: 80,
      cellRenderer: ImageCellRendererComponent
    },
    {
      headerName: 'Coll. #',
      field: 'blueprint.fixedProperties',
      sortable: true,
      filter: true,
      width: 80,
      valueGetter: (params) => {
        if (!params.data?.blueprint?.fixedProperties) return '';
        try {
          const props = JSON.parse(params.data.blueprint.fixedProperties);
          return props.collector_number || '';
        } catch {
          return '';
        }
      }
    },
    {
      headerName: 'Card Name',
      field: 'blueprint.name',
      sortable: true,
      filter: true,
      width: 250
    },
    {
      headerName: 'Expansion',
      field: 'blueprint.expansion.name',
      sortable: true,
      filter: true,
      width: 200
    },
    {
      headerName: 'Sigla',
      field: 'blueprint.expansion.code',
      sortable: true,
      filter: true,
      width: 90
    },
    {
      headerName: 'Quantity',
      field: 'quantity',
      sortable: true,
      filter: 'agNumberColumnFilter',
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agNumberCellEditor',
      cellEditorParams: { min: 1, precision: 0 },
      width: 100
    },
    {
      headerName: 'Purchase Price',
      field: 'purchasePrice',
      sortable: true,
      filter: 'agNumberColumnFilter',
      width: 130,
      valueFormatter: (params) => params.value ? `€${params.value.toFixed(2)}` : ''
    },
    {
      headerName: 'Listing Price',
      field: 'listingPrice',
      sortable: true,
      filter: 'agNumberColumnFilter',
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agNumberCellEditor',
      cellEditorParams: { min: 0.01, precision: 2, step: 0.01 },
      width: 130,
      valueFormatter: (params) => params.value ? `€${params.value.toFixed(2)}` : ''
    },
    {
      headerName: 'Condition',
      field: 'condition',
      sortable: true,
      filter: true,
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agSelectCellEditor',
      cellEditorParams: { values: CONDITIONS },
      width: 100,
      cellRenderer: ConditionCellRendererComponent
    },
    {
      headerName: 'Language',
      field: 'language',
      sortable: true,
      filter: true,
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agSelectCellEditor',
      // Le lingue della maschera, più quella della riga se è un'altra (es. Portuguese)
      cellEditorParams: (p: any) => ({
        values: LANGUAGES.includes(p.value)
          ? LANGUAGES
          : [...LANGUAGES, p.value]
      }),
      width: 100,
      cellRenderer: LanguageCellRendererComponent
    },
    {
      headerName: 'Foil',
      field: 'isFoil',
      sortable: true,
      filter: false,
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agSelectCellEditor',
      cellEditorParams: { values: [true, false], formatValue: (v: boolean) => v ? 'Yes' : 'No' },
      width: 80,
      cellRenderer: BoolIconCellRendererComponent,
      cellRendererParams: { icon: 'auto_awesome', color: '#ffb300', title: 'Foil' }
    },
    {
      headerName: 'Signed',
      field: 'isSigned',
      sortable: true,
      filter: false,
      editable: (p) => this.canEdit(p.data),
      cellEditor: 'agSelectCellEditor',
      cellEditorParams: { values: [true, false], formatValue: (v: boolean) => v ? 'Yes' : 'No' },
      width: 80,
      cellRenderer: BoolIconCellRendererComponent,
      cellRendererParams: { icon: 'draw', color: '#1565c0', title: 'Firmata' }
    },
    {
      headerName: 'Altered',
      field: 'isAltered',
      sortable: true,
      filter: false,
      width: 80,
      cellRenderer: BoolIconCellRendererComponent,
      cellRendererParams: { icon: 'brush', color: '#8e24aa', title: 'Alterata' }
    },
    {
      headerName: 'Tag',
      field: 'tag',
      sortable: true,
      filter: true,
      editable: (p) => this.canEdit(p.data),
      width: 120
    },
    {
      headerName: 'Status',
      field: 'status',
      sortable: false,
      filter: true,
      width: 100
    },
    {
      headerName: 'Suggerito',
      field: 'suggestedPrice',
      sortable: false,
      filter: false,
      pinned: 'right',
      width: 110,
      valueGetter: (p) => p.data?._suggested?.suggestedPrice ?? null,
      valueFormatter: (p) => p.value != null ? `€${Number(p.value).toFixed(2)}` : '',
      tooltipValueGetter: (p) => this.suggestedTooltip(p.data),
      cellRenderer: (p: any) => this.renderSuggested(p.data),
      onCellClicked: (p) => this.applySuggestedPrice(p.data, p.node, p.api)
    },
    {
      headerName: 'Actions',
      field: 'actions',
      sortable: false,
      filter: false,
      pinned: 'right',
      width: 110,
      cellRenderer: (params: any) => {
        if (!params.data) return ''; // Loading row
        return `<button class="action-btn link-btn" title="Apri su CardTrader">
                  <span class="material-icons">open_in_new</span>
                </button><button class="action-btn delete-btn" title="Chiudi l'inserzione su Card Trader">
                  <span class="material-icons">delete</span>
                </button>`;
      },
      onCellClicked: (params) => {
        const target = params.event?.target as HTMLElement;
        if (target.closest('.link-btn')) {
          this.openOnCardTrader(params.data);
        } else if (target.closest('.delete-btn')) {
          this.closeListing(params.data);
        }
      }
    }
  ];


  /** Modifiche in coda non ancora inviate a Card Trader. */
  pendingEditCount = 0;

  /** Righe selezionate per le modifiche in blocco. */
  selectedCount = 0;
  bulkPrice: number | null = null;
  bulkTag = '';
  bulkBusy = false;

  /** Colonna della griglia → campo di ordinamento dell'API. */
  private readonly sortFields: Record<string, string> = {
    'blueprint.fixedProperties': 'collectorNumber',
    'blueprint.name': 'cardName',
    'blueprint.expansion.name': 'expansionName',
    'blueprint.expansion.code': 'expansionCode',
    'quantity': 'quantity',
    'purchasePrice': 'purchasePrice',
    'listingPrice': 'listingPrice',
    'condition': 'condition',
    'language': 'language',
    'isFoil': 'isFoil',
    'isSigned': 'isSigned',
    'isAltered': 'isAltered',
    'tag': 'tag'
  };

  defaultColDef: ColDef = {
    resizable: true,
    sortable: false, // Ordinabili solo le colonne con un campo in sortFields
    filter: true
  };

  gridOptions = {
    // Pagination settings
    pagination: false, // Infinite scroll handles this
    rowModelType: 'infinite' as const,
    cacheBlockSize: this.cacheBlockSize,
    maxBlocksInCache: this.maxBlocksInCache,
    infiniteInitialRowCount: 100,

    // domLayout: 'autoHeight' as const, // REMOVED: Causes performance issues with infinite scroll
    enableCellTextSelection: true,
    suppressRowClickSelection: true,
    animateRows: true,

    // Menu settings
    suppressMenuHide: false,
    columnMenu: 'new' as const,
    suppressDragLeaveHidesColumns: true,

    // Righe con una modifica in coda: mostrano i valori che partiranno con l'invio
    rowClassRules: {
      'row-pending-edit': (p: any) => !!p.data?._pendingEdit
    },
    stopEditingWhenCellsLoseFocus: true,

    // Selezione per le modifiche in blocco; l'id tiene la selezione quando la griglia si ricarica
    rowSelection: {
      mode: 'multiRow' as const,
      checkboxes: true,
      headerCheckbox: false,
      enableClickSelection: false
    },
    selectionColumnDef: { pinned: 'left' as const, width: 50 },
    getRowId: (p: any) => String(p.data.id),
    onSelectionChanged: () => { this.selectedCount = this.gridApi?.getSelectedNodes().length ?? 0; },
    onCellValueChanged: (e: CellValueChangedEvent) => this.onCellValueChanged(e)
  };

  constructor(
    private apiService: CardTraderApiService,
    private gridStateService: GridStateService,
    private tabManager: TabManagerService,
    private pendingListingsService: PendingListingsService,
    private snackBar: MatSnackBar
  ) { }

  ngOnInit(): void {
    // No initial load needed, grid calls getRows
  }

  onGridReady(params: GridReadyEvent): void {
    this.gridApi = params.api;

    // Restore saved grid state
    const savedState = this.gridStateService.loadGridState(this.GRID_ID);
    if (savedState?.columnState) {
      this.gridApi.applyColumnState({ state: savedState.columnState, applyOrder: true });
    }

    // Setup Infinite Scroll Datasource
    const dataSource: IDatasource = {
      getRows: (params: IGetRowsParams) => {
        const page = Math.floor(params.startRow / this.cacheBlockSize) + 1;

        // Extract filters from AG-Grid filter model
        const filters = this.buildFiltersFromModel(params.filterModel);
        const sort = params.sortModel?.[0];
        if (sort && this.sortFields[sort.colId]) {
          filters.sortBy = this.sortFields[sort.colId];
          filters.sortDir = sort.sort;
        }

        console.log(`Fetching page ${page} (rows ${params.startRow} to ${params.endRow}) with filters:`, filters);

        forkJoin({
          response: this.apiService.getInventoryItems(page, this.cacheBlockSize, filters),
          pendingEdits: this.loadPendingEdits()
        }).pipe(
          switchMap(({ response, pendingEdits }) => {
            const ids = (response.items || []).map(i => i.id);
            return this.apiService.getSuggestedPrices(ids).pipe(
              // Senza suggeriti la griglia si mostra lo stesso
              catchError(() => of([] as SuggestedPrice[])),
              map(suggested => ({ response, pendingEdits, suggested }))
            );
          })
        ).subscribe({
          next: ({ response, pendingEdits, suggested }) => {
            const byItem = new Map(suggested.map(s => [s.inventoryItemId, s]));
            const items = (response.items || []).map(item => ({
              ...this.withPendingEdit(item, pendingEdits),
              _suggested: byItem.get(item.id)
            } as InventoryItem));
            params.successCallback(items, response.totalCount);
          },
          error: (err) => {
            console.error('Error fetching inventory:', err);
            params.failCallback();
            this.showSnackBar('Error loading inventory data');
          }
        });
      }
    };

    this.gridApi.setGridOption('datasource', dataSource);
    // Con una configurazione salvata si tengono le sue larghezze
    if (!savedState?.columnState) {
      this.gridApi.sizeColumnsToFit();
    }
  }

  private buildFiltersFromModel(filterModel: any): any {
    const filters: any = {};

    // AG-Grid text filters have structure: { filter: "search text", filterType: "text", type: "contains" }
    if (filterModel['blueprint.name']) {
      filters.cardName = filterModel['blueprint.name'].filter;
    }
    if (filterModel['blueprint.expansion.name']) {
      filters.expansionName = filterModel['blueprint.expansion.name'].filter;
    }
    if (filterModel['blueprint.expansion.code']) {
      filters.expansionCode = filterModel['blueprint.expansion.code'].filter;
    }
    if (filterModel['tag']) {
      filters.tag = filterModel['tag'].filter;
    }
    if (filterModel['blueprint.fixedProperties']) {
      filters.collectorNumber = filterModel['blueprint.fixedProperties'].filter;
    }
    for (const [field, key] of [['quantity', 'quantity'], ['purchasePrice', 'purchasePrice'], ['listingPrice', 'listingPrice']]) {
      const number = this.numberFilter(filterModel[field]);
      if (number) {
        filters[key] = number.spec;
        if (number.join) filters[key + 'Join'] = number.join;
      }
    }
    if (filterModel['condition']) {
      filters.condition = filterModel['condition'].filter;
    }
    if (filterModel['language']) {
      filters.language = filterModel['language'].filter;
    }

    return filters;
  }

  /**
   * Filtro numerico di AG Grid nel formato del server: "tipo:valore[:valoreFinale]", più
   * condizioni separate da ";" e unite da AND/OR.
   */
  private numberFilter(model: any): { spec: string; join?: string } | null {
    if (!model) return null;
    const conditions: any[] = model.conditions ?? [model];
    const parts = conditions
      .filter(c => c?.type && c.filter != null)
      .map(c => c.filterTo != null ? `${c.type}:${c.filter}:${c.filterTo}` : `${c.type}:${c.filter}`);
    if (parts.length === 0) return null;
    return { spec: parts.join(';'), join: model.operator };
  }

  saveGridState(): void {
    if (!this.gridApi) return;

    const columnState = this.gridApi.getColumnState();
    this.gridStateService.saveGridState(this.GRID_ID, {
      columnState,
      sortModel: [] // L'ordinamento è già nello stato delle colonne
    });

    this.showSnackBar('Grid configuration saved');
  }

  resetGridState(): void {
    if (!this.gridApi) return;

    this.gridStateService.clearGridState(this.GRID_ID);
    this.gridApi.resetColumnState();
    this.gridApi.sizeColumnsToFit();

    this.showSnackBar('Grid configuration reset to defaults');
  }

  openOnCardTrader(item: InventoryItem): void {
    if (item.blueprint?.cardTraderId) {
      const url = `https://www.cardtrader.com/cards/${item.blueprint.cardTraderId}`;
      window.open(url, '_blank');
    } else {
      this.showSnackBar('Questa carta non ha un ID CardTrader');
    }
  }

  /**
   * Modifiche in coda (non ancora inviate) per prodotto Card Trader. Si rileggono a ogni blocco
   * di righe: la coda è corta, e così si vedono anche le modifiche fatte dalla maschera.
   */
  private loadPendingEdits() {
    return this.pendingListingsService.getPendingListings(1, 5000, false).pipe(
      map((res: any) => {
        const list: any[] = res?.data?.items ?? [];
        const byProduct = new Map<number, any>();
        for (const pl of list) {
          if (pl.cardTraderProductId) byProduct.set(pl.cardTraderProductId, pl);
        }
        this.pendingEditCount = byProduct.size;
        return byProduct;
      }),
      // Senza la coda la griglia si mostra lo stesso, coi valori di Card Trader
      catchError(() => of(new Map<number, any>()))
    );
  }

  private withPendingEdit(item: InventoryItem, pendingEdits: Map<number, any>): InventoryItem {
    const pl = item.cardTraderProductId ? pendingEdits.get(item.cardTraderProductId) : undefined;
    if (!pl) return item;
    return {
      ...item,
      quantity: pl.quantity,
      listingPrice: pl.sellingPrice,
      condition: pl.condition,
      language: pl.language,
      isFoil: pl.isFoil,
      isSigned: pl.isSigned,
      tag: pl.tag,
      _pendingEdit: true
    } as InventoryItem;
  }

  /** Si modifica solo ciò che è già su Card Trader: il resto passa dalla maschera. */
  canEdit(item: InventoryItem | undefined): boolean {
    return !!item?.cardTraderProductId;
  }

  /** Una cella modificata diventa una modifica in coda; se non va, torna il valore di prima. */
  private onCellValueChanged(e: CellValueChangedEvent): void {
    const item = e.data as InventoryItem & { _pendingEdit?: boolean };
    // Il ripristino di un valore rifiutato non è una modifica dell'utente
    if (!item || e.source === 'revert' || e.oldValue === e.newValue) return;

    // Svuotare una cella vale solo per il tag
    if (e.newValue == null && e.colDef.field !== 'tag') {
      e.node.setDataValue(e.column, e.oldValue, 'revert');
      return;
    }

    this.pendingListingsService.queueInventoryEdit(item.id, this.toEditDto(item)).subscribe({
      next: () => {
        if (!item._pendingEdit) this.pendingEditCount++;
        item._pendingEdit = true;
        e.api.redrawRows({ rowNodes: [e.node] });
        this.showSnackBar('Modifica in coda: parte con "Sincronizza tutto su Card Trader"');
      },
      error: (err) => {
        e.node.setDataValue(e.column, e.oldValue, 'revert');
        this.snackBar.open(err?.error?.message || 'Modifica non salvata', 'Chiudi', { duration: 5000 });
      }
    });
  }

  private suggestedDiffers(item: any): boolean {
    const s = item?._suggested?.suggestedPrice;
    return s != null && Number(s) !== Number(item.listingPrice);
  }

  private renderSuggested(item: any): string {
    const s = item?._suggested;
    if (!s) return '<span class="suggested-none">—</span>';
    if (s.suggestedPrice == null) return '<span class="suggested-none">poche offerte</span>';
    const price = `€${Number(s.suggestedPrice).toFixed(2)}`;
    if (!this.suggestedDiffers(item)) return `<span class="suggested-same">${price}</span>`;
    const arrow = Number(s.suggestedPrice) > Number(item.listingPrice) ? '▲' : '▼';
    return `<span class="suggested-diff">${arrow} ${price}</span>`;
  }

  private suggestedTooltip(item: any): string {
    const s = item?._suggested;
    if (!s) return "Nessun calcolo dell'autopricer per questa inserzione";
    const when = new Date(s.calculatedAt).toLocaleString('it-IT', { dateStyle: 'short', timeStyle: 'short' });
    const click = this.suggestedDiffers(item) && this.canEdit(item) ? "\nClic: lo mette nell'inserzione (in coda)" : '';
    return `Calcolo del ${when} · ${s.comparableOffers} offerte confrontabili\n${s.reason}${click}`;
  }

  /** Clic sul suggerito: diventa il prezzo dell'inserzione, con la stessa modifica in coda della cella. */
  private applySuggestedPrice(item: any, node: any, api: GridApi): void {
    if (!this.suggestedDiffers(item) || !this.canEdit(item)) return;
    node.setDataValue('listingPrice', Number(item._suggested.suggestedPrice));
  }

  /** Prezzo suggerito su tutte le selezionate dove è diverso da quello dell'inserzione. */
  bulkApplySuggested(): void {
    this.applyBulk(
      item => this.suggestedDiffers(item) ? { listingPrice: Number((item as any)._suggested.suggestedPrice) } : null,
      'suggerito applicato');
  }

  bulkSetPrice(): void {
    const price = Number(this.bulkPrice);
    if (!price || price <= 0) {
      this.showSnackBar('Scrivi un prezzo maggiore di zero');
      return;
    }
    this.applyBulk(item => Number(item.listingPrice) !== price ? { listingPrice: price } : null, `prezzo a €${price.toFixed(2)}`);
  }

  bulkSetTag(): void {
    const tag = this.bulkTag.trim();
    this.applyBulk(item => (item.tag ?? '') !== tag ? { tag: tag || undefined } : null, tag ? `tag ${tag}` : 'tag tolto');
  }

  clearSelection(): void {
    this.gridApi?.deselectAll();
  }

  /**
   * Applica una modifica alle righe selezionate e la mette in coda in un colpo solo.
   * Le righe senza inserzione su Card Trader, o già con quel valore, si saltano.
   */
  private applyBulk(change: (item: InventoryItem) => Partial<InventoryItem> | null, label: string): void {
    const nodes = this.gridApi.getSelectedNodes().filter(n => !!n.data);
    const work: { node: IRowNode; data: InventoryItem }[] = [];
    let skipped = 0;

    for (const node of nodes) {
      const patch = this.canEdit(node.data) ? change(node.data) : null;
      if (!patch) { skipped++; continue; }
      work.push({ node, data: { ...node.data, ...patch } });
    }

    if (work.length === 0) {
      this.showSnackBar('Nessuna riga da cambiare fra le selezionate');
      return;
    }

    const edits = work.map(w => ({ inventoryItemId: w.data.id, ...this.toEditDto(w.data) }));
    this.bulkBusy = true;
    this.pendingListingsService.queueInventoryEditsBulk(edits).subscribe({
      next: () => {
        this.bulkBusy = false;
        for (const w of work) {
          if (!(w.node.data as any)._pendingEdit) this.pendingEditCount++;
          w.node.setData({ ...w.data, _pendingEdit: true } as InventoryItem);
        }
        this.gridApi.redrawRows({ rowNodes: work.map(w => w.node) });
        const extra = skipped ? ` (${skipped} saltate)` : '';
        this.snackBar.open(`${work.length} in coda: ${label}${extra}`, 'Chiudi', { duration: 4000 });
      },
      error: (err) => {
        this.bulkBusy = false;
        this.snackBar.open(err?.error?.message || 'Modifiche non salvate', 'Chiudi', { duration: 6000 });
      }
    });
  }

  private toEditDto(item: InventoryItem): InventoryEditDto {
    return {
      quantity: item.quantity,
      price: item.listingPrice ?? 0,
      condition: item.condition ?? '',
      language: item.language ?? '',
      isFoil: item.isFoil,
      isSigned: item.isSigned,
      tag: item.tag
    };
  }

  /** Chiude l'inserzione su Card Trader subito, senza coda: lo stesso cestino di "Le mie inserzioni". */
  closeListing(item: InventoryItem): void {
    if (!item?.cardTraderProductId) {
      this.showSnackBar("Questa riga non ha un'inserzione su Card Trader");
      return;
    }

    const name = item.blueprint?.name ?? 'carta';
    const code = item.blueprint?.expansion?.code ? ` (${item.blueprint.expansion.code})` : '';
    const what = `${item.quantity}x ${name}${code} · ${item.condition} · ${item.language}${item.isFoil ? ' · Foil' : ''} a €${item.listingPrice}`;
    if (!confirm(`Chiudere su Card Trader l'inserzione ${what}?
L'inserzione sparisce subito dal sito.`)) return;

    this.pendingListingsService.deleteCardTraderListing(item.cardTraderProductId).subscribe({
      next: () => {
        this.showSnackBar('Inserzione chiusa su Card Trader');
        this.gridApi.refreshInfiniteCache();
      },
      error: (err) => this.snackBar.open(err?.error?.message || "Errore durante la chiusura dell'inserzione", 'Chiudi', { duration: 5000 })
    });
  }

  private showSnackBar(message: string): void {
    this.snackBar.open(message, 'Close', {
      duration: 3000
    });
  }

  // Column Visibility Helper
  toggleColumnVisibility(colId: string): void {
    const col = this.gridApi.getColumn(colId);
    if (col) {
      this.gridApi.setColumnsVisible([colId], !col.isVisible());
      // this.saveGridState(); // Auto-save disabled
    }
  }

  isColumnVisible(colId: string): boolean {
    const col = this.gridApi?.getColumn(colId);
    return col ? col.isVisible() : true;
  }

  getAllColumns(): ColDef[] {
    return this.columnDefs.filter(col => col.field !== 'actions');
  }

  onColumnMoved(): void {
    // this.saveGridState(); // Auto-save disabled
  }

  onColumnVisible(): void {
    // this.saveGridState(); // Auto-save disabled
  }

  // Image Preview Logic
  previewImage: string | null = null;

  onCellMouseOver(params: any): void {
    if (params.colDef.field === 'blueprint.imageUrl' && params.value) {
      this.previewImage = params.value;
    }
  }

  onCellMouseOut(params: any): void {
    if (params.colDef.field === 'blueprint.imageUrl') {
      this.previewImage = null;
    }
  }

  openCreateListing(): void {
    const tabId = this.tabManager.openTab('/layout/products/create', 'Nuovo Articolo', 'add_circle');
    this.tabManager.setActiveTab(tabId);
  }
}
