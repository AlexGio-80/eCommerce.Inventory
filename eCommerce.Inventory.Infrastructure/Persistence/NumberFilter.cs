using System.Globalization;
using System.Linq.Expressions;

namespace eCommerce.Inventory.Infrastructure.Persistence;

/// <summary>
/// Filtro numerico di una colonna AG Grid tradotto per il server. Arriva come testo
/// <c>tipo:valore[:valoreFinale]</c>, con più condizioni separate da <c>;</c> e unite da AND o OR
/// (es. <c>lessThanOrEqual:0.05</c>, <c>inRange:1:3</c>). I tipi sono quelli di AG Grid.
/// </summary>
public sealed class NumberFilter
{
    private readonly List<(string Type, decimal Value, decimal? To)> _conditions;
    private readonly bool _or;

    private NumberFilter(List<(string, decimal, decimal?)> conditions, bool or)
    {
        _conditions = conditions;
        _or = or;
    }

    /// <summary>Null se il testo è vuoto o non contiene condizioni valide.</summary>
    public static NumberFilter? Parse(string? spec, string? join)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;

        var conditions = new List<(string, decimal, decimal?)>();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split(':');
            if (bits.Length < 2 || !TryNumber(bits[1], out var value)) continue;
            decimal? to = bits.Length > 2 && TryNumber(bits[2], out var t) ? t : null;
            conditions.Add((bits[0], value, to));
        }

        return conditions.Count == 0
            ? null
            : new NumberFilter(conditions, string.Equals(join, "OR", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryNumber(string text, out decimal value)
        => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    public IQueryable<T> Apply<T>(IQueryable<T> query, Expression<Func<T, decimal>> selector)
    {
        Expression? combined = null;
        foreach (var (type, value, to) in _conditions)
        {
            var condition = Build(selector.Body, type, value, to);
            if (condition == null) continue;
            combined = combined == null
                ? condition
                : _or ? Expression.OrElse(combined, condition) : Expression.AndAlso(combined, condition);
        }

        return combined == null
            ? query
            : query.Where(Expression.Lambda<Func<T, bool>>(combined, selector.Parameters));
    }

    private static Expression? Build(Expression field, string type, decimal value, decimal? to)
    {
        var v = Expression.Constant(value);
        return type switch
        {
            "equals" => Expression.Equal(field, v),
            "notEqual" => Expression.NotEqual(field, v),
            "lessThan" => Expression.LessThan(field, v),
            "lessThanOrEqual" => Expression.LessThanOrEqual(field, v),
            "greaterThan" => Expression.GreaterThan(field, v),
            "greaterThanOrEqual" => Expression.GreaterThanOrEqual(field, v),
            // AG Grid: "In range" esclude gli estremi
            "inRange" when to.HasValue => Expression.AndAlso(
                Expression.GreaterThan(field, v),
                Expression.LessThan(field, Expression.Constant(to.Value))),
            _ => null
        };
    }
}
