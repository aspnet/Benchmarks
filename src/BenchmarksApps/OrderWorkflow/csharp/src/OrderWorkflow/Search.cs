namespace OrderWorkflow;

public enum SearchSort { IdAsc, PriceAsc, PriceDesc }

public sealed record SearchQuery(int? Category, int? WordId, bool HasQ, long MinPrice, long MaxPrice, SearchSort Sort, long Page, int PageSize);

public sealed record SearchResult(long Total, long Page, int PageSize, List<Product> Items);

/// <summary>Search indexes built once at startup, plus query parsing and evaluation (section 5.1).</summary>
public sealed class SearchIndex
{
    // Per key, the matching products in each sort order. Keys: categories 1..24 and words 0..47.
    private readonly Product[][][] _byCategory = new Product[Catalog.CategoryCount + 1][][];
    private readonly Product[][][] _byWord = new Product[Catalog.Words.Length][][];
    private static readonly Dictionary<string, int> WordLookup = BuildWordLookup();

    public SearchIndex(Product[] products)
    {
        var all = products.Skip(1).ToArray();
        for (var c = 1; c <= Catalog.CategoryCount; c++)
        {
            var cat = c;
            _byCategory[c] = Orderings(all.Where(p => p.CategoryId == cat));
        }
        for (var w = 0; w < Catalog.Words.Length; w++)
        {
            var word = w;
            _byWord[w] = Orderings(all.Where(p => p.WordIds[word / 16] == word));
        }
    }

    private static Product[][] Orderings(IEnumerable<Product> source)
    {
        var byId = source.OrderBy(p => p.Id).ToArray();
        return
        [
            byId,
            byId.OrderBy(p => p.PriceCents).ThenBy(p => p.Id).ToArray(),
            byId.OrderByDescending(p => p.PriceCents).ThenBy(p => p.Id).ToArray(),
        ];
    }

    private static Dictionary<string, int> BuildWordLookup()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Catalog.Words.Length; i++) d[Catalog.Words[i]] = i;
        return d;
    }

    public SearchResult Execute(SearchQuery query)
    {
        Product[] source;
        if (query.HasQ && query.WordId is null)
        {
            source = [];
        }
        else if (query.Category is int c && (query.WordId is not int w || _byCategory[c][0].Length <= _byWord[w][0].Length))
        {
            source = _byCategory[c][(int)query.Sort];
        }
        else
        {
            source = _byWord[query.WordId!.Value][(int)query.Sort];
        }

        var skip = (query.Page - 1) * query.PageSize;
        var items = new List<Product>(query.PageSize);
        long total = 0;
        foreach (var p in source)
        {
            if (query.Category is int cat && p.CategoryId != cat) continue;
            if (query.WordId is int word && p.WordIds[word / 16] != word) continue;
            if (p.PriceCents < query.MinPrice || p.PriceCents > query.MaxPrice) continue;
            if (total >= skip && items.Count < query.PageSize) items.Add(p);
            total++;
        }
        return new SearchResult(total, query.Page, query.PageSize, items);
    }

    /// <summary>Parses a raw query string (with or without leading '?'). Returns null for invalid_query.</summary>
    public static SearchQuery? Parse(string rawQuery)
    {
        int? category = null;
        string? q = null;
        long? minPrice = null, maxPrice = null, page = null, pageSize = null;
        SearchSort? sort = null;

        var span = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        foreach (var part in span.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            if (eq < 0) return null;
            string key, value;
            try
            {
                key = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
                value = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return null;
            }
            if (value.Length == 0) return null;
            switch (key)
            {
                case "category":
                    if (category is not null || !Ids.TryParseBounded(value, 1, 24, false, out var c)) return null;
                    category = (int)c;
                    break;
                case "q":
                    if (q is not null || value.Length > 20 || !value.All(char.IsAsciiLetter)) return null;
                    q = value;
                    break;
                case "minPrice":
                    if (minPrice is not null || !Ids.TryParseBounded(value, 0, 1000000, true, out var mn)) return null;
                    minPrice = mn;
                    break;
                case "maxPrice":
                    if (maxPrice is not null || !Ids.TryParseBounded(value, 0, 1000000, true, out var mx)) return null;
                    maxPrice = mx;
                    break;
                case "sort":
                    if (sort is not null) return null;
                    sort = value switch
                    {
                        "id_asc" => SearchSort.IdAsc,
                        "price_asc" => SearchSort.PriceAsc,
                        "price_desc" => SearchSort.PriceDesc,
                        _ => null,
                    };
                    if (sort is null) return null;
                    break;
                case "page":
                    if (page is not null || !Ids.TryParseBounded(value, 1, Ids.MaxId, false, out var pg)) return null;
                    page = pg;
                    break;
                case "pageSize":
                    if (pageSize is not null || !Ids.TryParseBounded(value, 1, 50, false, out var ps)) return null;
                    pageSize = ps;
                    break;
                default:
                    return null;
            }
        }

        if (category is null && q is null) return null;
        var min = minPrice ?? 0;
        var max = maxPrice ?? long.MaxValue;
        if (min > max) return null;
        int? wordId = q is not null && WordLookup.TryGetValue(q, out var wid) ? wid : null;
        return new SearchQuery(category, wordId, q is not null, min, max, sort ?? SearchSort.IdAsc, page ?? 1, (int)(pageSize ?? 20));
    }
}
