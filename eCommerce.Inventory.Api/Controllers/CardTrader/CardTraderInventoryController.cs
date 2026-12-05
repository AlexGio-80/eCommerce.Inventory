using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using eCommerce.Inventory.Application.Interfaces;
using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.ExternalServices.CardTrader.Services;
using eCommerce.Inventory.Infrastructure.Persistence;
using eCommerce.Inventory.Infrastructure.Services;

namespace eCommerce.Inventory.Api.Controllers.CardTrader;

[ApiController]
[Route("api/cardtrader/inventory")]
public class CardTraderInventoryController : ControllerBase
{
    private readonly IInventoryItemRepository _inventoryItemRepository;
    private readonly ICardTraderApiService _cardTraderApiService;
    private readonly IApplicationDbContext _context;
    private readonly ILogger<CardTraderInventoryController> _logger;

    public CardTraderInventoryController(
        IInventoryItemRepository inventoryItemRepository,
        ICardTraderApiService cardTraderApiService,
        IApplicationDbContext context,
        ILogger<CardTraderInventoryController> logger)
    {
        _inventoryItemRepository = inventoryItemRepository;
        _cardTraderApiService = cardTraderApiService;
        _context = context;
        _logger = logger;
    }

    /// <summary>
    /// Get inventory items for Card Trader with pagination and filtering
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<Models.ApiResponse<Models.PagedResponse<InventoryItem>>>> GetInventoryItems(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? searchTerm = null,
        [FromQuery] string? cardName = null,
        [FromQuery] string? expansionName = null,
        [FromQuery] string? condition = null,
        [FromQuery] string? language = null,
        [FromQuery] string? expansionCode = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] string? tag = null,
        [FromQuery] string? collectorNumber = null,
        [FromQuery] string? quantity = null,
        [FromQuery] string? quantityJoin = null,
        [FromQuery] string? purchasePrice = null,
        [FromQuery] string? purchasePriceJoin = null,
        [FromQuery] string? listingPrice = null,
        [FromQuery] string? listingPriceJoin = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting inventory items - page: {Page}, pageSize: {PageSize}, searchTerm: {SearchTerm}, sort: {SortBy} {SortDir}",
            page, pageSize, searchTerm, sortBy, sortDir);

        if (_inventoryItemRepository is not Infrastructure.Persistence.Repositories.InventoryItemRepository repository)
        {
            return StatusCode(500, Models.ApiResponse<Models.PagedResponse<InventoryItem>>.ErrorResult(
                "Repository dell'inventario non supportato"));
        }

        var query = repository.GetFilteredQuery(
            searchTerm, cardName, expansionName, condition, language, expansionCode,
            sortBy, string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase),
            tag, collectorNumber,
            NumberFilter.Parse(quantity, quantityJoin),
            NumberFilter.Parse(purchasePrice, purchasePriceJoin),
            NumberFilter.Parse(listingPrice, listingPriceJoin));

        // Get total count
        var filteredTotalCount = await query.CountAsync(cancellationToken);

        // Apply pagination
        var filteredItems = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var filteredPagedData = Models.PagedResponse<InventoryItem>.Create(
            items: filteredItems,
            page: page,
            pageSize: pageSize,
            totalCount: filteredTotalCount
        );

        return Ok(Models.ApiResponse<Models.PagedResponse<InventoryItem>>.SuccessResult(filteredPagedData));
    }

    /// <summary>
    /// Get a specific inventory item by ID
    /// </summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<Models.ApiResponse<InventoryItem>>> GetInventoryItemById(int id, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Getting inventory item {ItemId} for Card Trader", id);
        var item = await _inventoryItemRepository.GetByIdAsync(id, cancellationToken);

        if (item == null)
        {
            _logger.LogWarning("Inventory item {ItemId} not found", id);
            return NotFound(Models.ApiResponse<InventoryItem>.ErrorResult($"Inventory item with ID {id} not found"));
        }

        return Ok(Models.ApiResponse<InventoryItem>.SuccessResult(item));
    }

    /// <summary>
    /// Add a new inventory item to Card Trader
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<Models.ApiResponse<InventoryItem>>> AddInventoryItem(
        [FromBody] CreateInventoryItemRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Adding new inventory item to Card Trader");

        var item = new InventoryItem
        {
            BlueprintId = request.BlueprintId,
            PurchasePrice = request.PurchasePrice,
            Quantity = request.Quantity,
            ListingPrice = request.ListingPrice,
            Condition = request.Condition,
            Language = request.Language,
            IsFoil = request.IsFoil,
            IsSigned = request.IsSigned,
            IsAltered = request.IsAltered,
            Location = request.Location,
            DateAdded = DateTime.UtcNow
        };

        await _inventoryItemRepository.AddAsync(item, cancellationToken);
        _logger.LogInformation("Inventory item {ItemId} added successfully", item.Id);

        var response = Models.ApiResponse<InventoryItem>.SuccessResult(item, "Inventory item created successfully");
        return CreatedAtAction(nameof(GetInventoryItemById), new { id = item.Id }, response);
    }

    /// <summary>
    /// Update an existing inventory item on Card Trader
    /// </summary>
    [HttpPut("{id}")]
    public async Task<ActionResult<Models.ApiResponse<InventoryItem>>> UpdateInventoryItem(
        int id,
        [FromBody] UpdateInventoryItemRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Updating inventory item {ItemId} on Card Trader", id);

        var item = await _inventoryItemRepository.GetByIdAsync(id, cancellationToken);
        if (item == null)
        {
            _logger.LogWarning("Inventory item {ItemId} not found for update", id);
            return NotFound(Models.ApiResponse<InventoryItem>.ErrorResult($"Inventory item with ID {id} not found"));
        }

        // Update only the provided fields
        if (request.ListingPrice.HasValue)
            item.ListingPrice = request.ListingPrice.Value;

        if (request.Quantity.HasValue)
            item.Quantity = request.Quantity.Value;

        if (!string.IsNullOrEmpty(request.Condition))
            item.Condition = request.Condition;

        if (!string.IsNullOrEmpty(request.Language))
            item.Language = request.Language;

        if (!string.IsNullOrEmpty(request.Tag))
            item.Tag = request.Tag;

        if (request.IsFoil.HasValue)
            item.IsFoil = request.IsFoil.Value;

        if (request.IsSigned.HasValue)
            item.IsSigned = request.IsSigned.Value;

        if (request.IsAltered.HasValue)
            item.IsAltered = request.IsAltered.Value;

        if (!string.IsNullOrEmpty(request.Location))
            item.Location = request.Location;

        await _inventoryItemRepository.UpdateAsync(item, cancellationToken);
        _logger.LogInformation("Inventory item {ItemId} updated successfully in local database", id);

        // Sync to Card Trader if the item has a CardTraderProductId
        if (item.CardTraderProductId.HasValue)
        {
            try
            {
                await _cardTraderApiService.UpdateProductOnCardTraderAsync(item, cancellationToken);
                _logger.LogInformation("Inventory item {ItemId} synced to Card Trader successfully", id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to sync inventory item {ItemId} to Card Trader", id);
                // Continue anyway - local update succeeded
            }
        }
        else
        {
            _logger.LogWarning("Inventory item {ItemId} does not have a CardTraderProductId, skipping Card Trader sync", id);
        }

        return Ok(Models.ApiResponse<InventoryItem>.SuccessResult(item, "Inventory item updated successfully"));
    }

    /// <summary>
    /// Delete an inventory item from Card Trader
    /// </summary>
    [HttpDelete("{id}")]
    public async Task<ActionResult<Models.ApiResponse<object>>> DeleteInventoryItem(int id, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Deleting inventory item {ItemId} from Card Trader", id);

        var item = await _inventoryItemRepository.GetByIdAsync(id, cancellationToken);
        if (item == null)
        {
            _logger.LogWarning("Inventory item {ItemId} not found for deletion", id);
            return NotFound(Models.ApiResponse<object>.ErrorResult($"Inventory item with ID {id} not found"));
        }

        await _inventoryItemRepository.DeleteAsync(id, cancellationToken);
        _logger.LogInformation("Inventory item {ItemId} deleted successfully", id);

        return Ok(Models.ApiResponse<object>.SuccessResult(null, "Inventory item deleted successfully"));
    }

    /// <summary>
    /// Prezzo suggerito per le righe della griglia Inventario: l'ultimo calcolo dell'autopricer per
    /// ogni copia, senza interrogare Card Trader. Le carte di valore sono di stanotte, il bulk ruota
    /// e può avere fino a una decina di giorni. Anteprime ed errori non contano.
    /// </summary>
    [HttpGet("suggested-prices")]
    public async Task<ActionResult<Models.ApiResponse<List<SuggestedPriceDto>>>> GetSuggestedPrices(
        [FromQuery] int[] ids,
        CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return Ok(Models.ApiResponse<List<SuggestedPriceDto>>.SuccessResult(new List<SuggestedPriceDto>()));
        }

        if (ids.Length > 500)
        {
            return BadRequest(Models.ApiResponse<List<SuggestedPriceDto>>.ErrorResult("Al massimo 500 righe per richiesta"));
        }

        var latest = await _context.PriceChangeLogs
            .AsNoTracking()
            .Where(l => l.InventoryItemId != null
                && ids.Contains(l.InventoryItemId.Value)
                && l.Trigger != PricingTrigger.Preview
                && l.Outcome != PricingOutcome.Failed)
            .GroupBy(l => l.InventoryItemId!.Value)
            .Select(g => g.OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).First())
            .ToListAsync(cancellationToken);

        var result = latest.Select(l =>
        {
            // Con mercato insufficiente o senza regola il "proposto" è il prezzo che c'era: non è un suggerimento
            var hasPrice = l.Outcome is not (PricingOutcome.InsufficientOffers or PricingOutcome.NoMatchingRule);
            return new SuggestedPriceDto
            {
                InventoryItemId = l.InventoryItemId!.Value,
                SuggestedPrice = hasPrice ? l.ProposedPrice : null,
                Outcome = l.Outcome.ToString(),
                ComparableOffers = l.ComparableOffersCount,
                CalculatedAt = l.CreatedAt,
                Reason = l.Reason
            };
        }).ToList();

        return Ok(Models.ApiResponse<List<SuggestedPriceDto>>.SuccessResult(result));
    }

    public class SuggestedPriceDto
    {
        public int InventoryItemId { get; set; }
        public decimal? SuggestedPrice { get; set; }
        public string Outcome { get; set; } = string.Empty;
        public int ComparableOffers { get; set; }
        public DateTime CalculatedAt { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>
    /// Get marketplace statistics for a blueprint (Min, Max, Avg price)
    /// </summary>
    [HttpGet("marketplace-stats/{blueprintId}")]
    public async Task<ActionResult<Application.DTOs.MarketplaceStatsDto>> GetMarketplaceStats(
        int blueprintId,
        [FromServices] IMarketplaceOfferCache offerCache,
        [FromQuery] string? condition = null,
        [FromQuery] string? language = null,
        [FromQuery] bool? isFoil = null,
        [FromQuery] bool? isSigned = null)
    {
        try
        {
            // La maschera "Nuovo Prodotto" la chiama a ogni cambio di condizione, lingua o foil, e
            // insieme al prezzo proposto: una sola lettura del marketplace per carta, con la
            // precedenza sul lavoro in background nel limite di Card Trader.
            using var interactive = CardTraderRequestPriority.BeginInteractive();
            var products = await offerCache.GetOrFetchAsync(
                blueprintId,
                MarketplaceOfferCache.ListingWorkflowMaxAge,
                ct => _cardTraderApiService.GetMarketplaceProductsAsync(blueprintId, ct),
                HttpContext.RequestAborted);

            if (!products.Any())
            {
                return Ok(new Application.DTOs.MarketplaceStatsDto
                {
                    BlueprintId = blueprintId,
                    MinPrice = 0,
                    MaxPrice = 0,
                    AveragePrice = 0,
                    TotalListings = 0
                });
            }

            // Filter products based on parameters
            var query = products.Where(p => p.PriceCents > 0);

            // Apply price cap (1000 EUR = 100,000 cents)
            // Users often upload cards with absurd values (placeholder)
            query = query.Where(p => p.PriceCents <= 100000);

            var filteredProducts = query.ToList();
            _logger.LogInformation("Blueprint {BlueprintId}: {Total} products after price cap filter", blueprintId, filteredProducts.Count);

            if (!string.IsNullOrWhiteSpace(condition))
            {
                // Card Trader uses both full names "Near Mint" and abbreviations "Nm" or "Mint"
                filteredProducts = filteredProducts.Where(p =>
                {
                    var prodCondition = string.IsNullOrWhiteSpace(p.Properties.Condition)
                        ? GetStringFromHash(p.PropertiesHash, "condition")
                        : p.Properties.Condition;

                    if (string.IsNullOrWhiteSpace(prodCondition)) return false;

                    if (prodCondition.Equals(condition, StringComparison.OrdinalIgnoreCase)) return true;

                    // Common abbreviations mapping
                    if (condition.Equals("Near Mint", StringComparison.OrdinalIgnoreCase) &&
                        (prodCondition.Equals("Nm", StringComparison.OrdinalIgnoreCase) || prodCondition.Equals("Mint", StringComparison.OrdinalIgnoreCase))) return true;
                    if (condition.Equals("Slightly Played", StringComparison.OrdinalIgnoreCase) && prodCondition.Equals("Sp", StringComparison.OrdinalIgnoreCase)) return true;
                    if (condition.Equals("Moderately Played", StringComparison.OrdinalIgnoreCase) && prodCondition.Equals("Mp", StringComparison.OrdinalIgnoreCase)) return true;
                    if (condition.Equals("Played", StringComparison.OrdinalIgnoreCase) && prodCondition.Equals("Pl", StringComparison.OrdinalIgnoreCase)) return true;
                    if (condition.Equals("Poor", StringComparison.OrdinalIgnoreCase) && prodCondition.Equals("Po", StringComparison.OrdinalIgnoreCase)) return true;

                    return false;
                }).ToList();
                _logger.LogInformation("After condition filter ({Condition}): {Count} products", condition, filteredProducts.Count);
            }

            if (!string.IsNullOrWhiteSpace(language))
            {
                // Card Trader uses both names "English" and codes "en"
                filteredProducts = filteredProducts.Where(p =>
                {
                    var prodLanguage = string.IsNullOrWhiteSpace(p.Properties.Language)
                        ? (GetStringFromHash(p.PropertiesHash, "language") ?? GetStringFromHash(p.PropertiesHash, "mtg_language"))
                        : p.Properties.Language;

                    if (string.IsNullOrWhiteSpace(prodLanguage)) return false;

                    if (prodLanguage.Equals(language, StringComparison.OrdinalIgnoreCase)) return true;

                    // Check codes
                    var code = language.ToLowerInvariant() switch
                    {
                        "english" => "en",
                        "italian" => "it",
                        "japanese" => "ja",
                        "french" => "fr",
                        "german" => "de",
                        "spanish" => "es",
                        "chinese" => "zh",
                        _ => null
                    };

                    return code != null && prodLanguage.Equals(code, StringComparison.OrdinalIgnoreCase);
                }).ToList();
                _logger.LogInformation("After language filter ({Language}): {Count} products", language, filteredProducts.Count);
            }

            if (isFoil.HasValue)
            {
                filteredProducts = filteredProducts.Where(p =>
                {
                    var prodFoil = (p.Properties.IsFoil == false && p.PropertiesHash.ContainsKey("mtg_foil"))
                        ? GetBoolFromHash(p.PropertiesHash, "mtg_foil")
                        : p.Properties.IsFoil;
                    return prodFoil == isFoil.Value;
                }).ToList();
                _logger.LogInformation("After foil filter ({IsFoil}): {Count} products", isFoil.Value, filteredProducts.Count);
            }

            if (isSigned.HasValue)
            {
                filteredProducts = filteredProducts.Where(p =>
                {
                    var prodSigned = (p.Properties.IsSigned == false && p.PropertiesHash.ContainsKey("signed"))
                        ? GetBoolFromHash(p.PropertiesHash, "signed")
                        : p.Properties.IsSigned;
                    return prodSigned == isSigned.Value;
                }).ToList();
                _logger.LogInformation("After signed filter ({IsSigned}): {Count} products", isSigned.Value, filteredProducts.Count);
            }

            if (!filteredProducts.Any() && products.Any())
            {
                // Log sample properties to help debug if no products matched
                var sample = products.Take(3).Select(p => new
                {
                    Cond = p.Properties.Condition,
                    Lang = p.Properties.Language,
                    Hash = p.PropertiesHash
                });
                _logger.LogWarning("Zero listings found for Blueprint {BlueprintId} with filters. Sample products: {@Sample}", blueprintId, sample);
            }

            var validProducts = filteredProducts;

            if (!validProducts.Any())
            {
                return Ok(new Application.DTOs.MarketplaceStatsDto
                {
                    BlueprintId = blueprintId,
                    MinPrice = 0,
                    MaxPrice = 0,
                    AveragePrice = 0,
                    TotalListings = 0
                });
            }

            var minPriceCents = validProducts.Min(p => p.PriceCents);
            var maxPriceCents = validProducts.Max(p => p.PriceCents);
            var avgPriceCents = validProducts.Average(p => p.PriceCents);

            return Ok(new Application.DTOs.MarketplaceStatsDto
            {
                BlueprintId = blueprintId,
                MinPrice = minPriceCents / 100m,
                MaxPrice = maxPriceCents / 100m,
                AveragePrice = Math.Round((decimal)avgPriceCents / 100m, 2),
                TotalListings = validProducts.Count,
                Currency = validProducts.First().PriceCurrency
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting marketplace stats for blueprint {BlueprintId}", blueprintId);
            return StatusCode(500, "Error getting marketplace stats");
        }
    }

    /// <summary>
    /// Backfill del campo Tag su InventoryItems: per ogni item con CardTraderProductId,
    /// cerca il Tag nella PendingListing corrispondente e lo copia sull'InventoryItem.
    /// Da eseguire una tantum per allineare gli item creati prima del sistema di Tag.
    /// </summary>
    [HttpPost("backfill-tags")]
    public async Task<ActionResult<Models.ApiResponse<object>>> BackfillInventoryItemTags(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting backfill of Tag on InventoryItems");

        var dbContext = _context as Microsoft.EntityFrameworkCore.DbContext;

        // Tag per CardTraderProductId da PendingListings (più recente in caso di duplicati)
        var tagByProductId = await dbContext!.Set<PendingListing>()
            .AsNoTracking()
            .Where(pl => pl.Tag != null && pl.CardTraderProductId != null)
            .GroupBy(pl => pl.CardTraderProductId!.Value)
            .Select(g => new
            {
                CardTraderProductId = g.Key,
                Tag = g.OrderByDescending(pl => pl.CreatedAt).First().Tag!
            })
            .ToDictionaryAsync(x => x.CardTraderProductId, x => x.Tag, cancellationToken);

        if (!tagByProductId.Any())
        {
            return Ok(Models.ApiResponse<object>.SuccessResult(
                new { Updated = 0, Message = "Nessuna PendingListing con Tag trovata." }));
        }

        var productIds = tagByProductId.Keys.ToList();

        var itemsToUpdate = await _context.InventoryItems
            .Where(ii => ii.CardTraderProductId != null
                         && productIds.Contains(ii.CardTraderProductId!.Value)
                         && ii.Tag == null)
            .ToListAsync(cancellationToken);

        int updated = 0;
        foreach (var item in itemsToUpdate)
        {
            if (tagByProductId.TryGetValue(item.CardTraderProductId!.Value, out var tag))
            {
                item.Tag = tag;
                updated++;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Backfill Tag InventoryItems completato: {Updated}/{Total} aggiornati",
            updated, itemsToUpdate.Count);

        return Ok(Models.ApiResponse<object>.SuccessResult(new
        {
            Updated = updated,
            TotalWithoutTag = itemsToUpdate.Count,
            Message = $"Backfill completato: {updated} InventoryItem aggiornati."
        }));
    }

    private string? GetStringFromHash(Dictionary<string, object> hash, string key)
    {
        if (hash.TryGetValue(key, out var val))
        {
            if (val is System.Text.Json.JsonElement elem)
            {
                return elem.ValueKind == System.Text.Json.JsonValueKind.String ? elem.GetString() : elem.ToString();
            }
            return val?.ToString();
        }
        return null;
    }

    private bool? GetBoolFromHash(Dictionary<string, object> hash, string key)
    {
        if (hash.TryGetValue(key, out var val))
        {
            if (val is System.Text.Json.JsonElement elem)
            {
                if (elem.ValueKind == System.Text.Json.JsonValueKind.True) return true;
                if (elem.ValueKind == System.Text.Json.JsonValueKind.False) return false;
            }
            if (val is bool b) return b;
        }
        return null;
    }
}

public class CreateInventoryItemRequest
{
    public int BlueprintId { get; set; }
    public decimal PurchasePrice { get; set; }
    public int Quantity { get; set; }
    public decimal ListingPrice { get; set; }
    public string Condition { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public bool IsFoil { get; set; }
    public bool IsSigned { get; set; }
    public bool IsAltered { get; set; }
    public string Location { get; set; } = string.Empty;
}

public class UpdateInventoryItemRequest
{
    public decimal? ListingPrice { get; set; }
    public int? Quantity { get; set; }
    public string? Condition { get; set; }
    public string? Language { get; set; }
    public string? Tag { get; set; }
    public bool? IsFoil { get; set; }
    public bool? IsSigned { get; set; }
    public bool? IsAltered { get; set; }
    public string? Location { get; set; }
}
