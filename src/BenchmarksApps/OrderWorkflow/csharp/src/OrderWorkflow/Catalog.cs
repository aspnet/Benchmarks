using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace OrderWorkflow;

/// <summary>An immutable catalog product. Serializes to the contract's product shape.</summary>
public sealed class Product
{
    public required int Id { get; init; }
    public required string Sku { get; init; }
    public required string Name { get; init; }
    public required int CategoryId { get; init; }
    public required int BrandId { get; init; }
    public required long PriceCents { get; init; }
    public required long WeightGrams { get; init; }

    [JsonIgnore] public int InitialStock { get; init; }

    /// <summary>Indexes into <see cref="Catalog.Words"/> of the three name words.</summary>
    [JsonIgnore] public int[] WordIds { get; init; } = [];
}

/// <summary>Deterministic catalog generation (section 3.1) and static reference data.</summary>
public static class Catalog
{
    public const ulong Seed = 0x4C41524745563101;
    public const ulong Gamma = 0x9E3779B97F4A7C15;

    public static readonly string[] Adjectives =
        ["Compact", "Classic", "Rugged", "Smart", "Deluxe", "Portable", "Modern", "Vintage", "Ultra", "Eco", "Pro", "Essential", "Premium", "Mini", "Heavy", "Swift"];
    public static readonly string[] Materials =
        ["Steel", "Oak", "Cotton", "Leather", "Glass", "Bamboo", "Copper", "Ceramic", "Wool", "Carbon", "Linen", "Marble", "Nylon", "Granite", "Silk", "Titanium"];
    public static readonly string[] Nouns =
        ["Lamp", "Chair", "Kettle", "Backpack", "Desk", "Speaker", "Jacket", "Bottle", "Clock", "Blender", "Tent", "Mirror", "Shelf", "Camera", "Bicycle", "Rug"];

    /// <summary>All 48 name words: adjectives (0..15), materials (16..31), nouns (32..47).</summary>
    public static readonly string[] Words = [.. Adjectives, .. Materials, .. Nouns];

    public const int CategoryCount = 24;

    /// <summary>Category discount percent, indexed by categoryId (index 0 unused).</summary>
    public static readonly long[] CategoryDiscountPercent =
        [0, 0, 5, 10, 0, 15, 0, 5, 20, 0, 10, 0, 5, 0, 15, 0, 10, 5, 0, 20, 0, 10, 0, 5, 0];

    public static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }

    public static ulong Hash(ulong i, ulong f) => Mix64(Seed + (i * 16 + f) * Gamma);

    public static Product CreateProduct(int i)
    {
        var ui = (ulong)i;
        ulong h1 = Hash(ui, 1), h2 = Hash(ui, 2), h3 = Hash(ui, 3), h4 = Hash(ui, 4);
        int adj = (int)(h1 % 16), mat = (int)((h1 >> 8) % 16), noun = (int)((h1 >> 16) % 16);
        return new Product
        {
            Id = i,
            Sku = "SKU-" + i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture),
            Name = Adjectives[adj] + " " + Materials[mat] + " " + Nouns[noun],
            CategoryId = (int)(h2 % 24 + 1),
            BrandId = (int)((h2 >> 16) % 48 + 1),
            PriceCents = (long)(199 + h3 % 9801),
            WeightGrams = (long)(50 + (h3 >> 20) % 4951),
            InitialStock = i % 1000 == 0 ? 0 : (int)(20000 + h4 % 30001),
            WordIds = [adj, 16 + mat, 32 + noun],
        };
    }

    /// <summary>Generates products 1..n; index 0 of the result is null so that products[id] works.</summary>
    public static Product[] Generate(int n)
    {
        var products = new Product[n + 1];
        Parallel.For(1, n + 1, i => products[i] = CreateProduct(i));
        return products;
    }

    /// <summary>SHA-256 over the digest lines defined in section 3.1, as lowercase hex.</summary>
    public static string Digest(Product[] products)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sb = new StringBuilder();
        for (var i = 1; i < products.Length; i++)
        {
            var p = products[i];
            sb.Clear();
            sb.Append(p.Id).Append('|').Append(p.Sku).Append('|').Append(p.Name).Append('|')
              .Append(p.CategoryId).Append('|').Append(p.BrandId).Append('|').Append(p.PriceCents).Append('|')
              .Append(p.WeightGrams).Append('|').Append(p.InitialStock).Append('\n');
            sha.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static long TaxBps(string region) => region switch
    {
        "R1" => 0,
        "R2" => 500,
        "R3" => 625,
        "R4" => 725,
        "R5" => 800,
        "R6" => 875,
        "R7" => 950,
        "R8" => 1025,
        _ => -1,
    };

    public static bool IsValidRegion(string region) => TaxBps(region) >= 0;
}
