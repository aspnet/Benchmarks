using System.Text.Json.Serialization;

namespace OrderWorkflow;

/// <summary>An immutable catalog product. Serializes to the public product shape.</summary>
public sealed class Product
{
    public required int Id { get; init; }
    public required string Sku { get; init; }
    public required string Name { get; init; }
    public required int CategoryId { get; init; }
    public required int BrandId { get; init; }
    public required long PriceCents { get; init; }
    public required long WeightGrams { get; init; }

    [JsonIgnore] public long InitialStock { get; init; }

    /// <summary>Word ids (0..47) of the adjective, material and noun in the name.</summary>
    [JsonIgnore] internal int[] WordIds { get; init; } = [];
}

public sealed class Catalog
{
    public const ulong Seed = 0x4C41524745563101UL;
    public const ulong Gamma = 0x9E3779B97F4A7C15UL;

    public static readonly string[] Adjectives =
        ["Compact", "Classic", "Rugged", "Smart", "Deluxe", "Portable", "Modern", "Vintage", "Ultra", "Eco", "Pro", "Essential", "Premium", "Mini", "Heavy", "Swift"];
    public static readonly string[] Materials =
        ["Steel", "Oak", "Cotton", "Leather", "Glass", "Bamboo", "Copper", "Ceramic", "Wool", "Carbon", "Linen", "Marble", "Nylon", "Granite", "Silk", "Titanium"];
    public static readonly string[] Nouns =
        ["Lamp", "Chair", "Kettle", "Backpack", "Desk", "Speaker", "Jacket", "Bottle", "Clock", "Blender", "Tent", "Mirror", "Shelf", "Camera", "Bicycle", "Rug"];

    private readonly Product[] _products; // index = id, slot 0 unused
    private readonly Dictionary<string, int> _wordIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SearchIndex[] _byCategory = new SearchIndex[Pricing.CategoryCount + 1];
    private readonly SearchIndex[] _byWord = new SearchIndex[48];

    public Catalog(int size)
    {
        Size = size;
        _products = new Product[size + 1];
        for (var i = 1; i <= size; i++)
            _products[i] = Generate(i);

        for (var w = 0; w < 16; w++)
        {
            _wordIds[Adjectives[w]] = w;
            _wordIds[Materials[w]] = 16 + w;
            _wordIds[Nouns[w]] = 32 + w;
        }

        var catLists = Enumerable.Range(0, Pricing.CategoryCount + 1).Select(_ => new List<Product>()).ToArray();
        var wordLists = Enumerable.Range(0, 48).Select(_ => new List<Product>()).ToArray();
        for (var i = 1; i <= size; i++)
        {
            var p = _products[i];
            catLists[p.CategoryId].Add(p);
            foreach (var w in p.WordIds)
                wordLists[w].Add(p);
        }
        for (var c = 1; c <= Pricing.CategoryCount; c++)
            _byCategory[c] = new SearchIndex(catLists[c]);
        for (var w = 0; w < 48; w++)
            _byWord[w] = new SearchIndex(wordLists[w]);
    }

    public int Size { get; }

    public Product? Get(long id) => id >= 1 && id <= Size ? _products[id] : null;

    public static ulong Mix64(ulong z)
    {
        unchecked
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    public static ulong Hash(ulong i, ulong f) => unchecked(Mix64(Seed + (i * 16 + f) * Gamma));

    public static Product Generate(int id)
    {
        var i = (ulong)id;
        ulong h1 = Hash(i, 1), h2 = Hash(i, 2), h3 = Hash(i, 3), h4 = Hash(i, 4);
        int adj = (int)(h1 % 16), mat = (int)((h1 >> 8) % 16), noun = (int)((h1 >> 16) % 16);
        return new Product
        {
            Id = id,
            Sku = "SKU-" + id.ToString("D6", System.Globalization.CultureInfo.InvariantCulture),
            Name = Adjectives[adj] + " " + Materials[mat] + " " + Nouns[noun],
            CategoryId = (int)(h2 % 24 + 1),
            BrandId = (int)((h2 >> 16) % 48 + 1),
            PriceCents = (long)(199 + h3 % 9801),
            WeightGrams = (long)(50 + (h3 >> 20) % 4951),
            InitialStock = id % 1000 == 0 ? 0 : (long)(20000 + h4 % 30001),
            WordIds = [adj, 16 + mat, 32 + noun],
        };
    }

    public SearchResult Search(SearchQuery q)
    {
        int wordId = -1;
        if (q.Word is not null && !_wordIds.TryGetValue(q.Word, out wordId))
            return new SearchResult(0, q.Page, q.PageSize, []);

        SearchIndex? catIndex = q.CategoryId is int c ? _byCategory[c] : null;
        SearchIndex? wordIndex = wordId >= 0 ? _byWord[wordId] : null;
        var index = (catIndex, wordIndex) switch
        {
            (not null, not null) => catIndex.IdAsc.Length <= wordIndex.IdAsc.Length ? catIndex : wordIndex,
            (not null, null) => catIndex,
            _ => wordIndex!,
        };
        var ordered = q.Sort switch
        {
            SearchSort.PriceAsc => index.PriceAsc,
            SearchSort.PriceDesc => index.PriceDesc,
            _ => index.IdAsc,
        };

        long skip = (q.Page - 1) * q.PageSize;
        long total = 0;
        var items = new List<Product>(Math.Min(q.PageSize, 64));
        foreach (var p in ordered)
        {
            if (q.CategoryId is int cat && p.CategoryId != cat) continue;
            if (wordId >= 0 && p.WordIds[0] != wordId && p.WordIds[1] != wordId && p.WordIds[2] != wordId) continue;
            if (p.PriceCents < q.MinPrice || p.PriceCents > q.MaxPrice) continue;
            if (total >= skip && items.Count < q.PageSize)
                items.Add(p);
            total++;
        }
        return new SearchResult(total, q.Page, q.PageSize, items);
    }

    private sealed class SearchIndex
    {
        public SearchIndex(List<Product> byId)
        {
            IdAsc = [.. byId];
            PriceAsc = [.. byId.OrderBy(p => p.PriceCents).ThenBy(p => p.Id)];
            PriceDesc = [.. byId.OrderByDescending(p => p.PriceCents).ThenBy(p => p.Id)];
        }

        public Product[] IdAsc { get; }
        public Product[] PriceAsc { get; }
        public Product[] PriceDesc { get; }
    }
}

public enum SearchSort { IdAsc, PriceAsc, PriceDesc }

public sealed record SearchQuery(int? CategoryId, string? Word, long MinPrice, long MaxPrice, SearchSort Sort, long Page, int PageSize);

public sealed record SearchResult(long Total, long Page, int PageSize, List<Product> Items);
