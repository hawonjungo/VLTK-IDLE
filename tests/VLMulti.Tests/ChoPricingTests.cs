using VLMulti.Core.GameData;
using Xunit;

namespace VLMulti.Tests;

public class ChoPricingTests
{
    private static readonly Dictionary<string, long> NoManual = new();

    [Fact]
    public void Open_asks_undercut_by_2_percent_with_floor_from_sold_prices()
    {
        var t = ChoPricing.Table(new[]
        {
            ("A", 10_000L, false, true), ("A", 12_000L, false, true), ("A", 14_000L, false, true),
            ("A", 11_000L, true, false), ("A", 20_000L, true, false),
        }, NoManual);
        Assert.Equal((10_780L, 8_400L, "rao"), t["A"]);
    }

    [Fact]
    public void Dump_asks_below_half_the_sold_price_are_ignored()
    {
        var t = ChoPricing.Table(new[] { ("A", 20_000L, false, true), ("A", 5_000L, true, false), ("A", 19_000L, true, false) }, NoManual);
        Assert.Equal(18_620L, t["A"].P);
        // Chỉ còn giá phá: dùng giá đã bán
        var t2 = ChoPricing.Table(new[] { ("A", 20_000L, false, true), ("A", 5_000L, true, false) }, NoManual);
        Assert.Equal((20_000L, 14_000L, "đã bán"), t2["A"]);
    }

    [Fact]
    public void Floor_holds_when_market_drops_and_manual_price_only_without_data()
    {
        var t = ChoPricing.Table(new[] { ("A", 10_000L, false, true), ("A", 6_000L, true, false) }, new Dictionary<string, long> { ["A"] = 50_000, ["B"] = 30_000 });
        Assert.Equal((7_000L, 7_000L, "rao"), t["A"]);
        Assert.Equal((30_000L, 21_000L, "bạn đặt"), t["B"]);
        // Không ai đang rao, chưa từng bán: không có giá (trừ khi bạn đặt)
        Assert.False(ChoPricing.Table(new[] { ("C", 9_000L, false, false) }, NoManual).ContainsKey("C"));
    }
}
