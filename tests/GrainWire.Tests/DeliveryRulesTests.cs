using DeliverySample.Contracts;
using DeliverySample.Server.Orders;
using DeliverySample.Server.Streets;

namespace GrainWire.Tests;

/// <summary>The delivery sample's checks and its map, without a server.</summary>
public sealed class DeliveryRulesTests
{
    private static readonly StreetMap s_streets = StreetMap.Load();
    private static readonly Shop s_shop = ShopCatalog.Find("lantern")!;

    [Fact]
    public void The_price_comes_from_the_menu()
    {
        List<OrderedDish>? dishes = OrderRules.Price(s_shop, [new OrderItem("dandan", 2), new OrderItem("greens", 1)]);
        Assert.Equal([new OrderedDish("Dan dan noodles", 2, 1390), new OrderedDish("Greens with garlic", 1, 650)], dishes);
    }

    [Theory]
    [InlineData("pizza", 1)]
    [InlineData("dandan", 0)]
    [InlineData("dandan", 10)]
    public void A_dish_that_is_not_on_the_menu_and_a_count_that_makes_no_sense_have_no_price(string dish, int count) =>
        Assert.Null(OrderRules.Price(s_shop, [new OrderItem(dish, count)]));

    [Fact]
    public void An_order_without_dishes_or_with_too_many_has_no_price()
    {
        Assert.Null(OrderRules.Price(s_shop, null));
        Assert.Null(OrderRules.Price(s_shop, []));
        Assert.Null(OrderRules.Price(s_shop, [.. Enumerable.Repeat(new OrderItem("dandan", 1), 21)]));
    }

    [Fact]
    public void A_note_is_trimmed_and_is_one_line_of_up_to_200_characters()
    {
        Assert.Equal("Call me \U0001F514", OrderRules.CleanNote("  Call me \U0001F514 "));
        Assert.Equal(200, OrderRules.CleanNote(new string('a', 200))!.Length);
        Assert.Null(OrderRules.CleanNote(new string('a', 201)));
        Assert.Null(OrderRules.CleanNote("two\nlines"));
        Assert.Null(OrderRules.CleanNote("half \ud83d"));
        Assert.Null(OrderRules.CleanNote("   "));
        Assert.Null(OrderRules.CleanNote(null));
    }

    [Fact]
    public void Only_places_on_the_map_are_in_the_city()
    {
        Assert.True(OrderRules.IsInCity(new GeoPoint(52.37, 4.9)));
        Assert.False(OrderRules.IsInCity(new GeoPoint(52.35, 4.9)));
        Assert.False(OrderRules.IsInCity(new GeoPoint(52.37, 4.95)));
        Assert.False(OrderRules.IsInCity(new GeoPoint(double.NaN, 4.9)));
        Assert.False(OrderRules.IsInCity(null));
    }

    [Fact]
    public void Every_shop_is_beside_a_street_and_has_a_way_to_every_other_one()
    {
        foreach (Shop from in ShopCatalog.All)
        {
            Assert.True(s_streets.HasStreetNear(from.At, 25), from.Name);
            foreach (Shop to in ShopCatalog.All.Where(s => s != from))
            {
                StreetRoute route = s_streets.Find(from.At, to.At, 1)!;
                double straight = OrderRules.Metres(Spot.From(from.At), Spot.From(to.At));
                Assert.InRange(route.Metres, straight * 0.95, straight * 2.5);
                Assert.True(OrderRules.Metres(Spot.From(route.Line[^1]), Spot.From(to.At)) < 25);
            }
        }
    }

    [Fact]
    public void The_steps_of_a_way_are_short_so_that_a_courier_can_leave_it_at_any_corner()
    {
        StreetRoute route = s_streets.Find(s_shop.At, new GeoPoint(52.3732, 4.88273), 1)!;
        Assert.All(route.Line.Zip(route.Line.Skip(1)), step => Assert.True(OrderRules.Metres(Spot.From(step.First), Spot.From(step.Second)) <= 41));
    }

    [Fact]
    public void A_way_goes_around_a_bridge_that_is_closed()
    {
        GeoPoint door = new(52.3732, 4.88273);
        StreetRoute route = s_streets.Find(s_shop.At, door, 6)!;
        Bridge bridge = route.Bridges[^1];
        StreetRoute around = s_streets.Find(s_shop.At, door, 6, bridge.At)!;
        Assert.DoesNotContain(around.Bridges, b => OrderRules.Metres(Spot.From(b.At), Spot.From(bridge.At)) < 20);
        Assert.True(around.Metres >= route.Metres);
        Assert.Equal(route.Metres / 30, route.Seconds, 0.1);
    }

    [Fact]
    public void A_door_beside_a_street_stays_where_it_is_and_one_in_the_water_moves_to_where_a_courier_can_come()
    {
        GeoPoint house = new(52.3732, 4.88273);
        Assert.Equal(house, s_streets.DoorNear(house));
        GeoPoint water = new(52.3812, 4.9035);
        Assert.False(s_streets.HasStreetNear(water, 100));
        GeoPoint quay = s_streets.DoorNear(water);
        Assert.True(s_streets.HasStreetNear(quay, 1));
        Assert.NotNull(s_streets.Find(s_shop.At, quay, 1));
    }

    [Fact]
    public void A_way_to_where_one_is_already_still_has_two_points()
    {
        StreetRoute route = s_streets.Find(s_shop.At, s_shop.At, 1)!;
        Assert.Equal(2, route.Line.Count);
        Assert.Equal(0, route.Metres);
    }
}
