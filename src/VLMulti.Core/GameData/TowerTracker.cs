namespace VLMulti.Core.GameData;

// Theo dõi tầng tháp của một acc: tầng đang đứng, tầng gần nhất đã lên (kể cả khi đang ở ngoài tháp), số lần ra khỏi
// tháp, và số tầng leo được trong 1 giờ qua (bảng chi tiết).
public sealed class TowerTracker
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan MinSpanForRate = TimeSpan.FromMinutes(5);

    // Mẫu (lúc, tầng) mỗi khi tầng đổi. Giữ thêm đúng một mẫu cũ hơn 1 giờ để làm mốc "1 giờ trước".
    private readonly Queue<(DateTime At, int Floor)> _samples = new();

    public int? Floor { get; private set; }
    // Tầng cao nhất gần đây (không mất khi ra khỏi tháp; lúc khởi động lấy từ cài đặt đã lưu – Seed)
    public int? LastFloor { get; private set; }
    public int Falls { get; private set; }
    public DateTime? LastFallAt { get; private set; }

    // Lúc mở app: tầng đã lưu từ lần chạy trước (chỉ để hiện, không tính tốc độ)
    public void Seed(int? floor)
    {
        if (LastFloor is null && floor is > 0) LastFloor = floor;
    }

    // Gọi mỗi lần đọc được tầng đang đứng (null = ngoài tháp). Trả về true nếu tầng đổi.
    public bool Update(DateTime now, int? floor)
    {
        if (floor == Floor) return false;
        if (floor is { } f)
        {
            // Tầng thấp hơn hẳn (game đặt lại tháp): mẫu cũ không còn dùng để tính
            if (_samples.Count > 0 && f < _samples.Last().Floor) _samples.Clear();
            _samples.Enqueue((now, f));
            Trim(now);
            LastFloor = f;
        }
        Floor = floor;
        return true;
    }

    private void Trim(DateTime now)
    {
        // Bỏ mẫu cũ, nhưng giữ lại mẫu gần nhất trước mốc 1 giờ (làm điểm so sánh)
        while (_samples.Count > 2 && now - _samples.ElementAt(1).At >= Window) _samples.Dequeue();
    }

    public void OnFall(DateTime now)
    {
        Falls++;
        LastFallAt = now;
    }

    public double? FloorsPerHour(DateTime now)
    {
        if (_samples.Count < 2) return null;
        var first = _samples.Peek();
        var span = now - first.At;
        return span < MinSpanForRate ? null : (_samples.Last().Floor - first.Floor) / span.TotalHours;
    }

    // Số tầng leo được trong 1 giờ qua: tầng gần nhất − tầng lúc 1 giờ trước (mẫu cuối cùng trước mốc đó). Theo dõi chưa
    // đủ 1 giờ thì tính từ lúc bắt đầu theo dõi (Since cho biết từ khi nào). null = chưa có mẫu nào.
    public (int Floors, DateTime Since)? ClimbedLastHour(DateTime now)
    {
        Trim(now);
        if (_samples.Count == 0) return null;
        var from = now - Window;
        var arr = _samples.ToArray();
        var baseIdx = 0;
        for (int i = 0; i < arr.Length; i++) if (arr[i].At <= from) baseIdx = i;
        var b = arr[baseIdx];
        return (Math.Max(0, arr[^1].Floor - b.Floor), b.At < from ? from : b.At);
    }
}
