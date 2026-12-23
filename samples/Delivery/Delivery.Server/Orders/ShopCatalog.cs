using DeliverySample.Contracts;

namespace DeliverySample.Server.Orders;

/// <summary>The shops of the sample. They are made up; the streets are real.</summary>
public static class ShopCatalog
{
    /// <summary>Every shop.</summary>
    public static IReadOnlyList<Shop> All { get; } =
    [
        new("lantern", "Lantern Noodles", "Zeedijk", new GeoPoint(52.37476, 4.90077), 5,
        [
            new("dandan", "Dan dan noodles", 1390),
            new("wonton", "Wonton soup", 1150),
            new("greens", "Greens with garlic", 650),
        ]),
        new("night-oven", "Night Oven Pizza", "Haarlemmerdijk", new GeoPoint(52.38290, 4.88678), 6,
        [
            new("margherita", "Margherita", 1100),
            new("nduja", "Nduja and honey", 1450),
            new("tiramisu", "Tiramisu", 700),
        ]),
        new("canal-curry", "Canal Curry", "Utrechtsestraat", new GeoPoint(52.36376, 4.89823), 6,
        [
            new("dal", "Black dal", 1250),
            new("paneer", "Paneer tikka", 1390),
            new("naan", "Garlic naan", 390),
        ]),
        new("bright-bowl", "Bright Bowl", "Elandsgracht", new GeoPoint(52.36954, 4.88068), 4,
        [
            new("salmon", "Salmon bowl", 1490),
            new("tofu", "Crisp tofu bowl", 1290),
            new("miso", "Miso soup", 450),
        ]),
    ];

    /// <summary>The shop with an id, or null.</summary>
    public static Shop? Find(string? id) => All.FirstOrDefault(s => s.Id == id);
}
