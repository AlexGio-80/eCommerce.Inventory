using eCommerce.Inventory.Application.DTOs;
using eCommerce.Inventory.Application.Interfaces;
using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.ExternalServices.CardTrader.Mappers;
using eCommerce.Inventory.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace eCommerce.Inventory.Api.Controllers;

[ApiController]
[Route("api/pending-listings")]
public class PendingListingsController : ControllerBase
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ICardTraderApiService _cardTraderService;
    private readonly IPriceRefreshQueue _priceRefreshQueue;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PendingListingsController> _logger;

    public PendingListingsController(
        ApplicationDbContext dbContext,
        ICardTraderApiService cardTraderService,
        IPriceRefreshQueue priceRefreshQueue,
        IConfiguration configuration,
        ILogger<PendingListingsController> logger)
    {
        _dbContext = dbContext;
        _cardTraderService = cardTraderService;
        _priceRefreshQueue = priceRefreshQueue;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Get pending listings with filtering
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<Models.ApiResponse<PagedResponse<PendingListing>>>> GetPendingListings(
        [FromQuery] bool? isSynced = null,
        [FromQuery] bool hasError = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var query = _dbContext.PendingListings
            .Include(p => p.Blueprint)
            .ThenInclude(b => b.Expansion)
            .ThenInclude(e => e.Game)
            .AsNoTracking()
            .AsQueryable();

        if (isSynced.HasValue)
        {
            query = query.Where(p => p.IsSynced == isSynced.Value);
        }

        if (hasError)
        {
            query = query.Where(p => p.SyncError != null);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var pagedResponse = new PagedResponse<PendingListing>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };

        return Ok(Models.ApiResponse<PagedResponse<PendingListing>>.SuccessResult(pagedResponse));
    }

    /// <summary>
    /// Returns all existing listings for a given blueprint:
    /// - InventoryItems (synced from CT, represent the actual current state)
    /// - Plus any unsynced PendingListings not yet pushed to CT
    /// Used to populate the "Le mie inserzioni" panel in the Create Listing form.
    /// </summary>
    [HttpGet("by-blueprint/{blueprintId:int}")]
    public async Task<ActionResult<Models.ApiResponse<IEnumerable<BlueprintListingInfoDto>>>> GetListingsByBlueprint(
        int blueprintId,
        CancellationToken cancellationToken = default)
    {
        // InventoryItems = what's currently on CT (after last product sync)
        var inventoryItems = await _dbContext.InventoryItems
            .AsNoTracking()
            .Where(ii => ii.BlueprintId == blueprintId && ii.Quantity > 0)
            .ToListAsync(cancellationToken);

        // All PendingListings for this blueprint (synced or not)
        var pendingListings = await _dbContext.PendingListings
            .AsNoTracking()
            .Where(pl => pl.BlueprintId == blueprintId)
            .ToListAsync(cancellationToken);

        var result = new List<BlueprintListingInfoDto>();

        // Map InventoryItems → enrich with matching unsynced PendingListing if present
        var unsyncedByProductId = pendingListings
            .Where(pl => !pl.IsSynced && pl.CardTraderProductId.HasValue)
            .ToDictionary(pl => pl.CardTraderProductId!.Value, pl => pl);

        foreach (var ii in inventoryItems)
        {
            PendingListing? pendingEdit = ii.CardTraderProductId.HasValue
                ? unsyncedByProductId.GetValueOrDefault(ii.CardTraderProductId.Value)
                : null;

            PendingListing? syncedPending = pendingEdit == null && ii.CardTraderProductId.HasValue
                ? pendingListings.FirstOrDefault(pl => pl.IsSynced && pl.CardTraderProductId == ii.CardTraderProductId)
                : null;

            // If there is a pending edit queued, show its values (latest intent)
            var source = pendingEdit != null
                ? new
                {
                    Quantity = pendingEdit.Quantity,
                    SellingPrice = pendingEdit.SellingPrice,
                    PurchasePrice = pendingEdit.PurchasePrice,
                    Condition = pendingEdit.Condition,
                    Language = pendingEdit.Language,
                    IsFoil = pendingEdit.IsFoil,
                    IsSigned = pendingEdit.IsSigned,
                    Description = pendingEdit.Description,
                    Tag = pendingEdit.Tag
                }
                : new
                {
                    Quantity = ii.Quantity,
                    SellingPrice = ii.ListingPrice,
                    PurchasePrice = ii.PurchasePrice,
                    Condition = ii.Condition,
                    Language = ii.Language,
                    IsFoil = ii.IsFoil,
                    IsSigned = ii.IsSigned,
                    Description = ii.Description,
                    // InventoryItems synced from CT don't carry the user's tag; fall back to the synced PendingListing
                    Tag = ii.Tag ?? syncedPending?.Tag
                };

            result.Add(new BlueprintListingInfoDto
            {
                InventoryItemId = ii.Id,
                PendingListingId = pendingEdit?.Id,
                CardTraderProductId = ii.CardTraderProductId,
                Quantity = source.Quantity,
                SellingPrice = source.SellingPrice,
                PurchasePrice = source.PurchasePrice,
                Condition = source.Condition,
                // CT stores short language codes ("en", "it"); normalize to full names for the form dropdown
                Language = CardTraderDtoMapper.NormalizeLanguageCode(source.Language),
                IsFoil = source.IsFoil,
                IsSigned = source.IsSigned,
                Description = source.Description,
                Tag = source.Tag,
                Status = pendingEdit != null ? "pending-edit"
                    : syncedPending != null ? "synced"
                    : "ct-native"
            });
        }

        // Add unsynced PendingListings with no CardTraderProductId (pure new listings not yet on CT)
        var pureNew = pendingListings
            .Where(pl => !pl.IsSynced && !pl.CardTraderProductId.HasValue)
            .ToList();

        foreach (var pl in pureNew)
        {
            result.Add(new BlueprintListingInfoDto
            {
                InventoryItemId = null,
                PendingListingId = pl.Id,
                CardTraderProductId = null,
                Quantity = pl.Quantity,
                SellingPrice = pl.SellingPrice,
                PurchasePrice = pl.PurchasePrice,
                Condition = pl.Condition,
                Language = pl.Language,
                IsFoil = pl.IsFoil,
                IsSigned = pl.IsSigned,
                Description = pl.Description,
                Tag = pl.Tag,
                Status = "pending-new"
            });
        }

        return Ok(Models.ApiResponse<IEnumerable<BlueprintListingInfoDto>>.SuccessResult(result));
    }

    /// <summary>
    /// Add a listing to the pending queue.
    /// - Normal mode: if duplicate exists (same blueprint/condition/language/price/foil/signed), sums quantities.
    /// - Update mode (IsUpdate=true): creates a new record with CardTraderProductId pre-filled so sync calls UPDATE on CT.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<Models.ApiResponse<PendingListing>>> CreatePendingListing(
        [FromBody] CreatePendingListingDto dto,
        CancellationToken cancellationToken = default)
    {
        var blueprint = await _dbContext.Blueprints
            .FindAsync(new object[] { dto.BlueprintId }, cancellationToken);

        if (blueprint == null)
        {
            return BadRequest(Models.ApiResponse<PendingListing>.ErrorResult("Blueprint not found"));
        }

        // Update-mode: skip duplicate check, always create a fresh record linked to the CT product
        if (!dto.IsUpdate)
        {
            var existingItem = await _dbContext.PendingListings
                .FirstOrDefaultAsync(p =>
                    !p.IsSynced &&
                    p.BlueprintId == dto.BlueprintId &&
                    p.Condition == dto.Condition &&
                    p.Language == dto.Language &&
                    p.SellingPrice == dto.Price &&
                    p.IsFoil == dto.IsFoil &&
                    p.IsSigned == dto.IsSigned,
                    cancellationToken);

            if (existingItem != null)
            {
                existingItem.Quantity += dto.Quantity;

                // Stesso prezzo, quindi stessa carta per il riprezzo: vale la proposta più recente.
                if (dto.SuggestedPrice.HasValue)
                {
                    existingItem.SuggestedPrice = dto.SuggestedPrice;
                }

                if (dto.GradingScore.HasValue)
                {
                    existingItem.GradingScore = dto.GradingScore;
                    existingItem.GradingConditionCode = dto.GradingConditionCode;
                    existingItem.GradingCentering = dto.GradingCentering;
                    existingItem.GradingCorners = dto.GradingCorners;
                    existingItem.GradingEdges = dto.GradingEdges;
                    existingItem.GradingSurface = dto.GradingSurface;
                    existingItem.GradingConfidence = dto.GradingConfidence;
                    existingItem.GradingImagesCount = dto.GradingImagesCount;
                    existingItem.GradingNotes = dto.GradingNotes;
                }

                await _dbContext.SaveChangesAsync(cancellationToken);

                return Ok(Models.ApiResponse<PendingListing>.SuccessResult(
                    existingItem,
                    $"Quantity added to existing item. New total: {existingItem.Quantity}"));
            }
        }

        var pendingListing = new PendingListing
        {
            BlueprintId = dto.BlueprintId,
            Quantity = dto.Quantity,
            SellingPrice = dto.Price,
            SuggestedPrice = dto.SuggestedPrice,
            PurchasePrice = dto.PurchasePrice,
            Condition = dto.Condition,
            Language = dto.Language,
            IsFoil = dto.IsFoil,
            IsSigned = dto.IsSigned,
            Description = dto.Description,
            Tag = dto.Tag,
            CreatedAt = DateTime.UtcNow,
            IsSynced = false,
            IsUpdate = dto.IsUpdate,
            CardTraderProductId = dto.CardTraderProductId,
            GradingScore = dto.GradingScore,
            GradingConditionCode = dto.GradingConditionCode,
            GradingCentering = dto.GradingCentering,
            GradingCorners = dto.GradingCorners,
            GradingEdges = dto.GradingEdges,
            GradingSurface = dto.GradingSurface,
            GradingConfidence = dto.GradingConfidence,
            GradingImagesCount = dto.GradingImagesCount,
            GradingNotes = dto.GradingNotes
        };

        _dbContext.PendingListings.Add(pendingListing);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(
            nameof(GetPendingListing),
            new { id = pendingListing.Id },
            Models.ApiResponse<PendingListing>.SuccessResult(pendingListing, "Pending listing created successfully"));
    }

    /// <summary>
    /// Modifica dalla griglia Inventario di un'inserzione già su Card Trader. Come la maschera:
    /// se per quel prodotto c'è già una modifica in coda si aggiorna quella, altrimenti se ne crea
    /// una nuova (<c>IsUpdate</c>). Card Trader cambia solo con l'invio della coda.
    /// Prezzo d'acquisto e descrizione restano quelli dell'inserzione.
    /// </summary>
    [HttpPost("inventory-edit/{inventoryItemId:int}")]
    public async Task<ActionResult<Models.ApiResponse<PendingListing>>> QueueInventoryEdit(
        int inventoryItemId,
        [FromBody] InventoryEditDto dto,
        CancellationToken cancellationToken = default)
    {
        var (pending, error) = await StageInventoryEditAsync(inventoryItemId, dto, cancellationToken);
        if (pending == null)
        {
            return BadRequest(Models.ApiResponse<PendingListing>.ErrorResult(error!));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(Models.ApiResponse<PendingListing>.SuccessResult(pending, "Modifica aggiunta alla coda"));
    }

    /// <summary>
    /// Modifiche in blocco dalla griglia Inventario (righe selezionate): stesse regole della
    /// modifica singola, salvate tutte insieme. Se una riga non va, non si salva niente.
    /// </summary>
    [HttpPost("inventory-edit/bulk")]
    public async Task<ActionResult<Models.ApiResponse<object>>> QueueInventoryEditsBulk(
        [FromBody] List<InventoryEditBulkItemDto> edits,
        CancellationToken cancellationToken = default)
    {
        if (edits.Count == 0)
        {
            return BadRequest(Models.ApiResponse<object>.ErrorResult("Nessuna riga da modificare"));
        }

        if (edits.Count > 1000)
        {
            return BadRequest(Models.ApiResponse<object>.ErrorResult("Al massimo 1000 righe alla volta"));
        }

        var errors = new List<string>();
        foreach (var edit in edits)
        {
            var (pending, error) = await StageInventoryEditAsync(edit.InventoryItemId, edit, cancellationToken);
            if (pending == null)
            {
                errors.Add($"Riga {edit.InventoryItemId}: {error}");
            }
        }

        if (errors.Count > 0)
        {
            return BadRequest(Models.ApiResponse<object>.ErrorResult(
                $"Nessuna modifica salvata: {errors.Count} righe non valide", errors));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(Models.ApiResponse<object>.SuccessResult(
            new { Count = edits.Count }, $"{edits.Count} modifiche aggiunte alla coda"));
    }

    /// <summary>
    /// Prepara (senza salvare) la modifica in coda di un'inserzione già su Card Trader: aggiorna
    /// quella già in coda per lo stesso prodotto, o ne crea una nuova (<c>IsUpdate</c>).
    /// Prezzo d'acquisto e descrizione restano quelli dell'inserzione.
    /// </summary>
    private async Task<(PendingListing? Pending, string? Error)> StageInventoryEditAsync(
        int inventoryItemId,
        InventoryEditDto dto,
        CancellationToken cancellationToken)
    {
        var inventoryItem = await _dbContext.InventoryItems
            .AsNoTracking()
            .FirstOrDefaultAsync(ii => ii.Id == inventoryItemId, cancellationToken);

        if (inventoryItem == null)
        {
            return (null, "Inserzione non trovata");
        }

        if (!inventoryItem.CardTraderProductId.HasValue)
        {
            return (null, "Questa riga non ha un'inserzione su Card Trader da modificare");
        }

        var productId = inventoryItem.CardTraderProductId.Value;

        // Local prima: in blocco una modifica appena preparata non è ancora a database
        var pending = _dbContext.PendingListings.Local
                .FirstOrDefault(pl => !pl.IsSynced && pl.CardTraderProductId == productId)
            ?? await _dbContext.PendingListings
                .FirstOrDefaultAsync(pl => !pl.IsSynced && pl.CardTraderProductId == productId, cancellationToken);

        if (pending == null)
        {
            // Il tag delle inserzioni lette da Card Trader può mancare: si ripiega sull'ultima pubblicata.
            var syncedTag = inventoryItem.Tag ?? await _dbContext.PendingListings
                .Where(pl => pl.IsSynced && pl.CardTraderProductId == productId)
                .OrderByDescending(pl => pl.CreatedAt)
                .Select(pl => pl.Tag)
                .FirstOrDefaultAsync(cancellationToken);

            pending = new PendingListing
            {
                BlueprintId = inventoryItem.BlueprintId,
                PurchasePrice = inventoryItem.PurchasePrice,
                Description = inventoryItem.Description,
                Tag = syncedTag,
                CreatedAt = DateTime.UtcNow,
                IsSynced = false,
                IsUpdate = true,
                CardTraderProductId = productId
            };
            _dbContext.PendingListings.Add(pending);
        }

        pending.Quantity = dto.Quantity;
        pending.SellingPrice = dto.Price;
        pending.Condition = dto.Condition;
        pending.Language = CardTraderDtoMapper.NormalizeLanguageCode(dto.Language);
        pending.IsFoil = dto.IsFoil;
        pending.IsSigned = dto.IsSigned;
        pending.Tag = string.IsNullOrWhiteSpace(dto.Tag) ? null : dto.Tag.Trim();
        pending.SyncError = null;

        return (pending, null);
    }

    /// <summary>
    /// Get a single pending listing
    /// </summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<Models.ApiResponse<PendingListing>>> GetPendingListing(int id, CancellationToken cancellationToken = default)
    {
        var item = await _dbContext.PendingListings
            .Include(p => p.Blueprint)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (item == null)
        {
            return NotFound(Models.ApiResponse<PendingListing>.ErrorResult($"Pending listing with ID {id} not found"));
        }

        return Ok(Models.ApiResponse<PendingListing>.SuccessResult(item));
    }

    /// <summary>
    /// Update a pending listing.
    /// If the listing is already synced (IsSynced=true), it is re-queued as an UPDATE operation:
    /// IsSynced is reset to false and IsUpdate is set to true so the next sync calls CT's update API.
    /// </summary>
    [HttpPut("{id}")]
    public async Task<ActionResult<Models.ApiResponse<PendingListing>>> UpdatePendingListing(
        int id,
        [FromBody] CreatePendingListingDto dto,
        CancellationToken cancellationToken = default)
    {
        var item = await _dbContext.PendingListings.FindAsync(new object[] { id }, cancellationToken);

        if (item == null)
        {
            return NotFound(Models.ApiResponse<PendingListing>.ErrorResult($"Pending listing with ID {id} not found"));
        }

        item.BlueprintId = dto.BlueprintId;
        item.Quantity = dto.Quantity;
        item.SellingPrice = dto.Price;
        item.SuggestedPrice = dto.SuggestedPrice;
        item.PurchasePrice = dto.PurchasePrice;
        item.Condition = dto.Condition;
        item.Language = dto.Language;
        item.IsFoil = dto.IsFoil;
        item.IsSigned = dto.IsSigned;
        item.Description = dto.Description;
        item.Tag = dto.Tag;
        item.SyncError = null;

        // If re-editing a synced listing: re-queue it as an UPDATE (not a new CREATE on CT)
        if (item.IsSynced)
        {
            item.IsSynced = false;
            item.IsUpdate = true;
            item.SyncedAt = null;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(Models.ApiResponse<PendingListing>.SuccessResult(item, "Pending listing updated successfully"));
    }

    /// <summary>
    /// Delete a pending listing
    /// </summary>
    [HttpDelete("{id}")]
    public async Task<ActionResult<Models.ApiResponse<object>>> DeletePendingListing(int id, CancellationToken cancellationToken = default)
    {
        var item = await _dbContext.PendingListings.FindAsync(new object[] { id }, cancellationToken);

        if (item == null)
        {
            return NotFound(Models.ApiResponse<object>.ErrorResult($"Pending listing with ID {id} not found"));
        }

        _dbContext.PendingListings.Remove(item);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Ok(Models.ApiResponse<object>.SuccessResult(null, "Pending listing deleted successfully"));
    }

    /// <summary>
    /// Chiude un'inserzione su Card Trader, subito e non dalla coda: è il caso di chi vende delle
    /// copie a mano e vuole togliere un'inserzione intera. Toglie anche la riga a magazzino, come
    /// fa la sincronizzazione con i prodotti spariti, e le modifiche in coda per quel prodotto.
    /// </summary>
    [HttpDelete("card-trader/{cardTraderProductId:int}")]
    public async Task<ActionResult<Models.ApiResponse<object>>> DeleteCardTraderListing(
        int cardTraderProductId,
        CancellationToken cancellationToken = default)
    {
        // Con l'invio della coda in corso, una modifica allo stesso prodotto potrebbe partire dopo la chiusura.
        if (!await SyncLock.WaitAsync(0, cancellationToken))
        {
            return Conflict(Models.ApiResponse<object>.ErrorResult(
                "Un invio a Card Trader è in corso: aspetta che finisca e riprova"));
        }

        try
        {
            try
            {
                await _cardTraderService.DeleteProductOnCardTraderAsync(cardTraderProductId, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Già chiusa su Card Trader (venduta o tolta dal sito): resta da allineare il database.
                _logger.LogInformation("Prodotto Card Trader {ProductId} già assente: allineo il magazzino", cardTraderProductId);
            }

            var localItems = await _dbContext.InventoryItems
                .Where(ii => ii.CardTraderProductId == cardTraderProductId)
                .ToListAsync(cancellationToken);
            foreach (var localItem in localItems)
            {
                // Le righe di ordine puntano all'articolo senza cascata: con vendite collegate si azzera.
                var hasOrders = await _dbContext.OrderItems
                    .AnyAsync(oi => EF.Property<int?>(oi, "InventoryItemId") == localItem.Id, cancellationToken);
                if (hasOrders)
                    localItem.Quantity = 0;
                else
                    _dbContext.InventoryItems.Remove(localItem);
            }

            var queuedEdits = await _dbContext.PendingListings
                .Where(pl => !pl.IsSynced && pl.CardTraderProductId == cardTraderProductId)
                .ToListAsync(cancellationToken);
            _dbContext.PendingListings.RemoveRange(queuedEdits);

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Inserzione Card Trader {ProductId} chiusa dalla maschera: {Items} righe a magazzino e {Edits} modifiche in coda tolte",
                cardTraderProductId, localItems.Count, queuedEdits.Count);

            return Ok(Models.ApiResponse<object>.SuccessResult(null, "Inserzione chiusa su Card Trader"));
        }
        finally
        {
            SyncLock.Release();
        }
    }

    /// <summary>
    /// Sync all pending listings to Card Trader.
    /// Records with IsUpdate=true and CardTraderProductId set call CT's update API instead of create.
    /// </summary>
    [HttpPost("sync")]
    public async Task<ActionResult<Models.ApiResponse<object>>> SyncPendingListings(CancellationToken cancellationToken = default)
    {
        // Un solo invio alla volta, da qualunque parte arrivi (PC o telefono). Il 17/10 un secondo
        // invio partito mentre il primo non aveva ancora salvato ha ripubblicato le stesse righe:
        // Card Trader le ha accorpate ai prodotti appena creati, e a database sono nate due copie
        // dello stesso prodotto, che hanno bloccato la sincronizzazione dell'inventario per dieci giorni.
        if (!await SyncLock.WaitAsync(0, cancellationToken))
        {
            return Conflict(Models.ApiResponse<object>.ErrorResult(
                "Un invio a Card Trader è già in corso: aspetta che finisca e ricarica la coda"));
        }

        try
        {
            return await SyncPendingListingsCoreAsync(cancellationToken);
        }
        finally
        {
            SyncLock.Release();
        }
    }

    private static readonly SemaphoreSlim SyncLock = new(1, 1);

    private async Task<ActionResult<Models.ApiResponse<object>>> SyncPendingListingsCoreAsync(CancellationToken cancellationToken)
    {
        var pendingItems = await _dbContext.PendingListings
            .Include(p => p.Blueprint)
            .Where(p => !p.IsSynced)
            .ToListAsync(cancellationToken);

        int successCount = 0;
        int errorCount = 0;
        var repriceBlueprintIds = new HashSet<int>();
        var atRulesPriceBlueprintIds = new HashSet<int>();

        foreach (var pending in pendingItems)
        {
            try
            {
                var inventoryItem = new InventoryItem
                {
                    BlueprintId = pending.BlueprintId,
                    Blueprint = pending.Blueprint,
                    Quantity = pending.Quantity,
                    ListingPrice = pending.SellingPrice,
                    Condition = pending.Condition,
                    Language = pending.Language,
                    IsFoil = pending.IsFoil,
                    IsSigned = pending.IsSigned,
                    Description = pending.Description,
                    Tag = pending.Tag,
                    PurchasePrice = pending.PurchasePrice,
                    CardTraderProductId = pending.CardTraderProductId
                };

                if (pending.IsUpdate && pending.CardTraderProductId.HasValue)
                {
                    await _cardTraderService.UpdateProductOnCardTraderAsync(inventoryItem, cancellationToken);
                    pending.IsSynced = true;
                    pending.SyncedAt = DateTime.UtcNow;
                    pending.SyncError = null;

                    // Aggiorna subito l'InventoryItem locale in modo che il pannello
                    // "Le mie inserzioni" rifletta i nuovi valori senza attendere la sync notturna
                    var localItem = await _dbContext.InventoryItems
                        .FirstOrDefaultAsync(ii => ii.CardTraderProductId == pending.CardTraderProductId, cancellationToken);
                    if (localItem != null)
                    {
                        localItem.Quantity = pending.Quantity;
                        localItem.ListingPrice = pending.SellingPrice;
                        localItem.PurchasePrice = pending.PurchasePrice;
                        localItem.Condition = pending.Condition;
                        localItem.Language = pending.Language;
                        localItem.IsFoil = pending.IsFoil;
                        localItem.IsSigned = pending.IsSigned;
                        localItem.Description = pending.Description;
                        localItem.Tag = pending.Tag;
                    }
                }
                else
                {
                    var cardTraderId = await _cardTraderService.CreateProductOnCardTraderAsync(inventoryItem, cancellationToken);
                    pending.IsSynced = true;
                    pending.SyncedAt = DateTime.UtcNow;
                    pending.CardTraderProductId = cardTraderId;
                    pending.SyncError = null;

                    // La copia locale va creata subito, non attendendo la sincronizzazione notturna:
                    // l'autopricer valuta gli InventoryItem a magazzino, e finché la riga non esiste
                    // la carta appena caricata non è riprezzabile.
                    // Prima le righe create da questo stesso invio, non ancora salvate: due righe della
                    // coda uguali finiscono nello stesso prodotto, e la query sul database non le vede.
                    var existingItem = _dbContext.InventoryItems.Local
                        .FirstOrDefault(ii => ii.CardTraderProductId == cardTraderId)
                        ?? await _dbContext.InventoryItems
                            .FirstOrDefaultAsync(ii => ii.CardTraderProductId == cardTraderId, cancellationToken);

                    if (existingItem != null)
                    {
                        // Card Trader può accorpare l'inserzione a un prodotto già esistente: due righe
                        // locali con lo stesso prodotto ne lascerebbero una fuori da ogni aggiornamento,
                        // perché la sincronizzazione ne riconcilia una sola per CardTraderProductId.
                        existingItem.Quantity = pending.Quantity;
                        existingItem.ListingPrice = pending.SellingPrice;
                        existingItem.PurchasePrice = pending.PurchasePrice;
                        existingItem.Condition = pending.Condition;
                        existingItem.Language = pending.Language;
                        existingItem.IsFoil = pending.IsFoil;
                        existingItem.IsSigned = pending.IsSigned;
                        existingItem.Description = pending.Description;
                        existingItem.Tag = pending.Tag;
                        pending.InventoryItem = existingItem;
                    }
                    else
                    {
                        inventoryItem.CardTraderProductId = cardTraderId;
                        // Stesso ripiego che usa la sincronizzazione quando Card Trader non
                        // restituisce la collocazione: la colonna non ammette null.
                        inventoryItem.Location = "Unknown";
                        _dbContext.InventoryItems.Add(inventoryItem);
                        pending.InventoryItem = inventoryItem;
                    }
                }

                if (IsAtRulesPrice(pending))
                {
                    atRulesPriceBlueprintIds.Add(pending.BlueprintId);
                }
                else
                {
                    repriceBlueprintIds.Add(pending.BlueprintId);
                }

                successCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error syncing pending listing {Id}", pending.Id);
                pending.SyncError = ex.Message;
                errorCount++;
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Un blueprint con anche una sola inserzione a un prezzo diverso da quello delle regole va
        // riprezzato: il riprezzo valuta tutte le copie della carta insieme.
        atRulesPriceBlueprintIds.ExceptWith(repriceBlueprintIds);
        if (atRulesPriceBlueprintIds.Count > 0)
        {
            _logger.LogInformation(
                "{Count} blueprint pubblicati al prezzo delle regole: riprezzo dopo la pubblicazione non necessario",
                atRulesPriceBlueprintIds.Count);
        }

        EnqueuePublishedListingsForRepricing(repriceBlueprintIds);

        var result = new
        {
            Total = pendingItems.Count,
            Success = successCount,
            Errors = errorCount
        };

        return Ok(Models.ApiResponse<object>.SuccessResult(
            result,
            $"Sync completed. Success: {successCount}, Errors: {errorCount}"));
    }

    /// <summary>
    /// L'inserzione è uscita dalla maschera al prezzo che le regole proponevano: il riprezzo
    /// calcolerebbe lo stesso valore, spendendo una lettura del marketplace (e spesso una scrittura)
    /// per niente. Lo scarto possibile sul sovrapprezzo di Card Trader, che prima della
    /// pubblicazione non si può ricavare, lo corregge la notturna, che tratta ancora la carta da nuova.
    /// </summary>
    private static bool IsAtRulesPrice(PendingListing pending)
        => pending.SuggestedPrice.HasValue && pending.SuggestedPrice.Value == pending.SellingPrice;

    /// <summary>
    /// Accoda per rivalutazione le carte appena pubblicate su Card Trader.
    ///
    /// Arrivano qui solo le carte il cui prezzo non è quello proposto dalle regole nella maschera
    /// (vedi <see cref="IsAtRulesPrice"/>): messo a mano, o proposta non disponibile per mercato
    /// insufficiente. Allinearlo al mercato solo con l'esecuzione
    /// notturna la lascerebbe fuori mercato per tutta la giornata. La valutazione costa una
    /// chiamata al marketplace per carta, soggetta al limite di 20 al minuto, quindi non può
    /// avvenire dentro questa richiesta: si accoda e ci pensa <c>PriceRefreshWorker</c>.
    ///
    /// Un errore qui non deve far fallire la sincronizzazione: le inserzioni sono già su
    /// Card Trader, e la notturna riprende comunque le carte rimaste indietro.
    /// </summary>
    private void EnqueuePublishedListingsForRepricing(IReadOnlyCollection<int> blueprintIds)
    {
        if (blueprintIds.Count == 0) return;

        if (!_configuration.GetValue("AutoPricing:RepriceOnListingSync", false))
        {
            _logger.LogDebug(
                "Reprice delle nuove inserzioni disabilitato da configurazione (AutoPricing:RepriceOnListingSync)");
            return;
        }

        try
        {
            foreach (var blueprintId in blueprintIds)
            {
                _priceRefreshQueue.Enqueue(blueprintId, "inserzione pubblicata dalla maschera", PricingTrigger.ListingCreated);
            }

            _logger.LogInformation(
                "Accodati {Count} blueprint per rivalutazione dopo la pubblicazione delle inserzioni",
                blueprintIds.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Impossibile accodare le nuove inserzioni per la rivalutazione di prezzo");
        }
    }
}

public class BlueprintListingInfoDto
{
    public int? InventoryItemId { get; set; }
    public int? PendingListingId { get; set; }
    public int? CardTraderProductId { get; set; }
    public int Quantity { get; set; }
    public decimal SellingPrice { get; set; }
    public decimal PurchasePrice { get; set; }
    public string Condition { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public bool IsFoil { get; set; }
    public bool IsSigned { get; set; }
    public string? Description { get; set; }
    public string? Tag { get; set; }
    /// <summary>
    /// synced = on CT, no pending changes
    /// pending-edit = on CT, an update is queued
    /// ct-native = on CT, never managed via our software
    /// pending-new = in queue, not yet on CT
    /// </summary>
    public string Status { get; set; } = string.Empty;
}
