namespace VLMulti.Core.GameData;

// 🏪 Chợ: định giá Đồ phổ cho acc chính bày bán
public static class ChoPricing
{
    // Giá bày từng món (tên món ghép → giá, sàn, nguồn), từ dữ liệu Chợ 7 ngày của người khác (rao bằng KNB):
    // - sàn = 70% trung vị giá ĐÃ BÁN (chưa bán lần nào: 70% trung vị giá rao);
    // - có người đang rao: rẻ hơn giá thấp nhất 2%, không dưới sàn; bỏ qua giá rao dưới 50% giá đã bán (rao phá giá);
    // - không ai rao nhưng từng bán: trung vị giá đã bán; chưa từng bán: giá bạn đặt (ChoPrices), sàn 70%.
    public static Dictionary<string, (long P, long Floor, string Src)> Table(IEnumerable<(string Name, long Price, bool Open, bool Sold)> others, IReadOnlyDictionary<string, long> manual)
    {
        var res = new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in others.Where(x => x.Price > 0).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var asks = g.Select(x => x.Price).OrderBy(x => x).ToList();
            var sold = g.Where(x => x.Sold).Select(x => x.Price).OrderBy(x => x).ToList();
            long soldMed = sold.Count > 0 ? sold[sold.Count / 2] : 0;
            long floor = (long)Math.Round((soldMed > 0 ? soldMed : asks[asks.Count / 2]) * 0.7);
            var open = g.Where(x => x.Open && (soldMed == 0 || x.Price >= soldMed * 0.5)).Select(x => x.Price).ToList();
            if (open.Count > 0) res[g.Key] = (Math.Max(floor, (long)Math.Round(open.Min() * 0.98)), floor, "rao");
            else if (soldMed > 0) res[g.Key] = (soldMed, floor, "đã bán");
        }
        foreach (var (n, p) in manual)
            if (p > 0 && !res.ContainsKey(n)) res[n] = (p, (long)Math.Round(p * 0.7), "bạn đặt");
        return res;
    }
}
