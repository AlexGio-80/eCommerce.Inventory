using Microsoft.EntityFrameworkCore;
using eCommerce.Inventory.Application.Interfaces;
using eCommerce.Inventory.Domain.Entities;

namespace eCommerce.Inventory.Infrastructure.Persistence.Repositories;

public class InventoryItemRepository : IInventoryItemRepository
{
    private readonly ApplicationDbContext _context;

    public InventoryItemRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<InventoryItem> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .Include(i => i.Blueprint)
            .ThenInclude(b => b.Expansion)
            .ThenInclude(e => e.Game)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
    }

    public async Task<IEnumerable<InventoryItem>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .Include(i => i.Blueprint)
            .ThenInclude(b => b.Expansion)
            .ThenInclude(e => e.Game)
            .ToListAsync(cancellationToken);
    }

    public async Task<(IEnumerable<InventoryItem> Items, int TotalCount)> GetPagedAsync(int page, int pageSize, CancellationToken cancellationToken = default)
    {
        // Optimization: Count without includes
        var totalCount = await _context.InventoryItems.CountAsync(cancellationToken);

        var items = await _context.InventoryItems
            .Include(i => i.Blueprint)
            .ThenInclude(b => b.Expansion)
            .ThenInclude(e => e.Game)
            .AsNoTracking()
            .OrderByDescending(i => i.DateAdded)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task AddAsync(InventoryItem item, CancellationToken cancellationToken = default)
    {
        await _context.InventoryItems.AddAsync(item, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(InventoryItem item, CancellationToken cancellationToken = default)
    {
        _context.InventoryItems.Update(item);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var item = await GetByIdAsync(id, cancellationToken);
        if (item != null)
        {
            _context.InventoryItems.Remove(item);
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<InventoryItem> GetByCardTraderProductIdAsync(int cardTraderProductId, CancellationToken cancellationToken = default)
    {
        return await _context.InventoryItems
            .Include(i => i.Blueprint)
            .ThenInclude(b => b.Expansion)
            .ThenInclude(e => e.Game)
            .FirstOrDefaultAsync(i => i.CardTraderProductId == cardTraderProductId, cancellationToken);
    }

    /// <summary>
    /// Build a filtered query for inventory items (for server-side AG-Grid filtering)
    /// </summary>
    public IQueryable<InventoryItem> GetFilteredQuery(
        string? searchTerm = null,
        string? cardName = null,
        string? expansionName = null,
        string? condition = null,
        string? language = null,
        string? expansionCode = null,
        string? sortBy = null,
        bool sortDescending = false,
        string? tag = null,
        string? collectorNumber = null,
        NumberFilter? quantity = null,
        NumberFilter? purchasePrice = null,
        NumberFilter? listingPrice = null)
    {
        var query = _context.InventoryItems
            .Include(i => i.Blueprint)
                .ThenInclude(b => b.Expansion)
                    .ThenInclude(e => e.Game)
            .AsNoTracking();

        // Global search across multiple fields
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            query = query.Where(i =>
                i.Blueprint.Name.Contains(searchTerm) ||
                i.Blueprint.Expansion.Name.Contains(searchTerm) ||
                i.Condition.Contains(searchTerm) ||
                i.Language.Contains(searchTerm));
        }

        // Specific column filters
        if (!string.IsNullOrWhiteSpace(cardName))
        {
            query = query.Where(i => i.Blueprint.Name.Contains(cardName));
        }

        if (!string.IsNullOrWhiteSpace(expansionName))
        {
            query = query.Where(i => i.Blueprint.Expansion.Name.Contains(expansionName));
        }

        if (!string.IsNullOrWhiteSpace(expansionCode))
        {
            query = query.Where(i => i.Blueprint.Expansion.Code.Contains(expansionCode));
        }

        if (!string.IsNullOrWhiteSpace(condition))
        {
            query = query.Where(i => i.Condition.Contains(condition));
        }

        if (!string.IsNullOrWhiteSpace(language))
        {
            query = query.Where(i => i.Language.Contains(language));
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            query = query.Where(i => i.Tag != null && i.Tag.Contains(tag));
        }

        if (!string.IsNullOrWhiteSpace(collectorNumber))
        {
            query = query.Where(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number")!.Contains(collectorNumber));
        }

        if (quantity != null) query = quantity.Apply(query, i => (decimal)i.Quantity);
        if (purchasePrice != null) query = purchasePrice.Apply(query, i => i.PurchasePrice);
        if (listingPrice != null) query = listingPrice.Apply(query, i => i.ListingPrice);

        return ApplySort(query, sortBy, sortDescending);
    }

    /// <summary>
    /// Ordinamento della griglia Inventario. A parità di valore si ordina per espansione e numero di
    /// raccolta, così filtrando un'espansione le carte escono in ordine di numero. Senza colonna
    /// scelta: le ultime aggiunte in cima.
    /// </summary>
    private static IQueryable<InventoryItem> ApplySort(IQueryable<InventoryItem> query, string? sortBy, bool desc)
    {
        IOrderedQueryable<InventoryItem> ordered;
        switch (sortBy)
        {
            case "collectorNumber":
                // Il numero è testo dentro FixedProperties: prima la lunghezza e poi il testo,
                // così 2 viene prima di 10 e 039 prima di 249.
                ordered = desc
                    ? query.OrderByDescending(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number")!.Length)
                        .ThenByDescending(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number"))
                    : query.OrderBy(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number")!.Length)
                        .ThenBy(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number"));
                return ordered.ThenBy(i => i.Id);
            case "cardName": ordered = Order(query, i => i.Blueprint.Name, desc); break;
            case "expansionName": ordered = Order(query, i => i.Blueprint.Expansion.Name, desc); break;
            case "expansionCode": ordered = Order(query, i => i.Blueprint.Expansion.Code, desc); break;
            case "quantity": ordered = Order(query, i => i.Quantity, desc); break;
            case "purchasePrice": ordered = Order(query, i => i.PurchasePrice, desc); break;
            case "listingPrice": ordered = Order(query, i => i.ListingPrice, desc); break;
            case "condition": ordered = Order(query, i => i.Condition, desc); break;
            case "language": ordered = Order(query, i => i.Language, desc); break;
            case "isFoil": ordered = Order(query, i => i.IsFoil, desc); break;
            case "isSigned": ordered = Order(query, i => i.IsSigned, desc); break;
            case "isAltered": ordered = Order(query, i => i.IsAltered, desc); break;
            case "tag": ordered = Order(query, i => i.Tag, desc); break;
            default:
                return query.OrderByDescending(i => i.DateAdded).ThenByDescending(i => i.Id);
        }

        return ordered
            .ThenBy(i => i.Blueprint.Expansion.Name)
            .ThenBy(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number")!.Length)
            .ThenBy(i => SqlFunctions.JsonValue(i.Blueprint.FixedProperties, "$.collector_number"))
            .ThenBy(i => i.Id);
    }

    private static IOrderedQueryable<InventoryItem> Order<TKey>(
        IQueryable<InventoryItem> query,
        System.Linq.Expressions.Expression<Func<InventoryItem, TKey>> key,
        bool desc)
        => desc ? query.OrderByDescending(key) : query.OrderBy(key);
}
