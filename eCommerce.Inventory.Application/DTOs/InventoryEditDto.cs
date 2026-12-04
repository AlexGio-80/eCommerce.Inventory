using System.ComponentModel.DataAnnotations;

namespace eCommerce.Inventory.Application.DTOs;

/// <summary>
/// Modifica di un'inserzione fatta dalla griglia Inventario: diventa una modifica in coda, come
/// quella della maschera "Nuovo Prodotto", e arriva su Card Trader solo con l'invio della coda.
/// </summary>
public class InventoryEditDto
{
    [Range(1, int.MaxValue, ErrorMessage = "La quantità deve essere almeno 1")]
    public int Quantity { get; set; }

    [Range(0.01, double.MaxValue, ErrorMessage = "Il prezzo deve essere maggiore di zero")]
    public decimal Price { get; set; }

    [Required]
    public string Condition { get; set; } = string.Empty;

    [Required]
    public string Language { get; set; } = string.Empty;

    public bool IsFoil { get; set; }

    public bool IsSigned { get; set; }

    public string? Tag { get; set; }
}

/// <summary>Una riga di una modifica in blocco dalla griglia Inventario.</summary>
public class InventoryEditBulkItemDto : InventoryEditDto
{
    public int InventoryItemId { get; set; }
}
