namespace eCommerce.Inventory.Infrastructure.Persistence;

/// <summary>
/// Funzioni di SQL Server usabili nelle query LINQ, registrate in <see cref="ApplicationDbContext"/>.
/// Fuori da una query non hanno implementazione.
/// </summary>
public static class SqlFunctions
{
    /// <summary>
    /// <c>JSON_VALUE(json, path)</c>: legge un valore da una colonna JSON, per esempio il numero di
    /// raccolta da <c>Blueprint.FixedProperties</c> con il percorso <c>$.collector_number</c>.
    /// </summary>
    public static string? JsonValue(string? json, string path)
        => throw new NotSupportedException("JsonValue si usa solo dentro una query EF Core");
}
