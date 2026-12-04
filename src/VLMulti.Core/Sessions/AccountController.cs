using System.Text.Json;
using System.Text.RegularExpressions;
using VLMulti.Core.GameData;
using VLMulti.Core.Recovery;
using VLMulti.Core.Settings;

namespace VLMulti.Core.Sessions;

// Trình duyệt đang chạy trang game của một acc (WebView2 ở bản Desktop, Playwright ở bản Server)
public interface IGamePage
{
    // Gửi tin (JSON) vào trang cho agent.js
    void Post(string json);
    void Reload();
}

public enum StatusLevel { Info, Ok, Warn, Error, Notice }

public enum Health { Good, Warn, Bad }

// "Bộ não" của một acc, dùng chung cho bản Desktop và bản Server: đọc trạng thái từ agent.js,
// tự đăng nhập/vào game/tự hồi phục, kéo quái, luật tự đổi chế độ, cảnh báo.
// Không an toàn đa luồng: bên gọi phải gọi tuần tự (Desktop: luồng giao diện; Server: khoá theo acc).
public sealed class AccountController
{
    // Ngưỡng của bộ giám sát
    public static readonly TimeSpan SuperviseInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ScreenSettle = TimeSpan.FromSeconds(3);      // chờ màn hình ổn định rồi mới hành động
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(20);     // sau bấm đăng nhập mà vẫn ở màn đăng nhập → coi là thất bại
    private static readonly TimeSpan KickedLoginDelay = TimeSpan.FromSeconds(60); // bị đẩy ra: chờ trước khi đăng nhập lại
    // Trang không báo trạng thái quá lâu → coi là treo. Để rộng tay vì tải lại là phải đăng nhập lại.
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan CrashReloadDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NavFailRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ManualLoginWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatsSettle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NetErrorRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaintenanceRetryDelay = TimeSpan.FromMinutes(5);
    private DateTime _maintenanceNotedAt = DateTime.MinValue;
    // Thông báo của game cho thấy lỗi kết nối (không phải sai mật khẩu)
    private static readonly Regex NetErrorPattern = new(@"fetch|network|mạng|kết nối|time ?out|50[234]", RegexOptions.IgnoreCase);
    private static readonly Regex TowerFloorPattern = new(@"Tháp.*?tầng\s*(\d+)");
    private static readonly Regex BagPattern = new(@"^(\d+)\s*/\s*(\d+)$");

    // Đèn sức khoẻ trên trang web
    private static readonly TimeSpan HealthOutOfGame = TimeSpan.FromMinutes(3); // ngoài game lâu hơn → đỏ
    private static readonly TimeSpan HealthNoStatus = TimeSpan.FromSeconds(60); // trang im lặng lâu hơn → đỏ
    private static readonly TimeSpan HealthIdle = TimeSpan.FromMinutes(5);      // không tiến triển lâu hơn → vàng
    private static readonly TimeSpan NoPasswordAlertAfter = TimeSpan.FromSeconds(30);
    private const int BagWarnFree = 5;    // hòm còn ≤ 5 ô trống → cảnh báo
    private const int TowerLogEvery = 10; // ghi nhật ký mỗi 10 tầng

    // Luật tự đổi chế độ
    private static readonly TimeSpan AutoModeCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AutoModeMinGap = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan AutoModeWarmup = TimeSpan.FromSeconds(60);   // chờ đọc xong số lượt
    private static readonly TimeSpan ModeBlockDefault = TimeSpan.FromMinutes(60); // game tự đẩy ra → tạm bỏ qua
    private static readonly TimeSpan UserModeWindow = TimeSpan.FromSeconds(60);   // đổi chế độ trong lúc này coi là do bạn bấm
    private static readonly TimeSpan TowerReturnDelay = TimeSpan.FromSeconds(20); // chết trong tháp → chờ hồi sinh rồi vào lại
    private static readonly TimeSpan TowerCmdGap = TimeSpan.FromSeconds(60);

    private readonly IGamePage _page;
    private readonly AttemptLimiter _loginLimiter = new(6, TimeSpan.FromMinutes(30));
    private readonly AttemptLimiter _enterLimiter = new(3, TimeSpan.FromMinutes(10));
    private DateTime _lastEnterAt;
    private readonly AttemptLimiter _reloadLimiter = new(3, TimeSpan.FromMinutes(15));
    private readonly Dictionary<string, DateTime> _modeBlockedUntil = new();

    private bool _capture;

    // Trạng thái trang
    private bool _pageLoaded;
    private DateTime _lastStatusAt;
    private DateTime _screenSince;
    private DateTime? _crashedAt;
    private DateTime? _navFailedAt;

    // Đăng nhập tự động
    private DateTime? _loginSentAt;
    private DateTime _loginNotBefore;
    private int _loginFails;
    private bool _loginBlocked;
    private string _loginMsg = "";
    private (string User, string Pass, DateTime At)? _manualLogin;

    // Luật tự đổi chế độ
    private DateTime _lastAutoModeCheck;
    private DateTime _lastAutoModeCmd;
    private string? _pendingAutoMode;
    private DateTime _userModeAt;

    // Leo tháp: lúc vào tháp (để biết sống được bao lâu), các lần chết nhanh gần đây, lúc vào lại
    private DateTime _towerEnteredAt;
    private readonly List<DateTime> _fastDeaths = new();
    private DateTime _towerReturnAt;
    private DateTime _lastTowerCmd;

    // Mua Lệnh Bài Dã Tẩu trước khi vào Nhiệm Vụ
    private const int LdtDailyBuyMax = 100;
    private static readonly TimeSpan LdtBuyTimeout = TimeSpan.FromMinutes(3);
    private DateTime? _ldtBuyingSince;
    private DateTime? _ldtTriedDay;
    private bool _questByRule;

    // Kéo quái
    private DateTime _lastKiteAt;
    private int _kiteStep;
    private int _kiteTries;
    private string _lastKiteResult = "";

    // Lần gần nhất có sự kiện (dùng cho cảnh báo không có thời điểm riêng)
    private DateTime _lastNow;
    private int? _lastTowerFloor;
    private bool _doPhoRead; // tầng cuối cùng còn đứng trong tháp (để ghi "ngã ở tầng N")

    public AccountController(AccountSlot account, IGamePage page)
    {
        Account = account;
        _page = page;
        Tower.Seed(account.LastTowerFloor);
    }

    public AccountSlot Account { get; }
    public AccountStats Stats { get; } = new();
    public string Screen { get; private set; } = "loading";
    public string ModeText { get; private set; } = "";
    // Mã chế độ đang chạy: farm / dg / quest / tower
    public string ModeCode { get; private set; } = "";
    // Số lượt đọc từ bảng Nhiệm vụ của game: Dã Tẩu "đã làm/giới hạn hôm nay", Phó bản "còn/tối đa"
    public string DaTau { get; private set; } = "";
    public string PhoBan { get; private set; } = "";
    // Lệnh Bài Dã Tẩu: đang có, đã dùng hôm nay ("35/160"), đã mua hôm nay ở Kỳ Trân Các ("55/100");
    // và số nhiệm vụ Dã Tẩu tối đa mỗi ngày (200)
    public string LdtHave { get; private set; } = "";
    public string LdtUsed { get; private set; } = "";
    public string LdtBuy { get; private set; } = "";
    public string DaTauMaxPerDay { get; private set; } = "";
    public long? KnbLocked { get; private set; }
    // Dã Tẩu chỉ phần "đã làm/giới hạn hôm nay", bỏ ghi chú "(+34 lệnh bài)" của game cho khỏi hiểu nhầm
    public string DaTauToday => ModeRules.TryFraction(DaTau, out var a, out var b) ? $"{a}/{b}" : "";
    // Tầng Thông Thiên Tháp đang đứng (đọc từ tên bản đồ "Thông Thiên Tháp · tầng 632"), null khi ngoài tháp
    public int? TowerFloor => Tower.Floor;
    public TowerTracker Tower { get; } = new();
    // Hòm đồ: số ô đã dùng / tổng số ô (null khi chưa đọc được)
    public int? BagUsed { get; private set; }
    public int? BagMax { get; private set; }
    public bool BagNearlyFull => BagUsed is { } u && BagMax is { } m && m - u <= BagWarnFree;
    // Kinh nghiệm của cấp hiện tại ("92.5%") và nhiệm vụ đang theo dấu ("Dã Tẩu chuỗi 237 · Săn 32 … 0/32")
    public string Exp { get; private set; } = "";
    public string Tracker { get; private set; } = "";
    public ActivityLog Activity { get; } = new();
    // Boss Hoàng Kim: dòng trạng thái của game ("Đã hạ Boss đợt này. Đợt sau: 22:00"); đang xuất hiện = không phải dòng chờ
    public string BossHk { get; private set; } = "";
    // Lệnh Bài Sát Thủ đang có / số Sát Thủ đã hạ, ví dụ "10/60"
    public string Assassin { get; private set; } = "";
    // Chuyến thuyền còn hôm nay "2/3"; lượt Boss tuần còn "3/3" (+ " claim" khi nút Nhận rương tuần sáng)
    public string Boat { get; private set; } = "";
    public string WeekBoss { get; private set; } = "";
    public int BoatLeft => ModeRules.TryFraction(Boat, out var left, out _) ? left : 0;
    public int WeekBossLeft => ModeRules.TryFraction(WeekBoss, out var left, out _) ? left : 0;
    public bool WeekClaimable => WeekBoss.EndsWith(" claim");
    // Đồ phổ đang giữ trong Hành trang và Rương, ví dụ "Ngự Long Lượng Ngân Bảo Đao (rương)"
    public IReadOnlyList<string> DoPhoHeld { get; private set; } = Array.Empty<string>();

    // Dòng trạng thái ngắn hiện trên khung / trang web
    public string StatusText { get; private set; } = "Đang khởi tạo";
    public StatusLevel StatusLevel { get; private set; } = StatusLevel.Info;

    // Do bên chạy cấp: có bật tự hồi phục không, ngưỡng đứng yên, mật khẩu đã lưu, cài đặt chung
    public bool AutoRecover { get; set; } = true;
    public TimeSpan IdleAlertAfter { get; set; } = TimeSpan.FromMinutes(15);
    public Func<string, (string User, string Password)?>? CredentialProvider { get; set; }
    // Mỗi acc chờ thêm một khoảng khác nhau trước khi tự đăng nhập, tránh nhiều acc gửi cùng lúc
    public TimeSpan LoginStagger { get; set; }
    public Func<AppSettings>? SettingsProvider { get; set; }

    // Tên/cấp/tiền/chế độ/màn hình thay đổi
    public event Action? InfoChanged;
    public event Action? StatusChanged;
    // (mã loại, nội dung) – đưa vào trung tâm cảnh báo
    public event Action<string, string>? Problem;
    // Bạn tự đăng nhập thành công → hỏi có lưu mật khẩu không. Bên chạy tự chuyển sang luồng phù hợp.
    public event Action<string, string>? ManualLoginSucceeded;
    // Thao tác thật của người chơi (chỉ khi đang bật bắt thao tác để đồng bộ)
    public event Action<JsonElement>? InputCaptured;
    // Thông báo Đồ phổ: (nguồn "system"/"pickup", nội dung)
    public event Action<string, string>? LootFound;
    // Có dòng mới trong nhật ký hoạt động
    public event Action<ActivityEntry>? ActivityAdded;
    // 🐴 Mã Trường: kết quả một bước (xem HorseCoordinator)
    public event Action<JsonElement>? HorseResult;
    public event Action<JsonElement>? ChoSellResult; // 🏪 acc chính: Đồ phổ đã bày / đang giữ
    public event Action<JsonElement>? ChoSeen; // 🏪 Chợ: Đồ phổ đang bày (chỉ thống kê giá)
    public event Action<string, long, string>? KnbTransferred; // 💱 chuyển KNB từ dashboard xong: (gửi cho, số đã gửi, kết quả)

    // Gửi một bước 🐴 Mã Trường vào trang (bên gọi giữ khoá của acc như mọi lệnh khác)
    public void PostRaw(object message) => Post(message);

    public string ScreenLabel => Screen switch
    {
        "login" => "Màn đăng nhập",
        "charselect" => "Màn chọn nhân vật",
        "game" => "Trong game",
        _ => "Đang tải",
    };

    // Dòng thông tin ngắn: "Lv 36 · 2,9 vạn · 608 KNB · Dã Tẩu 83/84 · PB 2/2 · Tháp tầng 1067 · 🗼 Leo Tháp"
    public string InfoLine
    {
        get
        {
            if (Screen != "game") return ScreenLabel;
            var parts = new List<string>();
            if (Stats.Level is { } lv) parts.Add($"Lv {lv}");
            if (Stats.Gold is { } gold) parts.Add(MoneyParser.Format(gold));
            if (Stats.Knb is { } knb) parts.Add($"{knb} KNB");
            if (!string.IsNullOrEmpty(DaTauToday)) parts.Add($"Dã Tẩu {DaTauToday}");
            if (!string.IsNullOrEmpty(PhoBan)) parts.Add($"PB {PhoBan}");
            if (TowerFloor is { } floor) parts.Add($"Tháp tầng {floor}");
            if (!string.IsNullOrEmpty(ModeText)) parts.Add(ModeText);
            return string.Join(" · ", parts);
        }
    }

    // Lần cuối acc có tiến triển (tiền, cấp, tầng tháp đổi)
    public DateTime LastActivityAt => Stats.LastProgressAt;

    // Đèn sức khoẻ: Bad (đỏ) = cần bạn xem ngay, Warn (vàng) = đáng để ý, Good (xanh) = đang chạy bình thường
    public (Health Level, string Reason) HealthAt(DateTime now)
    {
        if (_loginBlocked) return (Health.Bad, "Tự đăng nhập thất bại – kiểm tra mật khẩu");
        if (Screen == "login" && Account.AutoLogin && CredentialProvider?.Invoke(Account.Id) is null)
            return (Health.Bad, "Bị đăng xuất, chưa lưu mật khẩu game (🔑)");
        if (_pageLoaded && _lastStatusAt != default && now - _lastStatusAt > HealthNoStatus) return (Health.Bad, "Trang game không phản hồi");
        if (Away) return (Health.Warn, "📱 Tài khoản đang mở ở nơi khác");
        if (Screen != "game")
            return StatusLevel == StatusLevel.Error ? (Health.Bad, StatusText)
                : now - _screenSince > HealthOutOfGame
                ? (Health.Bad, $"Không vào được game ({ScreenLabel})")
                : (Health.Warn, $"Đang vào lại game ({ScreenLabel})");
        if (Maintenance) return (Health.Warn, "🛠 Máy chủ game đang bảo trì – app tạm đứng yên");
        if (Stats.IdleFor(now) > HealthIdle) return (Health.Warn, $"Đứng yên {Stats.IdleFor(now).TotalMinutes:0} phút");
        if (BagNearlyFull) return (Health.Warn, $"Hòm đồ gần đầy {BagUsed}/{BagMax}");
        return (Health.Good, "Đang chạy");
    }

    // Ghi một dòng vào nhật ký hoạt động (bên chạy cũng dùng, ví dụ khi xác định được đồ phổ là của acc này)
    public void Note(DateTime now, string text, StatusLevel level = StatusLevel.Info)
    {
        if (Activity.Add(now, text, level)) ActivityAdded?.Invoke(Activity.Items[0]);
    }

    // ---------- Lệnh gửi vào trang ----------

    // Lệnh thực hiện trong trang: "mode" (arg = farm/dg/quest/tower), "enter", "login", "kite"
    public void RunCommand(string name, object? arg = null)
    {
        if (name == "mode" && arg is string m && ModeRules.IsTowerLike(m)) { _towerCmdAt = _lastNow == default ? DateTime.Now : _lastNow; _towerEnteredSinceCmd = false; }
        Post(new { t = "cmd", name, arg });
    }
    // Lúc vừa bấm Leo Tháp / Thiên Bảo Khố, game lướt qua Luyện Công một khoảnh khắc (28/11: đổi giữa 2 chế độ "tower") →
    // trong TowerFlickerGrace sau lệnh, tháp → Luyện Công không phải chết, Luyện Công → tháp không phải "không do luật"
    private DateTime _towerCmdAt;
    private bool _towerEnteredSinceCmd; // đã thật sự ở trong tháp kể từ lệnh → ra là chết thật
    private static readonly TimeSpan TowerFlickerGrace = TimeSpan.FromSeconds(30);

    // Bạn bấm nút cho acc này: 🔁 Auto = bắt đầu vòng tự động: nhận quà, mua lệnh bài → Nhiệm Vụ → Phó Bản → Đi thuyền →
    // Boss tuần → Sát Thủ → Leo Tháp → (chết nhanh) Luyện Công → lại Tháp.
    // Chế độ của game (Nhiệm Vụ / Leo Tháp / Phó Bản / Luyện Công) = bạn tự chọn → tắt vòng tự động để app không đổi đi mất;
    // Nhiệm Vụ vẫn nhận quà + mua lệnh bài trước như khi vòng chạy.
    public void RequestMode(string code, DateTime now)
    {
        _userModeAt = now;
        ResumeAway();
        Account.StayInTower = ModeRules.IsTowerLike(code);
        if (ModeRules.IsTowerLike(code)) { _fastDeaths.Clear(); _modeBlockedUntil.Remove(code); }
        _modeBlockedUntil.Remove(code);
        if (code == ModeRules.Auto)
        {
            if (!Account.AutoMode)
            {
                SetAutoMode(true, now);
                Note(now, "🔁 Bắt đầu vòng tự động: Nhiệm Vụ → Phó Bản → Đi thuyền → Boss tuần → Sát Thủ → Leo Tháp → Luyện Công");
            }
            // Đang trên thuyền / đang đánh Boss tuần / đang bảo trì: không đổi chế độ (sẽ kéo nhân vật ra giữa chừng);
            // vòng đã bật sẽ tự đi tiếp khi xong
            if (EventRunning(now) || _eventCheck is not null || Maintenance)
            {
                var why = Maintenance ? "máy chủ game đang bảo trì" : $"đang {ModeRules.Label(_eventCheck?.Mode ?? _eventPhase ?? ModeRules.Boat)}";
                Note(now, $"🔁 Auto: {why} – chờ xong rồi vòng tự chạy tiếp");
                return;
            }
            StartQuest(now, byYou: true);
            return;
        }
        if (Account.AutoMode)
        {
            SetAutoMode(false, now);
            Note(now, $"🔁 Dừng vòng tự động (bạn chọn {ModeRules.Label(code)})");
        }
        if (code == ModeRules.Quest) StartQuest(now, byYou: true);
        else RunCommand("mode", code);
    }

    public QuestCounts QuestCounts => new(DaTau, LdtHave, LdtUsed, LdtBuy, DaTauMaxPerDay);

    // ---------- Vòng tự động: từng bước đang ở đâu (hiện trên khung / trang web) ----------

    // State: "done" xong hôm nay · "current" đang chạy · "todo" chưa tới · "rest" tạm nghỉ (Detail = tới mấy giờ) · "off" tắt trong cài đặt
    public sealed record ChainStep(string Mode, string Label, string State, string Detail);

    public IReadOnlyList<ChainStep> AutoChain(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke() ?? new AppSettings();
        var quest = _ldtTriedDay == now.Date ? QuestCounts with { LdtBuy = "" } : QuestCounts;
        string State(string mode, bool enabled, bool done) =>
            !enabled ? "off" : ModeCode == mode ? "current" : IsModeBlocked(mode, now) ? "rest" : done ? "done" : "todo";
        string Until(string mode) => _modeBlockedUntil.TryGetValue(mode, out var t) && t > now ? $"nghỉ tới {t:HH:mm}" : "";

        bool questDone = ModeRules.TryFraction(DaTau, out _, out _) && ModeRules.QuestLeft(quest) is null;
        var questState = State(ModeRules.Quest, cfg.AutoModeQuest, questDone);
        var questDetail = _ldtBuyingSince is not null ? "đang mua lệnh bài"
            : questState == "rest" ? Until(ModeRules.Quest) : DaTauToday;

        bool dgDone = ModeRules.TryFraction(PhoBan, out var dgLeft, out _) && dgLeft == 0;
        var dgState = State(ModeRules.Dungeon, cfg.AutoModeDungeon, dgDone);
        var dgDetail = dgState == "rest" ? Until(ModeRules.Dungeon) : PhoBan.Length > 0 ? $"còn {PhoBan}" : "";

        ChainStep EventStep(string mode, bool enabled, string counts, int left)
        {
            var state = !enabled ? "off"
                : _eventPhase == mode || _eventCheck?.Mode == mode ? "current"
                : IsModeBlocked(mode, now) ? "rest"
                : counts.Length > 0 && left == 0 ? "done" : "todo";
            var detail = state == "rest" ? Until(mode)
                : state == "current" && EventRunning(now) ? (mode == ModeRules.Boat ? "đang trên thuyền" : "đang đánh")
                : counts.Length > 0 ? $"còn {counts.Replace(" claim", "")}" : "";
            return new ChainStep(mode, ModeRules.Label(mode), state, detail);
        }
        var boatStep = EventStep(ModeRules.Boat, cfg.AutoModeBoat, Boat, BoatLeft);
        var weekStep = EventStep(ModeRules.WeekBoss, cfg.AutoModeWeekBoss, WeekBoss, WeekBossLeft);

        var stState = !cfg.AutoModeAssassin ? "off"
            : _assassinPhase || AssassinActive ? "current"
            : IsModeBlocked(ModeRules.Assassin, now) ? "rest"
            : Assassin.Length > 0 && AssassinTokens == 0 ? "done" : "todo";
        var stDetail = stState == "rest" ? Until(ModeRules.Assassin)
            : AssassinActive ? $"đang đánh · còn {AssassinTokens} lệnh bài"
            : Assassin.Length > 0 ? $"còn {AssassinTokens} lệnh bài" : "";

        var towerState = State(ModeRules.Tower, cfg.AutoModeFallback == ModeRules.Tower, false);
        var thapState = State(ModeRules.Thap, cfg.AutoModeFallback == ModeRules.Tower, false);
        var thapDetail = thapState == "rest" ? Until(ModeRules.Thap) : thapState == "current" && TowerFloor is { } tf ? $"tầng {tf}" : "";
        var towerDetail = towerState == "rest" ? Until(ModeRules.Tower)
            : towerState == "current" ? string.Join(" · ", new[]
                {
                    TowerFloor is { } f ? $"tầng {f}" : "",
                    _fastDeaths.Count > 0 ? $"chết {_fastDeaths.Count}/{cfg.TowerFastDeathCount} ở {(_deathFloor is null or -1 ? "Thiên Bảo Khố" : $"tầng {_deathFloor}")}" : "",
                }.Where(x => x.Length > 0))
            : "";

        var farmState = ModeCode == ModeRules.Farm && stState != "current" && boatStep.State != "current"
                        && weekStep.State != "current" ? "current" : "todo";
        return new[]
        {
            new ChainStep(ModeRules.Quest, "Nhiệm Vụ", questState, questDetail),
            new ChainStep(ModeRules.Dungeon, "Phó Bản", dgState, dgDetail),
            boatStep,
            weekStep,
            new ChainStep(ModeRules.Assassin, "Sát Thủ", stState, stDetail),
            new ChainStep(ModeRules.Tower, "Thiên Bảo Khố", towerState, TbkLeft >= 0 ? string.Join(" · ", new[] { towerDetail, $"còn {TbkLeft} phút", TbkChest.Length > 0 ? $"{TbkChest} rương" : "" }.Where(x => x.Length > 0)) : towerDetail),
            new ChainStep(ModeRules.Thap, "Leo Tháp", thapState, thapDetail),
            new ChainStep(ModeRules.Farm, "Luyện Công", farmState, ""),
        };
    }

    // Một dòng ngắn: "🔁 ✓ Nhiệm Vụ → ▶ Phó Bản (còn 2/4) → · Leo Tháp → · Luyện Công"
    public string AutoChainText(DateTime now) => Maintenance ? "🛠 Máy chủ game đang bảo trì – app tạm đứng yên"
        : "🔁 " + string.Join(" → ", AutoChain(now).Select(s =>
        $"{ChainIcon(s.State)} {s.Label}{(s.Detail.Length > 0 && s.State is "current" or "rest" ? $" ({s.Detail})" : "")}"));

    public static string ChainIcon(string state) => state switch
    {
        "done" => "✓", "current" => "▶", "rest" => "💤", "off" => "✕", _ => "·",
    };

    // Lần cuối vòng tự động xét chế độ (mỗi 30 giây) – để biết vòng vẫn đang chạy
    public DateTime LastAutoCheckAt => _lastAutoModeCheck;

    public void Replay(JsonElement ev) => Post(new { t = "replay", ev });

    // Bật/tắt việc gửi thao tác thật của trang này về app (đồng bộ thao tác)
    public void SetCapture(bool on)
    {
        _capture = on;
        Post(new { t = "capture", on });
    }

    private void Post(object message) => _page.Post(JsonSerializer.Serialize(message));

    // Bạn tự bấm tải lại → cho bộ giám sát thử tải lại từ đầu
    public void ManualReload()
    {
        ResumeAway();
        _reloadLimiter.Reset();
        _page.Reload();
    }

    // Gọi sau khi đổi mật khẩu đã lưu: cho phép tự đăng nhập thử lại từ đầu
    public void ResetLoginState()
    {
        _loginFails = 0;
        _loginBlocked = false;
        _loginSentAt = null;
        _loginNotBefore = default;
        _loginLimiter.Reset();
    }

    public void SetKite(bool on, DateTime now)
    {
        Account.Kite = on;
        _lastKiteAt = now; // bật xong chờ một chu kỳ rồi mới kéo lần đầu
        Log.Write($"[{Account.Id}] kite {(on ? "on" : "off")}");
    }

    public void SetAutoMode(bool on, DateTime now)
    {
        Account.AutoMode = on;
        _lastAutoModeCheck = now; // bật xong chờ một nhịp rồi mới xét
        if (!on) { _assassinPhase = false; _eventPhase = null; }
        Log.Write($"[{Account.Id}] auto mode {(on ? "on" : "off")}");
        InfoChanged?.Invoke();
    }

    // ---------- Sự kiện trình duyệt ----------

    public void OnNavigationStarting(string uri, DateTime now)
    {
        _lastNow = now;
        Log.Write($"[{Account.Id}] navigate {uri}");
        _pageLoaded = false;
        SetScreen("loading", now);
        SetStatus("Đang tải", StatusLevel.Warn);
    }

    public void OnNavigationCompleted(bool success, string error, DateTime now)
    {
        _lastNow = now;
        if (success)
        {
            _pageLoaded = true;
            _navFailedAt = null;
            _lastStatusAt = now;
            SetStatus("Đã tải", StatusLevel.Ok);
        }
        else
        {
            _navFailedAt = now;
            SetStatus($"Lỗi tải ({error})", StatusLevel.Error);
        }
    }

    public void OnProcessFailed(string kind, DateTime now)
    {
        _lastNow = now;
        Log.Write($"[{Account.Id}] process failed: {kind}");
        _crashedAt = now;
        _pageLoaded = false;
        SetStatus("Bị crash", StatusLevel.Error);
        Raise("crash", "Trang game bị crash");
    }

    public void OnInitFailed(string error)
    {
        Log.Write($"[{Account.Id}] init failed: {error}");
        SetStatus("Không khởi tạo được", StatusLevel.Error);
        Raise("init", "Không khởi tạo được trình duyệt");
    }

    // ---------- Tin nhắn từ trang ----------

    public void OnPageMessage(string json, DateTime now)
    {
        _lastNow = now;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            var kind = m.GetProperty("t").GetString() ?? "";
            if (kind.EndsWith("Result") && kind != "cmdResult") TrackBusy(Str(m, "r") == "busy", now);
            switch (kind)
            {
                case "hello":
                    // Trang vừa tải (hoặc tải lại) → gửi lại trạng thái bắt thao tác
                    Post(new { t = "capture", on = _capture });
                    break;
                case "status":
                    ApplyStatus(m, now);
                    break;
                case "input":
                    if (_capture) InputCaptured?.Invoke(m.GetProperty("ev").Clone());
                    break;
                case "replayMiss":
                    var what = m.GetProperty("what").GetString();
                    Log.Write($"[{Account.Id}] replay miss: {what} ({m.GetProperty("path").GetString()}) {m.GetProperty("reason").GetString()}");
                    SetStatus($"⚠ Không làm theo được: {Shorten(what, 24)}", StatusLevel.Notice);
                    break;
                case "cmdResult":
                    OnCommandResult(m);
                    break;
                case "problem":
                    Raise(Str(m, "key"), Str(m, "msg"));
                    break;
                case "teacherResult":
                    OnTeacherResult(m, now);
                    break;
                case "knbResult":
                    OnKnbResult(m, now);
                    break;
                case "buffResult":
                    OnBuffResult(m, now);
                    break;
                case "guildResult":
                    OnGuildResult(m, now);
                    break;
                case "bossHkResult":
                    OnBossHkResult(m, now);
                    break;
                case "knbSendResult":
                    OnKnbSendResult(m, now);
                    break;
                case "guildKnbResult":
                    OnGuildKnbResult(m, now);
                    break;
                case "guildLogResult":
                    OnGuildLogResult(m, now);
                    break;
                case "jewelResult":
                    OnJewelResult(m, now);
                    break;
                case "landResult":
                    OnLandResult(m, now);
                    break;
                case "auctionResult":
                    OnAuctionResult(m, now);
                    break;
                case "lockInnateResult":
                    OnLockInnateResult(m, now);
                    break;
                case "sellJunkResult":
                    OnSellJunkResult(m, now);
                    break;
                case "hoanResult":
                    OnHoanResult(m, now);
                    break;
                case "gsResult":
                    OnGsResult(m, now);
                    break;
                case "htResult":
                    if (Str(m, "op") != "xem" && Str(m, "op") != "play" || !Str(m, "r").StartsWith("ok"))
                        Log.Write($"[{Account.Id}] ht {Str(m, "op")}: {Str(m, "r")}{(Str(m, "op") == "done" ? $" thang={Raw(m, "thang")} dot={Raw(m, "dot")} giay={Raw(m, "giay")} lenh={Raw(m, "lenh")} err={Str(m, "err")}" : "")}");
                    if (Str(m, "op") == "done")
                        Note(now, m.TryGetProperty("thang", out var tv) && tv.ValueKind == JsonValueKind.True
                            ? $"🛡 Hoàn Trận: thủ thành thành công ({Raw(m, "giay")} giây)" : $"🛡 Hoàn Trận: trận vỡ ở đợt {Raw(m, "dot")}", StatusLevel.Ok);
                    HtResult?.Invoke(m.Clone());
                    break;
                case "pdResult":
                    OnPdResult(m, now);
                    break;
                case "tbkTokenResult":
                    OnTbkTokenResult(m, now);
                    break;
                case "buildSpent":
                {
                    var parts = new[] { Str(m, "attr"), Str(m, "sk") }.Where(x => x.Length > 0);
                    var text = Str(m, "sk").StartsWith("📕") ? Str(m, "sk") : $"🔄 Cộng điểm theo lối đánh cũ (cấp {Raw(m, "lv")}): {string.Join(" · ", parts)}";
                    Log.Write($"[{Account.Id}] {text}");
                    Note(now, text, StatusLevel.Ok);
                    GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "reborn", "", Account.CharName ?? "", text) });
                    break;
                }
                case "rebornResult":
                    OnRebornResult(m, now);
                    break;
                case "horseStoreResult":
                    OnHorseStoreResult(m, now);
                    break;
                case "choSellResult":
                {
                    var listed = m.TryGetProperty("listed", out var lv) && lv.ValueKind == JsonValueKind.Array ? lv.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>();
                    var moved = m.TryGetProperty("moved", out var mvv) && mvv.ValueKind == JsonValueKind.Array ? mvv.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new List<string>();
                    Log.Write($"[{Account.Id}] cho sell: {Str(m, "r")} back={Raw(m, "back")} card={Str(m, "card")} listed=[{string.Join(", ", listed)}]{(moved.Count > 0 ? $" moved=[{string.Join(", ", moved)}]" : "")}{(Str(m, "moveErr").Length > 0 ? " moveErr=" + Str(m, "moveErr") : "")}");
                    if (moved.Count > 0) Note(now, $"🏪 Có người rao rẻ hơn → gỡ để bày lại: {string.Join(", ", moved)}", StatusLevel.Ok);
                    if (listed.Count > 0)
                    {
                        var text = $"🏪 Bày bán Đồ phổ: {string.Join(", ", listed.Select(x => { var i = x.LastIndexOf(' '); return i > 0 && long.TryParse(x[(i + 1)..], out var p) ? $"{x[..i]} {p:N0} KNB" : x; }))}";
                        Note(now, text, StatusLevel.Ok);
                        GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "auction", "", Account.CharName ?? "", text) });
                    }
                    ChoSellResult?.Invoke(m.Clone());
                    break;
                }
                case "choSeen":
                    ChoSeen?.Invoke(m.Clone());
                    break;
                case "horseResult":
                    Log.Write($"[{Account.Id}] horse {Str(m, "op")}: {Str(m, "r")} stored={Str(m, "stored")} sent={Str(m, "sent")} failed={Str(m, "failed")} opened={Raw(m, "opened")} junk={Raw(m, "junkSold")} bagFull={Raw(m, "bagFull")} card={Str(m, "card")}");
                    HorseResult?.Invoke(m.Clone());
                    break;
                case "unreadable":
                    OnUnreadable(Str(m, "what"), Str(m, "sample"), now);
                    break;
                case "gameLog":
                    OnGameLog(m, now);
                    break;
                case "kiteFloor":
                    // Số liệu né liên tục từng tầng (để so và chỉnh): thời gian, máu mất, số lần nhích, máu thấp nhất
                    Log.Write($"[{Account.Id}] kite floor {Raw(m, "floor")}: {Raw(m, "secs")}s lost={Raw(m, "lost")} steps={Raw(m, "steps")} min={Raw(m, "minPct")}% {(Raw(m, "melee") == "1" ? "melee" : "ranged")} ngựa={Raw(m, "mounted")} đi={Raw(m, "movePct")}% trước={Raw(m, "pre")} xa={Raw(m, "far")} tầmquái={Raw(m, "mReach")} đòn={Raw(m, "atkPs")}/s ({Raw(m, "atkPct")}%) nguy={Raw(m, "danger")}s chiêu=[{Str(m, "sk")}] trúng={Raw(m, "hits")} hàng={Raw(m, "line")} kiểu={Str(m, "style")} góc={Raw(m, "esc")}");
                    break;
                case "kiteTune":
                {
                    var best = Str(m, "best");
                    var label = best switch { "line" => "xếp hàng", "strafe" => "đi ngang", "orbit45" => "vòng sát (45% tầm)", "orbit60" => "vòng vừa (60% tầm)", "orbit75" => "vòng rộng (75% tầm)", _ => best };
                    var tuneText = $"🧪 Kéo quái trong tháp: chọn kiểu {label} – {Str(m, "desc")}";
                    Log.Write($"[{Account.Id}] {tuneText}");
                    Note(now, tuneText, StatusLevel.Ok);
                    GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "tower", "", Account.CharName ?? "", tuneText) });
                    break;
                }
                case "gameToast":
                    OnGameToast(Str(m, "text"), now);
                    break;
                case "sysNote":
                    OnSysNote(Str(m, "text"), m.TryGetProperty("boss", out var bossFlag) && bossFlag.ValueKind == JsonValueKind.True, now);
                    break;
                case "eventReward":
                    OnEventReward(Str(m, "kind"), Str(m, "text"), now);
                    break;
                case "towerReward":
                    OnTowerReward(m.TryGetProperty("floor", out var fl) && fl.TryGetInt32(out var floorNo) ? floorNo : 0, Str(m, "reward"), now);
                    break;
                case "tabLock":
                    Log.Write($"[{Account.Id}] game save conflict → Tải bản mới");
                    Note(now, "🔄 Game báo nhân vật đã được lưu ở nơi khác → tự bấm \"Tải bản mới\"");
                    break;
                case "gifts":
                    foreach (var g in Str(m, "claimed").Split('|', StringSplitOptions.RemoveEmptyEntries))
                        Note(now, $"🎁 Nhận quà: {g}", StatusLevel.Ok);
                    break;
                case "ldtResult":
                    OnLdtResult(m, now);
                    break;
                case "loot":
                    LootFound?.Invoke(m.GetProperty("src").GetString() ?? "", m.GetProperty("text").GetString() ?? "");
                    break;
                case "manualLogin":
                    _manualLogin = (m.GetProperty("user").GetString() ?? "", m.GetProperty("pass").GetString() ?? "", now);
                    Log.Write($"[{Account.Id}] manual login by {_manualLogin.Value.User}");
                    break;
                case "log":
                    Log.Write($"[{Account.Id}] {m.GetProperty("msg").GetString()}");
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write($"[{Account.Id}] bad page message: {ex.Message}");
        }
    }

    private void ApplyStatus(JsonElement s, DateTime now)
    {
        _lastStatusAt = now;
        var screen = Str(s, "screen") is { Length: > 0 } sc ? sc : "loading";
        bool changed = false;

        var loginMsg = Str(s, "loginMsg");
        if (loginMsg != _loginMsg && loginMsg.Length > 0)
            Log.Write($"[{Account.Id}] login message: {loginMsg}");
        _loginMsg = loginMsg;

        var name = Str(s, "name");
        if (!string.IsNullOrWhiteSpace(name) && name != Account.CharName)
        {
            Log.Write($"[{Account.Id}] character name: {name}");
            Account.CharName = name;
            changed = true;
        }

        changed |= SetScreen(screen, now);
        changed |= ApplyAway(s.TryGetProperty("away", out var away) && away.ValueKind == JsonValueKind.Number && away.GetInt32() == 1, now);
        bool offline = s.TryGetProperty("offline", out var off) && off.ValueKind == JsonValueKind.Number && off.GetInt32() == 1;
        if (!offline) _offlineSince = null; else _offlineSince ??= now;

        // Vài giây đầu sau khi vào game, ô cấp/tiền còn hiện giá trị tạm ("1", "0") trước khi
        // game tải xong dữ liệu → bỏ qua, nếu không sẽ lấy nhầm làm mốc "cấp đầu phiên"
        if (screen == "game" && now - _screenSince >= StatsSettle)
        {
            int? level = int.TryParse(Str(s, "lv"), out var lv) ? lv : null;
            var before = (Stats.Level, Stats.Gold, Stats.Knb, KnbLocked);
            var (knb, knbLocked) = MoneyParser.ParseKnb(Str(s, "knb"));
            Stats.Update(now, MoneyParser.Parse(Str(s, "gold")), knb, level);
            if (knbLocked is { } kl) KnbLocked = kl;
            if (before.Level is { } oldLv && Stats.Level is { } newLv && newLv > oldLv)
                Note(now, $"⬆ Lên cấp {newLv}", StatusLevel.Ok);
            var mode = Str(s, "modeText");
            var daTau = Str(s, "dt");
            var phoBan = Str(s, "pb");
            var tokens = (Have: Str(s, "ldtHave"), Used: Str(s, "ldtUsed"), Buy: Str(s, "ldtBuy"), Max: Str(s, "dtMax"));
            changed |= before != (Stats.Level, Stats.Gold, Stats.Knb, KnbLocked) || mode != ModeText
                       || daTau != DaTau || phoBan != PhoBan || tokens != (LdtHave, LdtUsed, LdtBuy, DaTauMaxPerDay);
            (LdtHave, LdtUsed, LdtBuy, DaTauMaxPerDay) = tokens;
            ModeText = mode;

            var floorMatch = TowerFloorPattern.Match(Str(s, "zone"));
            int? floor = floorMatch.Success ? int.Parse(floorMatch.Groups[1].Value) : null;
            var previousFloor = TowerFloor;
            if (floor is { } lf && lf != Account.LastTowerFloor) Account.LastTowerFloor = lf; // lưu (SessionManager ghi mỗi 50 tầng)
            if (Tower.Update(now, floor))
            {
                changed = true;
                if (floor is { } f)
                {
                    if (previousFloor is null) Note(now, $"🗼 Vào Thông Thiên Tháp, tầng {f}");
                    else if (f > previousFloor)
                    {
                        Stats.MarkProgress(now);
                        if (f / TowerLogEvery > previousFloor.Value / TowerLogEvery) Note(now, $"🗼 Lên tầng {f}");
                    }
                    _lastTowerFloor = f;
                    _towerEnteredSinceCmd = true;
                }
            }

            changed |= ApplyBag(Str(s, "bag"), now);
            if (s.TryGetProperty("dp", out var dpEl) && dpEl.ValueKind == JsonValueKind.String)
            {
                // Trang chỉ gửi "dp" sau lần quét đầu; lần đầu chỉ ghi nhận, không báo là món mới
                var held = (dpEl.GetString() ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (!held.SequenceEqual(DoPhoHeld))
                {
                    if (_doPhoRead)
                        foreach (var item in held.Except(DoPhoHeld)) Note(now, $"📕 Đang giữ Đồ phổ: {item}", StatusLevel.Ok);
                    DoPhoHeld = held;
                    changed = true;
                }
                _doPhoRead = true;
            }
            ApplyBossHk(Str(s, "hk"), now);
            var assassin = Str(s, "st");
            if (assassin.Length > 0 && assassin != Assassin) { Assassin = assassin; changed = true; }
            changed |= ApplyEvents(Str(s, "boat"), Str(s, "wb"), now);
            changed |= ApplyMaintenance(s.TryGetProperty("bt", out var bt) && bt.ValueKind == JsonValueKind.Number && bt.GetInt32() == 1, now);
            var exp = Str(s, "xp");
            var tracker = Str(s, "trk");
            // % kinh nghiệm tăng cũng là đang chạy (Luyện Công / nghỉ tháp tiền gần như không đổi – đêm 11/11 mọi acc nghỉ
            // tháp bị coi là "đứng yên", tự tải lại ~2 lần mỗi giờ)
            if (exp.Length > 0 && Exp.Length > 0 && exp != Exp) Stats.MarkProgress(now);
            changed |= exp != Exp || tracker != Tracker;
            (Exp, Tracker) = (exp, tracker);
            ApplyHunt(Str(s, "hunt"), now);
            ApplyGoldBoss(Str(s, "gbw"), now);
            InTower = s.TryGetProperty("inTower", out var it) && it.ValueKind == JsonValueKind.Number ? it.GetInt32() : -1;
            if (InTower == 1) _towerEnteredSinceCmd = true;
            // 🏛 Thiên Bảo Khố: phút còn lại hôm nay (-1 = chưa đọc được), rương đã nhận / tối đa
            TbkLeft = s.TryGetProperty("tbkLeft", out var tl) && tl.ValueKind == JsonValueKind.Number ? tl.GetInt32() : -1;
            HoanTran = Str(s, "ht").Length > 0 ? Str(s, "ht") : HoanTran;
            TbkChest = s.TryGetProperty("tbkChest", out var tc) && tc.ValueKind == JsonValueKind.String ? tc.GetString() ?? "" : TbkChest;
            int I(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
            TbkBoss = I("tbkGb") == 1;
            (TbkTok, TbkTokUsed, TbkTokMax, TbkTokLate) = (I("tbkTok"), I("tbkTokUsed"), I("tbkTokMax"), I("tbkTokLate") == 1);
            Reborn = s.TryGetProperty("cs", out var cs) && cs.ValueKind == JsonValueKind.Number ? cs.GetInt32() : -1;
            HorsesToStore = s.TryGetProperty("hst", out var hst) && hst.ValueKind == JsonValueKind.Number ? hst.GetInt32() : 0;
            InnateUnlocked = s.TryGetProperty("innate", out var inn) && inn.ValueKind == JsonValueKind.Number ? inn.GetInt32() : 0;
            JewelEmpty = s.TryGetProperty("jewelEmpty", out var je) && je.ValueKind == JsonValueKind.Number ? je.GetInt32() : 0;
            Land = LandState.Parse(Str(s, "ld"));
            if (Land is { In: true } land)
            {
                // Trong lãnh địa nút chế độ vẫn sáng Luyện Công: ghi rõ nhân vật đang ở đâu, làm gì
                var lt = land.Text;
                changed |= ModeText != lt;
                ModeText = lt;
            }

            var modeCode = Str(s, "mode");
            if (ModeRules.IsTowerLike(modeCode) && !ModeRules.IsTowerLike(ModeCode))
            {
                _towerEnteredAt = now;
                // Vừa vào tháp: vòng chạy (ví dụ hình vuông) bắt đầu lại từ bước đầu,
                // và chờ một chu kỳ rồi mới kéo lần đầu
                _kiteStep = 0;
                _kiteTries = 0;
                _lastKiteAt = now;
            }
            if (modeCode != ModeCode && ModeCode != "" && modeCode != "")
                OnModeChanged(ModeCode, modeCode, now);
            ModeCode = modeCode;
            DaTau = daTau;
            PhoBan = phoBan;

            var sect = SectNames.FromCode(Str(s, "sect"));
            if (!string.IsNullOrWhiteSpace(sect) && sect != Account.Sect)
            {
                Account.Sect = sect;
                changed = true;
            }
            if (s.TryGetProperty("mainEqt", out var me) && me.ValueKind == JsonValueKind.Number && me.GetInt32() is var eqt && eqt != Account.MainEqt)
            {
                Account.MainEqt = eqt;
                changed = true;
            }
        }
        if (changed) InfoChanged?.Invoke();
    }

    // Hòm đồ "18/120" (đọc định kỳ bằng cách mở/đóng bảng Hòm đồ). Trả về true nếu đổi.
    private bool ApplyBag(string bag, DateTime now)
    {
        var m = BagPattern.Match(bag);
        if (!m.Success) return false;
        int used = int.Parse(m.Groups[1].Value), max = int.Parse(m.Groups[2].Value);
        if (used == BagUsed && max == BagMax) return false;
        bool wasFull = BagNearlyFull;
        (BagUsed, BagMax) = (used, max);
        // Đã bật tự bán đồ thừa: không cảnh báo ở đây (bán xong là có chỗ); chỉ cảnh báo khi không còn gì để bán
        // (OnSellJunkResult). Trước đây báo 65 lần/ngày dù hành trang tự được dọn.
        if (BagNearlyFull && !wasFull && SettingsProvider?.Invoke() is not { AutoSellJunk: true }) Raise("bag", $"Hòm đồ gần đầy: {used}/{max}");
        return true;
    }

    // Boss Hoàng Kim: ghi lại mọi lần dòng trạng thái đổi (để biết game hiện gì khi boss ra), báo khi boss xuất hiện
    private void ApplyBossHk(string hk, DateTime now)
    {
        // Chỉ ghi log (để biết game hiện gì), không báo: game tự đưa nhân vật đi đánh, trang web có đếm ngược
        if (hk.Length == 0 || hk == BossHk) return;
        BossHk = hk;
        Log.Write($"[{Account.Id}] boss HK: {hk}");
    }

    // Máy chủ game bảo trì (trang game tự hỏi máy chủ, agent nghe câu trả lời). Game vẫn chạy trên trang nhưng không
    // lưu / đồng bộ được → app đứng yên: không đổi chế độ, không mua, không đi thuyền / Boss tuần, không kéo quái.
    public bool Maintenance { get; private set; }
    // 30/11: máy chủ game ngừng (~13:00–18:00 giờ VN, lúc cập nhật) – cả 8 acc "Chưa kết nối máy chủ" cùng lúc, app tải lại liên
    // tục và báo "Đứng yên" 136 lần. SessionManager bật cờ này khi MỌI acc đang trong game cùng mất kết nối quá 3 phút →
    // như bảo trì: không làm gì trong game, không tải lại vì mất kết nối, không báo đứng yên; có kết nối lại thì chạy tiếp.
    public bool GameDown { get; set; }
    public DateTime? OfflineSince => _offlineSince;

    private bool ApplyMaintenance(bool on, DateTime now)
    {
        if (on == Maintenance) return false;
        Maintenance = on;
        if (on)
        {
            Raise("maintenance", "Máy chủ game đang bảo trì – app tạm đứng yên");
            SetStatus("🛠 Máy chủ game đang bảo trì", StatusLevel.Warn);
        }
        else
        {
            Note(now, "🛠 Hết bảo trì: app chạy lại bình thường", StatusLevel.Ok);
            Stats.ResetActivity(now); // thời gian đứng yên trong lúc bảo trì không tính
            // Lượt thuyền / Boss tuần dở dang trước bảo trì: không chấm là hỏng, xét lại từ đầu
            (_eventCheck, _eventDone, _eventBusyUntil) = (null, false, now);
        }
        return true;
    }

    // Đang trong đợt Boss Hoàng Kim (theo lịch giờ Việt Nam, hoặc đang đánh Boss Hoàng Kim do Sát Thủ gọi ra).
    // Trong lúc này game tự đổi chế độ để đưa nhân vật đi / về: không tính là chết, không khoá gì (OnModeChanged).
    private bool _bossTime;
    public bool BossHkTime(DateTime now) => BossHkSchedule(now) || WaveBossTracked;
    // Góc nhiệm vụ đang theo dấu Boss Hoàng Kim của đợt. Boss Hoàng Kim gọi ra từ Lệnh Bài là một truy sát (HuntName):
    // tool tự lo như Sát Thủ, không "đứng yên chờ game" – 08/11 16:23 acc1 đứng yên 15 phút với nhật ký "tới Phong
    // Lăng độ" trong khi boss chưa hề xuất hiện.
    private bool WaveBossTracked => HuntName.Length == 0 && Tracker.Contains("Hoàng Kim");

    // App có nên đứng yên vì Boss Hoàng Kim không:
    //  - đang đánh: góc nhiệm vụ có "Hoàng Kim", hoặc kênh Hệ thống vừa báo boss xuất hiện / đưa tới mà chưa báo hạ xong
    //    (tối đa BossFightMax, phòng khi không thấy dòng báo xong);
    //  - cả đợt theo lịch, trừ khi game đã báo hạ / xong boss trong đợt này. Game chỉ kéo nhân vật đang Leo Tháp đi đánh
    //    (xem SuperviseBossPrep) và tự đổi chế độ trong lúc đó; vòng tự động chen vào (ra lệnh Leo Tháp mỗi 1–2 phút)
    //    từng kéo nhân vật khỏi boss suốt đợt 22:00 ngày 07/11.
    private static readonly TimeSpan BossGrace = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan BossFightMax = TimeSpan.FromMinutes(15);
    private bool _inBossWindow;
    private DateTime _bossWindowSince;
    private DateTime? _bossEngagedAt, _bossDoneAt;

    private bool BossHandsOff(DateTime now)
    {
        bool window = BossHkSchedule(now);
        if (window && !_inBossWindow) _bossWindowSince = now;
        _inBossWindow = window;
        if (WaveBossTracked) return true;
        bool engaged = _bossEngagedAt is { } e && now - e < BossFightMax && !(_bossDoneAt is { } d && d >= e);
        if (engaged) return true;
        if (!window) return false;
        bool doneThisWave = _bossDoneAt is { } done && done >= _bossWindowSince;
        return !doneThisWave;
    }

    // ---------- 👑 Theo dõi từng đợt Boss Hoàng Kim: chắc chắn được đánh, không được thì cảnh báo ----------
    // Trong đợt (acc bật vòng 🔁, đang trong game), chưa thấy game đưa đi đánh:
    //  - bị đẩy ra khỏi tháp (chết) trong 10 phút đầu → vào lại tháp, tối đa 2 lần;
    //  - dự phòng: bảng Nhiệm vụ › Boss › thẻ Boss Hoàng Kim có nút "Đến ngay" khi boss còn sống → bấm (tối đa 2 lần,
    //    cách nhau 2 phút), từ phút thứ 2 của đợt; đợt trước không hạ được thì bấm ngay khi đợt bắt đầu.
    // Gần hết đợt đọc lại thẻ ("Đã hạ Boss đợt này"). Hết đợt mà không thấy hạ boss → cảnh báo (không chỉ ghi nhật ký).
    private static readonly TimeSpan BossTowerRetryWithin = TimeSpan.FromMinutes(11);
    private const int BossTowerRetries = 2, BossGoTries = 2;
    private bool _waveOn, _waveTracked, _waveCardDone, _waveCardChecked, _waveGoEarly, _bossAskPending;
    private DateTime _waveStart, _waveTowerAt, _waveGoAt, _bossAskAt;
    private int _waveTowerRetries, _waveGoTries;
    private string _waveInfo = "";
    private bool _waveSeenDead, _waveInDungeon, _waveFarmed;

    private bool BossDoneThisWave => _waveCardDone || (_bossDoneAt is { } d && d >= _waveStart);

    // Trạng thái boss của riêng acc từ game ("2026-11-08#1|1|0"): đã hạ = chắc chắn xong đợt (không phụ thuộc dòng
    // kênh Hệ thống có thể bị lỡ, ví dụ lúc tải lại trang)
    private string _goldBossKey = "";
    private void ApplyGoldBoss(string gbw, DateTime now)
    {
        var p = gbw.Split('|');
        if (p.Length < 2 || p[0].Length == 0) return;
        bool killed = p[1] == "1";
        if (killed && _goldBossKey != p[0])
        {
            _goldBossKey = p[0];
            if (!(_bossDoneAt is { } d && d >= now - TimeSpan.FromMinutes(40))) _bossDoneAt = now;
        }
    }

    private void SuperviseBossWave(DateTime now)
    {
        bool window = BossHkSchedule(now);
        if (window && !_waveOn)
        {
            _waveOn = true;
            _waveStart = now;
            _waveTracked = _waveCardDone = _waveCardChecked = _bossAskPending = _waveSeenDead = _waveInDungeon = _waveFarmed = false;
            _waveTowerRetries = _waveGoTries = 0;
            _waveTowerAt = _waveGoAt = DateTime.MinValue;
            _waveInfo = "";
        }
        if (!window)
        {
            if (_waveOn) { _waveOn = false; EndBossWave(now); }
            return;
        }
        if (!Account.AutoMode || Screen != "game" || Away) return;
        _waveTracked = true;
        if (_bossAskPending && now - _bossAskAt > TimeSpan.FromMinutes(2)) _bossAskPending = false;
        if (BossDoneThisWave) return;
        if (ModeCode == ModeRules.Dungeon) { _waveInDungeon = true; return; } // không bỏ dở Phó Bản
        // "tới <bản đồ>" mà sau 1 phút boss vẫn chưa "ở ngay gần" → không tính là đang đánh (08/11 22:00 một nhân vật:
        // game báo "tới Phong Lăng độ" nhưng không vào được bản đồ, app đứng chờ 15 phút mới bấm "Đến ngay")
        bool engaged = WaveBossTracked || (_bossEngagedAt is { } e && e >= _waveStart && now - e < BossFightMax
            && (now - e < BossNearWait || (_bossNearAt is { } nr && nr >= e)));
        bool wentNoBoss = _bossEngagedAt is { } e2 && e2 >= _waveStart && now - e2 >= BossNearWait && !(_bossNearAt is { } nr2 && nr2 >= e2);
        var since = now - _waveStart;

        // Không vào lại tháp trong đợt: ngày 08/11 12:00 bước "vào lại tháp" (đã bỏ) đưa acc ngược khỏi boss.
        // Đang Leo Tháp mà chưa hạ boss → đổi sang Luyện Công (mỗi đợt một lần): đợt 15:30 cùng ngày acc3 ở chế độ
        // Leo Tháp bị chính game giật qua lại giữa bãi boss và tháp ~15 giây một lần suốt 30 phút, boss vẫn 100% máu;
        // acc4 đang Luyện Công được đưa tới bãi boss, đứng yên và hạ trong 1,5 phút. Hạ xong vòng 🔁 tự về tháp.
        if (ModeCode == ModeRules.Tower && !_waveFarmed && !_bossAskPending)
        {
            _waveFarmed = true;
            _pendingAutoMode = ModeRules.Farm;
            _lastAutoModeCmd = now;
            Log.Write($"[{Account.Id}] boss HK wave: tower -> farm (chưa hạ boss)");
            Note(now, "👑 Boss Hoàng Kim: chuyển Luyện Công để game giữ nhân vật ở bãi boss (hạ xong tự về tháp)");
            RunCommand("mode", ModeRules.Farm);
            return;
        }
        if (_bossAskPending) return;
        // Dự phòng: "Đến ngay"
        var goAfter = _waveGoEarly || wentNoBoss ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(3);
        if (!engaged && since >= goAfter && _waveGoTries < BossGoTries && now - _waveGoAt > TimeSpan.FromMinutes(2))
        {
            _waveGoTries++;
            _waveGoAt = now;
            AskBossCard(now, go: true);
            return;
        }
        // Gần hết đợt: đọc thẻ xem đã hạ chưa (dòng kênh Hệ thống có thể bị lỡ)
        if (!_waveCardChecked && since >= TimeSpan.FromMinutes(30))
        {
            _waveCardChecked = true;
            AskBossCard(now, go: false);
        }
    }

    private void AskBossCard(DateTime now, bool go)
    {
        _bossAskPending = true;
        _bossAskAt = now;
        Post(new { t = "bossHk", arg = new { go } });
    }

    private void OnBossHkResult(JsonElement m, DateTime now)
    {
        _bossAskPending = false;
        bool Flag(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        var r = Str(m, "r");
        var info = Str(m, "info");
        Log.Write($"[{Account.Id}] boss HK card: {r} done={Flag("done")} alive={Flag("alive")} went={Flag("went")} {info}");
        if (r == "busy") { _waveGoAt = DateTime.MinValue; if (_waveGoTries > 0) _waveGoTries--; return; }
        if (info.Length > 0) _waveInfo = info;
        if (Flag("done")) { _waveCardDone = true; return; }
        if (Flag("went")) Note(now, $"👑 Boss Hoàng Kim: chưa được đưa đi đánh – bấm \"Đến ngay\" ({info})", StatusLevel.Warn);
    }

    private void EndBossWave(DateTime now)
    {
        if (!_waveTracked) return;
        var vn = _waveStart.ToUniversalTime().AddHours(7).AddMinutes(1);
        var wave = $"{vn:HH}:{(vn.Minute >= 15 && vn.Minute < 45 ? "30" : "00")}";
        if (BossDoneThisWave)
        {
            _waveGoEarly = false;
            Note(now, $"👑 Đã hạ Boss Hoàng Kim đợt {wave}", StatusLevel.Ok);
            return;
        }
        var why = new List<string>();
        if (_waveInDungeon) why.Add("đang trong Phó Bản");
        if (_waveSeenDead) why.Add($"bị đẩy ra khỏi tháp, đã vào lại {_waveTowerRetries} lần");
        if (_waveGoTries > 0) why.Add($"đã bấm \"Đến ngay\" {_waveGoTries} lần");
        if (_waveInfo.Length > 0) why.Add("thẻ boss: " + _waveInfo);
        if (why.Count == 0) why.Add("không thấy game đưa đi đánh");
        var plan = _waveGoEarly
            ? "hai đợt liền không hạ được – hãy ▶ Chơi acc này lúc boss ra để xem tận mắt"
            : "đợt sau bấm \"Đến ngay\" ngay khi boss ra, không chờ game kéo đi";
        _waveGoEarly = true;
        Raise("boss-hk", $"Không hạ được Boss Hoàng Kim đợt {wave} ({string.Join("; ", why)}). Dự phòng: {plan}");
    }

    // Ngay trước đợt, acc bật vòng 🔁 đang Leo Tháp / Nhiệm Vụ → Luyện Công, mỗi đợt một lần (trong đợt: SuperviseBossWave).
    // Từ bản game có "Trợ Thủ tự đi" (08/11) game đưa cả acc đang Luyện Công tới bãi boss và để yên đánh tới khi hạ;
    // acc đang Leo Tháp thì bị giật qua lại giữa bãi boss và tháp, không hạ được (đợt 15:30 ngày 08/11). Trước đó
    // (07/11) chỉ acc đang Leo Tháp mới được kéo đi – nếu game đổi lại thì dự phòng "Đến ngay" vẫn đưa tới.
    // Không kéo ra khỏi Phó Bản (mất lượt), không chen khi đang Sát Thủ / đi thuyền / Boss tuần / mua lệnh bài.
    private static readonly TimeSpan BossPrepAhead = TimeSpan.FromMinutes(2);
    private DateTime _bossPrepAt = DateTime.MinValue;

    private void SuperviseBossPrep(DateTime now)
    {
        if (!Account.AutoMode || Screen != "game" || ModeCode is "" or ModeRules.Farm or ModeRules.Dungeon) return;
        bool soon = !BossHkSchedule(now) && BossHkSchedule(now + BossPrepAhead);
        if (!soon) return;
        if (now - _bossPrepAt < TimeSpan.FromMinutes(40)) return; // mỗi đợt một lần
        // Không xét "nghỉ tháp" (chết nhanh): Boss chỉ kéo nhân vật đang ở tháp đi đánh, game kéo đi gần như ngay
        // (07/11 23:37–23:40 cả 3 acc bị nghỉ tháp 2 giờ – nếu trùng giờ boss thì lỡ cả đợt)
        if (_ldtBuyingSince is not null || EventRunning(now)) return;
        _bossPrepAt = now;
        _pendingAutoMode = ModeRules.Farm;
        _lastAutoModeCmd = now;
        Log.Write($"[{Account.Id}] boss HK prep: {ModeCode} -> farm");
        Note(now, "👑 Sắp tới Boss Hoàng Kim: chuyển Luyện Công để game đưa đi đánh (hạ xong tự về tháp)");
        RunCommand("mode", ModeRules.Farm);
    }

    // Dòng kênh Hệ thống về boss của chính acc (chép từ game):
    //   "👑 Boss Hoàng Kim Hà Linh Phiêu xuất hiện — tạm rời Tháp tầng 4288 đi săn Boss."  "🗺 Boss Hoàng Kim …: tới …"
    //   "🎁 Hạ Boss Hoàng Kim: 36.00M kinh nghiệm, …"  "Hạ Boss Hoàng Kim · Hà Linh Phiêu"  "🗼 Xong Boss Hoàng Kim — quay lại Tháp …"
    private static readonly System.Text.RegularExpressions.Regex BossEngagedPattern =
        new(@"Boss Hoàng Kim\b.*(xuất hiện|:\s*tới\b|ở ngay gần)");
    private static readonly System.Text.RegularExpressions.Regex BossDonePattern =
        new(@"(Hạ Boss Hoàng Kim|Xong Boss Hoàng Kim)");

    private void TrackBossLine(string text, DateTime now)
    {
        if (text.Contains("Chúc mừng")) return; // thông báo chung của server
        if (BossDonePattern.IsMatch(text)) _bossDoneAt = now;
        else if (BossEngagedPattern.IsMatch(text) && HuntName.Length == 0) // Lệnh Bài: là truy sát
        {
            _bossEngagedAt = now;
            if (text.Contains("ở ngay gần")) _bossNearAt = now;
        }
    }

    private static readonly TimeSpan BossNearWait = TimeSpan.FromMinutes(1);
    private DateTime? _bossNearAt;
    private DateTime _levelGateAlertAt;

    // Game báo "Cần đạt cấp N để vào <bản đồ>" lúc đi boss Hoàng Kim / truy sát: boss ở bản đồ nhân vật chưa vào được
    // (game chọn bản đồ tới cấp nhân vật + 5 nhưng cổng đòi đủ cấp) – không bấm thêm được gì, báo ngay để bạn biết
    // 📜 Nhật ký game (agent.js móc vào hàm log của game): ghi file theo ngày, kèm tầng / bản đồ; đồ hiếm của chính
    // nhân vật → ghi hoạt động, riêng bộ Vô Danh (nhẫn Vô Danh có kỹ năng vốn có cực hiếm) → cảnh báo
    private string? _daTauTask;
    private DateTime _daTauTaskAt;
    public Action<string, IReadOnlyList<GameLog.Entry>>? GameLogSink { get; set; } = (id, list) => GameLog.Append(id, list);

    // Dòng "Hạ Boss / Hạ Sát Thủ" chờ dòng phần thưởng "🎁 …" ngay sau (có thể tới ở lượt gửi sau, tối đa 5 giây)
    private GameLog.Entry? _pendingKill;
    private DateTime _pendingKillAt; // lúc app nhận dòng hạ boss (giờ máy, không phải giờ trong dòng)

    private void OnGameLog(JsonElement m, DateTime now)
    {
        if (!m.TryGetProperty("lines", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        var list = new List<GameLog.Entry>();
        void Add(GameLog.Entry e)
        {
            list.Add(e);
            if (e.Kind != "rare") return;
            var where = e.Place.Length > 0 ? $" ({e.Place})" : "";
            if (e.Text.Contains("Vô Danh", StringComparison.OrdinalIgnoreCase))
                Raise("rare-item", $"💎 Đồ hiếm Vô Danh: {e.Text}{where} – có kỹ năng vốn có thì app tự khoá, kiểm tra lại");
            else
                Note(now, $"💎 {e.Text}{where}", StatusLevel.Ok);
        }
        if (_pendingKill is { } old && now - _pendingKillAt > TimeSpan.FromSeconds(5)) { Add(old); _pendingKill = null; }
        foreach (var l in arr.EnumerateArray())
        {
            var text = Str(l, "text");
            var at = l.TryGetProperty("at", out var a) && a.TryGetInt64(out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToLocalTime() : now;
            var place = Str(l, "place");
            // Dã Tẩu: nhớ nhiệm vụ đang làm, ghép vào dòng phần thưởng
            if (GameLog.DaTauTask(text) is { } task) { _daTauTask = task; _daTauTaskAt = now; }
            if (GameLog.AboutOthers(text, Account.CharName)) continue;
            // Phần thưởng của lần hạ boss / sát thủ vừa rồi → một dòng "👑 Hạ Boss … → 6 Phúc Duyên, 1 Lam Thủy Tinh"
            if (_pendingKill is { } pk && GameLog.IsKillReward(text))
            {
                var merged = $"{pk.Text.TrimEnd('!')} → {text[2..].Trim()}";
                Add(pk with { Kind = GameLog.KindOf(merged) ?? pk.Kind, Text = merged });
                _pendingKill = null;
                continue;
            }
            var kind = GameLog.KindOf(text);
            if (kind is null) continue;
            if (_pendingKill is { } prev) { Add(prev); _pendingKill = null; }
            if (text.StartsWith("🎁 Dã Tẩu #"))
            {
                text = GameLog.WithDaTauTask(text, now - _daTauTaskAt < TimeSpan.FromMinutes(15) ? _daTauTask : null);
                _daTauTask = null;
            }
            var entry = new GameLog.Entry(at, kind, place, Account.CharName ?? "", text);
            if (GameLog.IsKill(text)) { _pendingKill = entry; _pendingKillAt = now; continue; }
            Add(entry);
        }
        if (list.Count > 0) GameLogSink?.Invoke(Account.Id, list);
    }

    // 30/11: acc mới nhận truy sát ở bản đồ cấp 101 ("Cần đạt cấp 101 để vào Trường Bạch sơn Nam") – app bấm "Đến chỗ" mỗi
    // phút cả ngày, nhân vật không lên cấp. Nhớ cấp cần: chưa đủ thì không bấm, không kéo về Luyện Công vì truy sát (giữ
    // truy sát – không bao giờ bỏ), vòng 🔁 chạy bình thường; đủ cấp thì đi tiếp.
    private int _huntLevelGate;
    private bool HuntBusy => AssassinActive && !HuntGated; // truy sát chờ đủ cấp: vòng 🔁 / tháp chạy bình thường
    private bool HuntGated => _huntLevelGate > 0 && HuntName.Length > 0 && (Stats.Level ?? 0) < _huntLevelGate;
    private static readonly System.Text.RegularExpressions.Regex LevelGatePattern = new(@"Cần đạt cấp (\d+)");

    private void OnGameToast(string text, DateTime now)
    {
        Log.Write($"[{Account.Id}] game toast: {text}");
        if (!BossHkSchedule(now) && HuntName.Length > 0 && LevelGatePattern.Match(text) is { Success: true } lg && int.TryParse(lg.Groups[1].Value, out var need)
            && (Stats.Level ?? 0) < need)
        {
            if (_huntLevelGate != need)
            {
                _huntLevelGate = need;
                _assassinPhase = false;
                Note(now, $"🗡 {HuntName}: boss ở bản đồ cần cấp {need} – giữ truy sát, cày tới cấp {need} rồi mới đi", StatusLevel.Warn);
            }
            return;
        }
        bool boss = BossHkSchedule(now) || HuntName.Length > 0;
        if (!boss || now - _levelGateAlertAt < TimeSpan.FromMinutes(20)) return;
        _levelGateAlertAt = now;
        var what = HuntName.Length > 0 && !BossHkSchedule(now) ? HuntName : "Boss Hoàng Kim đợt này";
        _waveGoTries = BossGoTries; // bấm "Đến ngay" thêm cũng không vào được
        Raise("boss-level", $"{what}: game báo \"{text}\" – nhân vật chưa đủ cấp vào bản đồ có boss, lượt này không đánh được");
    }
    // Lịch đợt boss (test thay bằng hàm khác để không phụ thuộc múi giờ máy chạy test)
    public Func<DateTime, bool> BossHkSchedule { get; set; } = now => GameData.BossHkSchedule.IsActive(now.ToUniversalTime());

    // Trả về true nếu màn hình đổi
    private bool SetScreen(string screen, DateTime now)
    {
        if (screen == Screen) return false;
        var previous = Screen;
        Screen = screen;
        _screenSince = now;
        Log.Write($"[{Account.Id}] screen {previous} -> {screen}");

        if (previous == "game" && screen == "login")
        {
            // Bị đẩy ra (mất phiên, đăng nhập nơi khác…): chờ một lúc rồi mới tự đăng nhập lại,
            // tránh giành phiên qua lại nếu acc đang được dùng ở chỗ khác
            _loginNotBefore = now + KickedLoginDelay;
            Raise("kicked", "Bị đẩy ra màn đăng nhập");
        }

        if (screen is "charselect" or "game")
        {
            if (_loginSentAt is not null)
            {
                Log.Write($"[{Account.Id}] auto login ok");
                Note(now, "🔑 Tự đăng nhập thành công", StatusLevel.Ok);
            }
            _loginSentAt = null;
            _loginFails = 0;
            if (_manualLogin is { } ml && now - ml.At < ManualLoginWindow && !string.IsNullOrEmpty(ml.Pass))
                ManualLoginSucceeded?.Invoke(ml.User, ml.Pass);
            _manualLogin = null;
        }

        if (screen == "game")
        {
            Stats.ResetActivity(now);
            Note(now, "▶ Vào game");
            // Trang vừa tải lại thì quên cài đặt (mặc định giữ thẻ Hệ thống) → gửi lại
            if (!_keepSystemChat) Post(new { t = "keepSys", on = false });
        }
        InfoChanged?.Invoke();
        return true;
    }

    private void OnCommandResult(JsonElement m)
    {
        var name = Str(m, "name");
        var result = Str(m, "result");

        if (name == "kite")
        {
            OnKiteResult(result);
            return;
        }
        if (name == "assassin")
        {
            OnAssassinResult(result, _lastNow == default ? DateTime.Now : _lastNow);
            return;
        }
        if (name is "boat" or "weekBoss" or "weekClaim")
        {
            OnEventResult(name, result, _lastNow == default ? DateTime.Now : _lastNow);
            return;
        }
        if (name == "assassinGo")
        {
            Log.Write($"[{Account.Id}] assassin go: {result}");
            if (result.StartsWith("ok")) Note(_lastNow == default ? DateTime.Now : _lastNow, $"🗡 Đi đến {(HuntName.Length > 0 ? HuntName : "Boss Sát Thủ")}");
            if (result == "need-farm") { _lastGoAt = default; RunCommand("mode", ModeRules.Farm); }
            return;
        }

        Log.Write($"[{Account.Id}] cmd {name} {(m.TryGetProperty("arg", out var a) ? a.ToString() : "")}: {result}");
        switch (name, result)
        {
            case ("login", "ok"): SetStatus("Đang đăng nhập…", StatusLevel.Warn); break;
            case ("enter", "ok"): SetStatus("Đang vào game…", StatusLevel.Warn); break;
            case (_, var ok) when ok.StartsWith("ok"): SetStatus("Đã nhận lệnh", StatusLevel.Ok); break;
            case (_, "already"): SetStatus("Đã ở sẵn", StatusLevel.Ok); break;
            case (_, "not-in-game"): SetStatus("Chưa vào game", StatusLevel.Warn); break;
            case (_, "not-ready"): SetStatus("Chưa sẵn sàng", StatusLevel.Warn); break;
            default: SetStatus($"Lệnh lỗi ({result})", StatusLevel.Error); break;
        }
    }

    // ---------- Giám sát & tự hồi phục (gọi mỗi SuperviseInterval) ----------

    public void Tick(DateTime now)
    {
        _lastNow = now;
        // Bảo trì: chỉ giữ phần tự hồi phục (trang treo / bị đẩy ra), không làm gì trong game
        SuperviseDailySummary(now);
        if ((Maintenance || GameDown) && Screen == "game") { _stepWatch = null; SuperviseRecovery(now); return; }
        SuperviseAway(now); // cả trong đợt Boss Hoàng Kim
        if (Screen == "game" && !Away && Stats.IdleFor(now) > IdleAlertAfter)
            Raise("idle", $"Đứng yên hơn {IdleAlertAfter.TotalMinutes:0} phút (tiền, cấp và tầng tháp không đổi)");

        // Boss Hoàng Kim: game tự đưa nhân vật đi đánh rồi (thường) về lại tháp → app đứng yên, không chen vào.
        // Chỉ đứng yên khi acc thật sự đang bận với boss (xem BossHandsOff), không đứng yên cả khung giờ: acc không
        // dính boss (vừa chết ra Luyện Công, game không đưa đi…) hoặc đánh xong mà game không đưa về tháp thì
        // trước đây đứng ở Luyện Công tới hết đợt (~30 phút).
        bool inLand = SuperviseGuildLand(now); // trước Boss: trong lãnh địa mà sắp tới đợt boss thì ra trước
        bool handsOff = BossHandsOff(now);
        SuperviseBossPrep(now);
        SuperviseBossWave(now);
        if (handsOff != _bossTime)
        {
            _bossTime = handsOff;
            if (handsOff) _hoanBossPending = true; // đầu đợt: dùng Hoàn (nếu bật)
            Note(now, handsOff ? "👑 Boss Hoàng Kim: để game tự đi đánh, app tạm đứng yên"
                               : "👑 Xong Boss Hoàng Kim: app chạy lại bình thường");
            if (!handsOff)
            {
                _towerReturnAt = now; // game chưa đưa về tháp thì vòng tự đưa về
                _pendingAutoMode = null; // lệnh vào tháp trước đợt: game đã đổi chế độ trong đợt, không coi là "không cho vào"
            }
        }
        if (HtBusy)
        {
            _stepWatch = null;
            Stats.MarkProgress(now); // đang đánh Hoàn Trận: không tính là đứng yên
            SuperviseRecovery(now);
            return;
        }
        if (handsOff)
        {
            // 03/12: đấu giá Đồ phổ bang chỉ là lệnh gửi máy chủ (không mở bảng) → vẫn theo dõi lúc đánh boss. Trước đây acc chính
            // đánh Boss Hoàng Kim (Lệnh Bài) 15 phút đúng lúc cuối phiên, người khác trả 13 402 KNB mà app không trả lại.
            SuperviseAuction(now);
            SuperviseHoan(now, boss: true);
            _stepWatch = null; // game tự đưa đi đánh boss: thời gian này không tính là kẹt
            SuperviseRecovery(now);
            return;
        }
        if (inLand)
        {
            // Trong Lãnh địa bang game dừng luyện công: không đổi chế độ / vào tháp, không tính là đứng yên
            _stepWatch = null;
            Stats.MarkProgress(now);
            if (Land is { In: true } land && StatusText != land.Text) SetStatus(land.Text, StatusLevel.Ok);
            SuperviseAuction(now);
            SuperviseJewel(now);
            SuperviseBuffs(now);
            SuperviseRecovery(now);
            return;
        }

        SuperviseKite(now);
        if (_ldtBuyingSince is { } since && now - since > LdtBuyTimeout)
        {
            // Trang không trả lời (tải lại giữa chừng…): bỏ qua việc mua, vào Nhiệm Vụ luôn
            _ldtBuyingSince = null;
            Raise("ldt-error", "Mua lệnh bài không phản hồi, vào Nhiệm Vụ luôn");
            GoQuest(now);
        }
        SuperviseAutoMode(now);
        HintDungeonDone(now);
        SuperviseTowerReturn(now);
        SuperviseTowerPresence(now);
        SuperviseAssassin(now);
        SuperviseEvents(now);
        SuperviseTeacher(now);
        SuperviseKnbBuy(now);
        SuperviseBuffs(now);
        SuperviseGuild(now);
        SuperviseLockInnate(now);
        SuperviseJewel(now);
        SuperviseGuildLedger(now);
        SuperviseGuildKnb(now);
        SuperviseAuction(now);
        SuperviseReborn(now);
        SuperviseHorseStore(now);
        SuperviseHoan(now, boss: false);
        SuperviseGs(now);
        SupervisePd(now);
        SuperviseKnbCollectSoon(now);
        SuperviseTbkToken(now);
        SuperviseSellJunk(now);
        SuperviseKnbTransfer(now);
        SuperviseStuck(now);
        SuperviseRecovery(now);
    }

    // ---------- 🎁 Đấu giá Đồ phổ bí ẩn của bang ----------
    // Chỉ acc chính (nhận KNB của các acc khác) ra giá; bạn bật (mặc định tắt). Mỗi phút xem một lần, có phiên đang mở / sắp
    // mở thì 15 giây một lần (bị vượt giá thì trả lại ngay; 2 phút cuối game kéo dài thêm 2 phút). Luôn chừa đủ mức tối đa
    // KNB trên acc chính (góp KNB vào bang không đụng tới).
    private DateTime _auctionAt = DateTime.MinValue;
    private bool _auctionPending, _auctionLive;
    private readonly Dictionary<int, string> _auctionSeen = new();
    public bool IsKnbMain(AppSettings cfg) => cfg.KnbMainName.Length > 0 && Account.CharName == cfg.KnbMainName;
    private int AuctionReserve(AppSettings cfg) => cfg.AuctionOn && IsKnbMain(cfg) ? cfg.AuctionMaxKnb : 0;

    private void SuperviseAuction(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.AuctionOn || !IsKnbMain(cfg) || Screen != "game" || Away || Maintenance) return;
        if (_auctionPending && now - _auctionAt < TimeSpan.FromMinutes(1)) return;
        if (now - _auctionAt < (_auctionLive ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(60))) return;
        _auctionAt = now;
        _auctionPending = true;
        Post(new { t = "auction", arg = new { max = cfg.AuctionMaxKnb, schedule = true } });
    }

    private void OnAuctionResult(JsonElement m, DateTime now)
    {
        _auctionPending = false;
        var r = Str(m, "r");
        if (r != "ok") { Log.Write($"[{Account.Id}] auction: {r}"); _auctionLive = false; return; }
        var cfg = SettingsProvider?.Invoke() ?? new AppSettings();
        bool live = false;
        if (!m.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) { _auctionLive = false; return; }
        foreach (var it in items.EnumerateArray())
        {
            int I(string k) => it.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : 0;
            long L(string k) => it.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
            bool B(string k) => it.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            int id = I("id");
            var st = Str(it, "st");
            int dot = I("dot"), gia = I("gia"), buoc = I("buoc"), bid = I("bid");
            var what = $"Đồ phổ bí ẩn (Lò đợt {dot})";
            string At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm");
            if (st is "wait" or "scheduled" or "open" or "bid" or "leading" or "over-max" or "no-knb" or "not-allowed" or "bid-failed" or "closing") live = true;
            // Mỗi phiên: chỉ báo khi trạng thái đổi (ra giá thì luôn ghi)
            var key = st == "bid" ? $"bid{bid}" : st == "leading" ? $"leading{gia}" : st;
            if (_auctionSeen.TryGetValue(id, out var prev) && prev == key) continue;
            bool first = !_auctionSeen.ContainsKey(id);
            _auctionSeen[id] = key;
            string? text = null, alert = null;
            switch (st)
            {
                case "scheduled": text = $"🎁 Đấu giá {what}: đã hẹn mở lúc {At(L("mo"))} (30 phút)"; break;
                case "wait": text = $"🎁 Đấu giá {what}: mở lúc {At(L("mo"))}"; break;
                case "bid": text = gia > 0 ? $"🎁 Đấu giá {what}: bị vượt giá ({gia:N0} KNB) – trả {bid:N0} KNB" : $"🎁 Đấu giá {what}: ra giá sàn {bid:N0} KNB"; break;
                case "leading": text = $"🎁 Đấu giá {what}: đang giữ giá cao nhất {gia:N0} KNB"; break;
                case "over-max": alert = $"Đấu giá {what}: người khác trả {gia:N0} KNB, mức tiếp theo {buoc:N0} vượt mức tối đa {cfg.AuctionMaxKnb:N0} – đã dừng"; break;
                case "no-knb": alert = $"Đấu giá {what}: không đủ KNB để ra {buoc:N0} KNB"; break;
                case "not-allowed": alert = $"Đấu giá {what}: {Account.CharName} không góp Lò đợt này nên không được ra giá"; break;
                case "bid-failed": alert = $"Đấu giá {what}: ra giá không được ({Str(it, "err")})"; break;
                case "done":
                    if (first && !B("mine")) break; // phiên cũ đã xong từ trước khi theo dõi
                    text = B("mine") ? $"🎉 Thắng đấu giá {what}: {gia:N0} KNB – món gửi qua Hộp thư"
                         : gia > 0 ? $"🎁 Đấu giá {what}: người khác thắng với {gia:N0} KNB" : $"🎁 Đấu giá {what}: không ai ra giá";
                    break;
            }
            if (text is null && alert is null) continue;
            Log.Write($"[{Account.Id}] auction #{id}: {st} gia={gia} buoc={buoc} bid={bid} {Str(it, "err")}");
            if (alert is not null) Raise("auction", alert);
            else Note(now, text!, st is "done" && B("mine") ? StatusLevel.Ok : StatusLevel.Ok);
            GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, st == "done" && B("mine") ? "rare" : "auction", "", Account.CharName ?? "", text ?? "⚠ " + alert) });
        }
        _auctionLive = live;
    }

    // ---------- 🏯 Lãnh địa bang: Cơ Giáp + Lửa trại ----------
    // Ngày mở (thứ 4, thứ 7; giờ theo lịch của bang, hiện 14:00–23:00), ngoài đợt Boss Hoàng Kim: acc đang Leo Tháp /
    // Luyện Công (vòng 🔁) vào lãnh địa khi có Cơ Giáp đang ra (cùng đánh), Lửa trại đang cháy mà chưa nhận đủ trần
    // kinh nghiệm hôm nay, hoặc acc có quyền gọi (Bang chủ / Phó / Trưởng lão) mà bang chưa gọi đủ Cơ Giáp. Acc có quyền
    // gọi con kế tiếp ngay khi con trước xong. Hết việc (lửa đủ, không còn Cơ Giáp), hết giờ, hoặc 3 phút trước đợt Boss
    // Hoàng Kim → rời lãnh địa, vòng 🔁 đưa về tháp như thường.
    public record LandState(bool In, int CgPct, bool LuaOn, long Used, long Cap, int N, int CgMax, bool Right, bool Open)
    {
        public bool CgUp => CgPct >= 0;
        public bool LuaLeft => LuaOn && Cap > 0 && Used < Cap;
        public bool CanCall => Right && Open && N < CgMax;
        public bool Worth => Open && (CgUp || LuaLeft || CanCall);
        public string Text => CgUp ? $"🏯 Lãnh địa bang · ⚔️ Cơ Giáp {Math.Max(N, 1)}/{CgMax} còn {CgPct}% máu"
            : LuaLeft ? $"🏯 Lãnh địa bang · 🔥 Lửa trại {Used / 1_000_000:0}/{Cap / 1_000_000:0} triệu EXP"
            : CanCall ? $"🏯 Lãnh địa bang · gọi Cơ Giáp {N + 1}/{CgMax}"
            : "🏯 Lãnh địa bang";
        public static LandState? Parse(string raw)
        {
            var p = raw.Split('|');
            if (p.Length < 9) return null;
            int I(int i) => int.TryParse(p[i], out var v) ? v : 0;
            long Lg(int i) => long.TryParse(p[i], out var v) ? v : 0;
            return new LandState(I(0) == 1, int.TryParse(p[1], out var c) ? c : -1, I(2) == 1, Lg(3), Lg(4), I(5), I(6), I(7) == 1, I(8) == 1);
        }
    }
    public LandState? Land { get; private set; }
    private static readonly TimeSpan LandCmdGap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LandBossAhead = TimeSpan.FromMinutes(3);
    private DateTime _landCmdAt = DateTime.MinValue, _landCgAt = DateTime.MinValue;
    private bool _landWent;
    public bool GuildLandOn(AppSettings cfg) => Account.GuildLand ?? cfg.GuildLandOn;

    // true = acc đang ở (hoặc đang vào) lãnh địa: các phần đổi chế độ / tháp đứng yên
    private bool SuperviseGuildLand(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        var L = Land;
        if (cfg is null || Screen != "game" || Away || L is null) return false;
        bool on = GuildLandOn(cfg) && Account.AutoMode;
        bool bossSoon = BossHkSchedule(now) || BossHkSchedule(now + LandBossAhead) || HuntName.Length > 0;
        if (L.In)
        {
            _landWent = true;
            string why = !on ? "tắt tự động" : !L.Open ? "hết giờ mở" : bossSoon ? "sắp tới Boss Hoàng Kim" : !L.Worth ? "xong việc (Lửa trại đã đủ, không còn Cơ Giáp)" : "";
            if (why.Length > 0)
            {
                if (now - _landCmdAt >= LandCmdGap)
                {
                    _landCmdAt = now;
                    Log.Write($"[{Account.Id}] land: leave ({why})");
                    Note(now, $"🏯 Rời Lãnh địa bang: {why}");
                    Post(new { t = "land", arg = new { op = "ra" } });
                }
                return !on ? false : true;
            }
            if (L.CanCall && !L.CgUp && now - _landCgAt >= TimeSpan.FromSeconds(50))
            {
                _landCgAt = now;
                Log.Write($"[{Account.Id}] land: call Cơ Giáp {L.N + 1}/{L.CgMax}");
                Post(new { t = "land", arg = new { op = "cg" } });
            }
            return true;
        }
        if (_landWent)
        {
            // vừa rời: vòng 🔁 đưa về tháp ngay, thời gian trong lãnh địa không tính là đứng yên
            _landWent = false;
            _towerReturnAt = now;
            _pendingAutoMode = null;
            Stats.ResetActivity(now);
        }
        if (!on || bossSoon || !L.Worth) return false;
        if (ModeCode is not (ModeRules.Tower or ModeRules.Thap or ModeRules.Farm) || _ldtBuyingSince is not null || EventRunning(now) || HuntBusy) return false;
        if (now - _landCmdAt < LandCmdGap) return true; // đang vào: đừng để vòng 🔁 đưa lại vào tháp
        _landCmdAt = now;
        if (InTower == 1 || ModeRules.IsTowerLike(ModeCode))
        {
            // Game chỉ cho vào lãnh địa khi đã ra khỏi tháp
            Log.Write($"[{Account.Id}] land: tower -> farm to enter");
            _pendingAutoMode = ModeRules.Farm;
            _lastAutoModeCmd = now;
            RunCommand("mode", ModeRules.Farm);
            return true;
        }
        var what = L.CgUp ? $"cùng bang đánh Cơ Giáp (còn {L.CgPct}% máu)" : L.CanCall && !L.LuaLeft ? $"gọi Cơ Giáp {L.N + 1}/{L.CgMax}"
            : $"ngồi Lửa trại ({L.Used / 1_000_000:0}/{L.Cap / 1_000_000:0} triệu kinh nghiệm hôm nay)";
        Log.Write($"[{Account.Id}] land: enter ({what})");
        Note(now, $"🏯 Vào Lãnh địa bang: {what}");
        Post(new { t = "land", arg = new { op = "vao" } });
        return true;
    }

    private void OnLandResult(JsonElement m, DateTime now)
    {
        var r = Str(m, "r");
        var op = Str(m, "op");
        Log.Write($"[{Account.Id}] land: {op} {r}");
        if (r == "ok") return;
        if (op == "vao" && r == "in-tower") { _landCmdAt = now - TimeSpan.FromSeconds(20); return; } // game chưa ra khỏi tháp: 10 giây sau thử lại
        if (op == "cg" && r == "walking") { _landCgAt = now - TimeSpan.FromSeconds(30); return; }
        if (r.StartsWith("error") || r == "fail") Note(now, $"🏯 Lãnh địa bang: {(op == "vao" ? "không vào được" : op == "ra" ? "không rời được" : "không gọi được Cơ Giáp")} ({r})", StatusLevel.Warn);
    }

    // ---------- "Tài khoản đang ở nơi khác" ----------
    // Game đẩy ra với 2 nút "Chơi ở đây" / "Đăng xuất". Chờ AwayClickDelay (người dùng ở máy khác kịp chơi) rồi bấm
    // "Chơi ở đây". Vừa bấm mà trong AwayRepeatWindow lại bị đẩy ra → có người đang dùng thật: ngừng AwayPause và báo.

    private static readonly TimeSpan AwayClickDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AwayRetryGap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AwayRepeatWindow = TimeSpan.FromMinutes(10);
    private DateTime? _awaySince;
    private DateTime _lastPlayHereAt, _awayPausedUntil;

    public bool Away { get; private set; }

    private bool ApplyAway(bool away, DateTime now)
    {
        if (away == Away) return false;
        Away = away;
        if (!away)
        {
            _awaySince = null;
            Stats.ResetActivity(now); // thời gian nằm ở hộp "nơi khác" không tính là đứng yên
            Log.Write($"[{Account.Id}] away dialog gone");
            return true;
        }
        _awaySince = now;
        if (_lastPlayHereAt != default && now - _lastPlayHereAt < AwayRepeatWindow)
        {
            // Có người đang chơi thật ở máy khác (thường là bạn, bằng bản PC): thôi hẳn, không giành lại nữa
            _awayPausedUntil = DateTime.MaxValue;
            Raise("elsewhere", "Acc đang được chơi ở nơi khác (vừa bấm \"Chơi ở đây\" lại bị đẩy ra) – app ngừng tự vào lại. " +
                               "Muốn server chơi tiếp: bấm Tải lại acc này hoặc bấm một chế độ");
        }
        else
        {
            Note(now, $"📱 Tài khoản đang mở ở nơi khác – {AwayClickDelay.TotalMinutes:0} phút nữa app bấm \"Chơi ở đây\"", StatusLevel.Warn);
        }
        SetStatus("📱 Tài khoản đang mở ở nơi khác", StatusLevel.Warn);
        return true;
    }

    // Bạn bấm Tải lại / chọn chế độ cho acc này: cho app tự vào lại như bình thường (bấm "Chơi ở đây" ngay nếu đang bị đẩy ra)
    private void ResumeAway()
    {
        _awayPausedUntil = default;
        _lastPlayHereAt = default;
        if (Away) _awaySince = DateTime.MinValue;
    }

    private void SuperviseAway(DateTime now)
    {
        if (!Away || !AutoRecover || _awaySince is not { } since) return;
        if (now < _awayPausedUntil || now - since < AwayClickDelay || now - _lastPlayHereAt < AwayRetryGap) return;
        _lastPlayHereAt = now;
        Note(now, "📱 Bấm \"Chơi ở đây\" để vào lại", StatusLevel.Ok);
        RunCommand("playHere");
    }

    // ---------- Đứng yên quá lâu: tải lại trang ----------
    // Lưới an toàn cho mọi trường hợp kẹt (mất kết nối, hộp thoại lạ, trang đơ). Không tải lại trong lúc game tự lo
    // (Boss HK, bảo trì, đi thuyền / Boss tuần), khi đang có hộp "nơi khác", hoặc khi bạn đang xem Live acc đó.
    // Tối đa 2 lần / giờ; vẫn đứng yên thì chỉ báo.

    public static readonly TimeSpan StuckReloadAfter = TimeSpan.FromMinutes(10);
    private readonly AttemptLimiter _stuckReloadLimiter = new(2, TimeSpan.FromHours(1));
    private bool _stuckNoted;

    // Bản Server: đang có người xem Live acc này (khi đó để bạn tự chọn kênh chat)
    private bool _watched;
    public bool Watched
    {
        get => _watched;
        set { _watched = value; KeepSystemChat = !value; }
    }

    // Giữ thẻ chat ở "Hệ thống" để nghe dòng phần thưởng (tháp, Boss Hoàng Kim). Tắt khi bạn đang xem / dùng khung đó:
    // Server khi xem Live, Desktop ở khung lớn.
    private bool _keepSystemChat = true;
    public bool KeepSystemChat
    {
        get => _keepSystemChat;
        set
        {
            if (value == _keepSystemChat) return;
            _keepSystemChat = value;
            Post(new { t = "keepSys", on = value });
        }
    }

    // Dòng kênh Hệ thống có từ khoá phần thưởng mà trang chưa có mẫu riêng. Trong đợt Boss Hoàng Kim: thưởng boss
    // → ghi vào nhật ký. Mọi dòng đều ghi vào file log để học mẫu chính xác.
    private void OnSysNote(string text, bool bossTime, DateTime now)
    {
        Log.Write($"[{Account.Id}] sys: {text}");
        TrackBossLine(text, now);
        // Mẫu đã biết (chép từ game): ghi vào nhật ký bất kể giờ nào – Boss Hoàng Kim do Lệnh Bài Sát Thủ gọi ra
        // xuất hiện ngoài giờ Boss HK theo lịch
        //   "🎁 Hạ Boss Hoàng Kim: 36.00M kinh nghiệm, 1 Lam Thủy Tinh"   "👑 Boss Hoàng Kim rơi: Kim Phong Đồng Tước Xuân Thâm"
        //   "🎁 Hạ Sát Thủ cấp 90: 15,4 vạn lượng, …"                     "👑 May mắn! Lệnh Bài Sát Thủ gọi ra Boss Hoàng Kim …"
        if (KnownRewardPattern.IsMatch(text)) Note(now, text, StatusLevel.Ok);
        else if (bossTime && BossRewardPattern.IsMatch(text)) Note(now, $"👑 {text}", StatusLevel.Ok);
    }

    private static readonly System.Text.RegularExpressions.Regex KnownRewardPattern =
        new(@"^\W*(Hạ Boss Hoàng Kim\s*:|Boss Hoàng Kim rơi\s*:|Hạ Sát Thủ\b|May mắn!.*gọi ra Boss Hoàng Kim)");
    private static readonly System.Text.RegularExpressions.Regex BossRewardPattern =
        new(@"thưởng|Boss|Rương|Hoàng Kim", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Trong game mà mất kết nối máy chủ (H5.ws đóng – mọi lệnh "Chưa kết nối máy chủ", 23/11 sau khi khởi động lại máy
    // chủ): quá 2 phút thì tải lại ngay, không chờ đủ 10 phút đứng yên. Dùng chung giới hạn 2 lần tải lại / giờ.
    private DateTime? _offlineSince;
    public static readonly TimeSpan OfflineReloadAfter = TimeSpan.FromMinutes(2);

    private void SuperviseStuck(DateTime now)
    {
        if (!AutoRecover || Screen != "game" || Away || Maintenance || Watched) return;
        if (_offlineSince is { } since && now - since > OfflineReloadAfter && _stuckReloadLimiter.TryAcquire(now))
        {
            Note(now, $"🔄 Mất kết nối máy chủ game {(now - since).TotalMinutes:0} phút – tự tải lại game", StatusLevel.Warn);
            Log.Write($"[{Account.Id}] offline {(now - since).TotalMinutes:0} min → reload");
            _offlineSince = null;
            Stats.ResetActivity(now);
            _page.Reload();
            return;
        }
        if (EventRunning(now)) return;
        var idle = Stats.IdleFor(now);
        if (idle < StuckReloadAfter) { _stuckNoted = false; return; }
        if (_stuckReloadLimiter.TryAcquire(now))
        {
            Note(now, $"🔄 Đứng yên {idle.TotalMinutes:0} phút – tự tải lại game", StatusLevel.Warn);
            Log.Write($"[{Account.Id}] stuck {idle.TotalMinutes:0} min → reload");
            Stats.ResetActivity(now); // tính lại từ lúc tải lại
            _page.Reload();
        }
        else if (!_stuckNoted)
        {
            _stuckNoted = true;
            Raise("stuck", $"Đứng yên {idle.TotalMinutes:0} phút, đã tự tải lại 2 lần trong 1 giờ mà chưa chạy lại – hãy xem acc này");
        }
    }

    // Tự hồi phục: tải lại khi crash/treo, tự đăng nhập, tự vào game (chạy cả trong đợt Boss Hoàng Kim)
    private void SuperviseRecovery(DateTime now)
    {
        if (!AutoRecover) return;

        if (_crashedAt is { } crashed && now - crashed > CrashReloadDelay)
        {
            _crashedAt = null;
            TryReload(now, "sau khi crash");
            return;
        }
        if (_navFailedAt is { } failed && now - failed > NavFailRetryDelay)
        {
            _navFailedAt = null;
            TryReload(now, "sau lỗi tải trang");
            return;
        }
        if (_pageLoaded && now - _lastStatusAt > HeartbeatTimeout)
        {
            Raise("frozen", "Trang không phản hồi, đang tải lại");
            _lastStatusAt = now;
            TryReload(now, "trang treo");
            return;
        }

        if (now - _screenSince < ScreenSettle) return;

        if (Screen == "login") SuperviseLogin(now);
        // Màn chọn nhân vật: bấm "Vào game" cách nhau ≥ 20 giây (10/11: 3 lần trong 9 giây lúc máy chủ game chậm –
        // "Máy chủ không phản hồi" – rồi hết lượt, đứng yên 10 phút)
        else if (Screen == "charselect" && now - _lastEnterAt >= TimeSpan.FromSeconds(20) && _enterLimiter.TryAcquire(now))
        {
            _lastEnterAt = now;
            RunCommand("enter");
        }
    }

    private void SuperviseLogin(DateTime now)
    {
        if (_loginBlocked || !Account.AutoLogin || now < _loginNotBefore) return;
        if (now - _screenSince < ScreenSettle + LoginStagger) return;
        if (CredentialProvider?.Invoke(Account.Id) is not { } cred)
        {
            // Đứng ở màn đăng nhập mà chưa có mật khẩu: không tự vào được → báo để bạn nhập ở 🔑 (hoặc tự đăng nhập)
            if (now - _screenSince > NoPasswordAlertAfter)
                Raise("no-password", "Đang ở màn đăng nhập nhưng chưa lưu mật khẩu game – không tự đăng nhập được (nhập ở 🔑 Quản lý acc)");
            return;
        }

        if (_loginSentAt is { } sent)
        {
            if (now - sent < LoginTimeout) return; // đang chờ kết quả lần trước
            _loginSentAt = null;

            if (_loginMsg.Contains("bảo trì", StringComparison.OrdinalIgnoreCase))
            {
                // Game đang bảo trì (07/11: 7 giờ liền thử mỗi phút → 123 lần lỗi, 56 cảnh báo "quá nhiều lần"):
                // chờ yên 5 phút một lần, không tính vào giới hạn đăng nhập, chỉ ghi nhật ký một lần mỗi giờ
                _loginNotBefore = now + MaintenanceRetryDelay;
                _loginLimiter.Reset();
                SetStatus("Game đang bảo trì – 5 phút thử đăng nhập lại một lần", StatusLevel.Warn);
                if (now - _maintenanceNotedAt > TimeSpan.FromHours(1))
                {
                    _maintenanceNotedAt = now;
                    Log.Write($"[{Account.Id}] auto login: game maintenance, retry every 5 min");
                    Note(now, "🛠 Game đang bảo trì – tool chờ, 5 phút thử đăng nhập lại một lần");
                }
                return;
            }
            if (NetErrorPattern.IsMatch(_loginMsg))
            {
                // Máy chủ không phản hồi: không phải lỗi mật khẩu → chờ rồi thử lại, không tính thất bại
                Log.Write($"[{Account.Id}] auto login: network error ({_loginMsg}), retry later");
                _loginNotBefore = now + NetErrorRetryDelay;
                SetStatus("Máy chủ không phản hồi – thử lại sau 1 phút", StatusLevel.Warn);
                Raise("login-net", "Máy chủ đăng nhập không phản hồi, sẽ tự thử lại");
                return;
            }

            _loginFails++;
            Log.Write($"[{Account.Id}] auto login attempt failed ({_loginFails}): {_loginMsg}");
            if (_loginFails >= 2)
            {
                _loginBlocked = true;
                SetStatus("Tự đăng nhập thất bại", StatusLevel.Error);
                Raise("login-fail", "Tự đăng nhập thất bại 2 lần – kiểm tra mật khẩu trong Quản lý acc");
                return;
            }
        }

        if (!_loginLimiter.TryAcquire(now))
        {
            Raise("login-limit", "Đã tự đăng nhập quá nhiều lần trong 30 phút, tạm dừng");
            return;
        }

        // Thông báo cũ (ví dụ lỗi mạng lần trước) không được tính cho lần thử mới
        _loginMsg = "";
        _loginSentAt = now;
        RunCommand("login", new { user = cred.User, pass = cred.Password });
    }

    // Game ngừng: SessionManager bật/tắt cờ, ghi 1 dòng mỗi lần đổi; thỉnh thoảng tải lại 1 acc để thử xem game mở lại chưa
    public void SetGameDown(bool down, DateTime now)
    {
        if (GameDown == down) return;
        GameDown = down;
        _offlineSince = null;
        Stats.ResetActivity(now);
        Note(now, down ? "⛔ Máy chủ game đang ngừng (mọi acc mất kết nối) – app chờ, không tải lại liên tục, không báo đứng yên"
                       : "✅ Máy chủ game có kết nối lại – app chạy tiếp", down ? StatusLevel.Warn : StatusLevel.Ok);
    }

    public void ProbeReload(DateTime now) => TryReload(now, "thử xem máy chủ game mở lại chưa");

    private void TryReload(DateTime now, string reason)
    {
        if (_reloadLimiter.TryAcquire(now))
        {
            Log.Write($"[{Account.Id}] auto reload: {reason}");
            _page.Reload();
        }
        else
        {
            Raise("reload-limit", "Trang lỗi liên tục, đã ngừng tự tải lại – bấm ⟳ để thử tay");
        }
    }

    // ---------- Luật tự đổi chế độ (acc có bật 🔁) ----------

    private bool IsModeBlocked(string mode, DateTime now) =>
        (ModeRules.IsTowerLike(mode) && TowerHeldForReborn(SettingsProvider?.Invoke()))
        || (_modeBlockedUntil.TryGetValue(mode, out var until) && now < until);

    // Chế độ đổi mà không phải do luật yêu cầu:
    //  - Tháp → Luyện Công mà bạn không vừa bấm đổi: chết trong tháp (game đẩy ra Luyện Công) → xem OnTowerDeath
    //  - Bạn vừa bấm đổi chế độ: làm theo, không khoá gì
    //  - Còn lại (game tự đẩy ra khi hết lượt…): tạm không đưa acc vào lại chế độ cũ, tránh đổi qua đổi lại
    private void OnModeChanged(string from, string to, DateTime now)
    {
        if (now - _towerCmdAt < TowerFlickerGrace && !_towerEnteredSinceCmd && (ModeRules.IsTowerLike(from) || ModeRules.IsTowerLike(to))
            && to != _pendingAutoMode && (to == ModeRules.Farm || ModeRules.IsTowerLike(to)))
        {
            Log.Write($"[{Account.Id}] mode {from} -> {to} ngay sau lệnh vào tháp – bỏ qua");
            return;
        }
        if (to == _pendingAutoMode)
        {
            _pendingAutoMode = null;
            Note(now, $"🔁 {ModeRules.Label(from)} → {ModeRules.Label(to)}");
            return;
        }

        bool byYou = now - _userModeAt < UserModeWindow;
        if (BossHkTime(now))
        {
            // Game tự đổi chế độ để đưa nhân vật đi đánh / về sau Boss Hoàng Kim: không phải chết, không khoá gì
            Log.Write($"[{Account.Id}] mode {from} -> {to} trong đợt Boss Hoàng Kim");
            return;
        }
        if (EventRunning(now))
        {
            // Đang đi thuyền / đánh Boss tuần: game tự đưa nhân vật đi rồi về, không phải chết, không khoá gì
            Log.Write($"[{Account.Id}] mode {from} -> {to} khi đang {ModeRules.Label(_eventPhase ?? "")}");
            return;
        }
        if (from == ModeRules.Tower && to == ModeRules.Farm && !byYou && TbkLeft == 0)
        {
            // Hết 60 phút Thiên Bảo Khố hôm nay: game tự về Luyện Công – không phải chết
            Log.Write($"[{Account.Id}] tbk: hết phút hôm nay ({TbkChest} rương)");
            if (_tbkDoneNoted != VnDate(now)) { _tbkDoneNoted = VnDate(now); Note(now, $"🏛 Hết phút Thiên Bảo Khố hôm nay ({TbkChest} rương)", StatusLevel.Ok); }
            return;
        }
        if (ModeRules.IsTowerLike(from) && to == ModeRules.Farm && !byYou)
        {
            OnTowerDeath(now, from);
            return;
        }

        Note(now, $"Chế độ: {ModeRules.Label(from)} → {ModeRules.Label(to)}");
        if (byYou) return;
        _modeBlockedUntil[from] = now + ModeBlockDefault;
        Log.Write($"[{Account.Id}] mode {from} -> {to} (không do luật), tạm bỏ qua {ModeRules.Label(from)} {ModeBlockDefault.TotalMinutes:0} phút");
    }

    // Chết trong tháp: vào lại ngay (game cho vào lại đúng tầng vừa chết). Chết TowerFastDeathCount lần Ở CÙNG MỘT TẦNG
    // → đụng tường: nghỉ tháp TowerRestMinutes, Luyện Công, báo bạn. Chết ở các tầng khác nhau (vẫn đang lên) không tính;
    // qua được tầng đó thì đếm lại. (Trước 11/11: 3 lần chết nhanh trong 15 phút bất kể tầng – chết ở 13716, 13717, 13718
    // khi vẫn đang lên tầng đều cũng bị đẩy ra.)
    private int? _deathFloor;

    private int? _wallFloor;
    private int _wallRests;

    // Trang báo "đang bận" (một việc chưa xong / cửa sổ còn mở) liên tục: 10 phút → đóng các cửa sổ; 15 phút → tải lại.
    // Đêm 11/11 một acc báo bận 7 tiếng liền (mọi việc trong túi đồ / bang dừng) tới khi tình cờ được tải lại.
    private DateTime? _busySince;
    private bool _busyUnstuckSent;

    // Ghi một dòng vào 📜 Log của acc (dùng cho việc chạy chung nhiều acc, ví dụ 🐴 Mã Trường)
    public void WriteGameLog(string kind, string text) =>
        GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(_lastNow == default ? DateTime.Now : _lastNow, kind, "", Account.CharName ?? "", text) });

    private void TrackBusy(bool busy, DateTime now)
    {
        if (!busy) { _busySince = null; _busyUnstuckSent = false; return; }
        _busySince ??= now;
        var long_ = now - _busySince.Value;
        if (long_ >= TimeSpan.FromMinutes(15) && !BossHkSchedule(now))
        {
            Log.Write($"[{Account.Id}] busy {long_.TotalMinutes:0} min → reload");
            Note(now, $"🔄 Trang báo bận {long_.TotalMinutes:0} phút liền – tải lại game", StatusLevel.Warn);
            (_busySince, _busyUnstuckSent) = (null, false);
            Stats.ResetActivity(now);
            _page.Reload();
        }
        else if (long_ >= TimeSpan.FromMinutes(10) && !_busyUnstuckSent)
        {
            _busyUnstuckSent = true;
            Log.Write($"[{Account.Id}] busy {long_.TotalMinutes:0} min → close windows");
            Post(new { t = "unstuck" });
        }
    }

    private void OnTowerDeath(DateTime now, string mode = ModeRules.Thap)
    {
        var cfg = SettingsProvider?.Invoke() ?? new AppSettings();
        var lived = now - _towerEnteredAt;
        // Thiên Bảo Khố không có tầng: đếm chết theo "Thiên Bảo Khố" (khoá -1) – trước đây không có tầng thì không bao
        // giờ nghỉ, 25/11 một acc vào–chết–vào 122 lần
        int deathKey = _lastTowerFloor ?? -1;
        var floor = _lastTowerFloor?.ToString() ?? "Thiên Bảo Khố";
        Tower.OnFall(now);
        Log.Write($"[{Account.Id}] tower death at floor {floor} after {lived.TotalMinutes:0.0} min");

        if (deathKey != _deathFloor) { _fastDeaths.Clear(); _deathFloor = deathKey; }
        _fastDeaths.Add(now);
        _hoanTowerPending = true; // chết trong tháp / Thiên Bảo Khố: dùng Hoàn khi vào lại (tối đa mỗi 25 phút)
        if (_fastDeaths.Count >= cfg.TowerFastDeathCount)
        {
            _fastDeaths.Clear();
            // Nghỉ đúng mức bạn đặt (Luyện Công kiếm ít kinh nghiệm – không kéo dài). Kẹt "tường" (nghỉ xong vào lại vẫn chết
            // nhanh ở đúng tầng đó 3 lượt) → báo một lần để bạn nâng đồ / kỹ năng.
            if (_wallFloor == deathKey) _wallRests++; else (_wallFloor, _wallRests) = (deathKey, 1);
            var rest = TimeSpan.FromMinutes(cfg.TowerRestMinutes);
            _modeBlockedUntil[mode] = now + rest;
            if (_wallRests == 3)
                Raise("tower-wall", $"Kẹt ở tầng {floor}: nghỉ rồi vào lại vẫn chết nhanh {_wallRests} lượt liền – nên nâng đồ / kỹ năng (vẫn nghỉ {Minutes(rest)} mỗi lượt như cài đặt)");
            else
                Raise("tower-fast-death", $"Chết {cfg.TowerFastDeathCount} lần ở tầng {floor} – Luyện Công, {Minutes(rest)} nữa vào lại tháp");
            SetStatus($"Nghỉ tháp tới {(now + rest):HH:mm}", StatusLevel.Warn);
            InfoChanged?.Invoke();
            return;
        }
        Note(now, $"💀 Chết ở tầng {floor} (sống {Minutes(lived)}, lần {_fastDeaths.Count}/{cfg.TowerFastDeathCount} ở tầng này) – vào lại tháp", StatusLevel.Warn);
        _towerReturnAt = now + TowerReturnDelay;
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} giây"
        : t.TotalHours < 1 ? $"{t.TotalMinutes:0} phút" : $"{t.TotalHours:0.#} giờ";

    // Acc bạn đã chọn Leo Tháp (không bật luật 🔁): đang Luyện Công vì chết/nghỉ tháp → hết giờ chờ thì vào lại tháp.
    // Acc bật luật 🔁 thì luật tự đưa vào lại (tháp đứng trước Luyện Công).
    // Đang trong game có biết ở tháp hay không (-1 = trang không đọc được)
    public int InTower { get; private set; } = -1;
    public int TbkLeft { get; private set; } = -1;   // 🏛 phút Thiên Bảo Khố còn lại hôm nay (-1 = chưa đọc được)
    public string TbkChest { get; private set; } = "";
    public string HoanTran { get; private set; } = "";  // 🛡 Hoàn Trận: lượt đã đánh hôm nay / tối đa, ví dụ "1/3"

    // 🛡 Hoàn Trận tự chơi: máy chủ điều phối (SessionManager.SuperviseHt). Trong lúc HtBusy acc đứng yên (không đổi chế độ,
    // vào tháp, đi săn…) – trang tự đánh trận; chỉ giữ phần tự hồi phục.
    public bool HtBusy { get; private set; }
    public event Action<JsonElement>? HtResult;
    public void SetHtBusy(bool on, DateTime now)
    {
        if (HtBusy == on) return;
        HtBusy = on;
        Note(now, on ? "🛡 Hoàn Trận: tạm dừng việc khác để đánh trận" : "🛡 Xong Hoàn Trận: chạy lại bình thường", StatusLevel.Ok);
    }
    // Rảnh để đánh Hoàn Trận: không đang đi sự kiện (thuyền / Boss tuần), không ở Lãnh địa bang, không đi săn, không dính Boss HK
    public bool HtFree(DateTime now) => !EventRunning(now) && Land is not { In: true } && !HuntBusy && !BossHkSchedule(now)
        && !(_bossEngagedAt is { } e && now - e < BossFightMax && !(_bossDoneAt is { } d && d >= e));
    public bool HtPost(object arg)
    {
        if (Screen != "game" || Away) return false;
        Post(new { t = "ht", arg });
        return true;
    }
    public bool TbkBoss { get; private set; }         // Boss Hoàng Kim Thiên Bảo đang chờ (hết phút vẫn vào hạ được)
    public int TbkTok { get; private set; }           // Tín vật Thiên Bảo Khố đang có
    public int TbkTokUsed { get; private set; }
    public int TbkTokMax { get; private set; }
    public bool TbkTokLate { get; private set; }      // sắp sang ngày mới: dùng Tín vật thì phí
    private DateTime _tbkTokAt;
    private bool _tbkTokPending;
    private DateOnly _tbkDoneNoted;

    // 🏛 Tín vật Thiên Bảo Khố (+60 phút / ngày): hết 60 phút đầu, còn Tín vật, chưa dùng đủ hôm nay, còn đủ giờ trước 0h → dùng
    private void SuperviseTbkToken(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.GuildTbkToken || Screen != "game" || Away || EventRunning(now)) return;
        if (_tbkTokPending && now - _tbkTokAt < TimeSpan.FromMinutes(2)) return;
        _tbkTokPending = false;
        if (TbkLeft != 0 || TbkTok <= 0 || TbkTokUsed >= TbkTokMax || TbkTokLate || now - _tbkTokAt < TimeSpan.FromMinutes(10)) return;
        _tbkTokAt = now;
        _tbkTokPending = true;
        Post(new { t = "tbkToken" });
    }

    private void OnTbkTokenResult(JsonElement m, DateTime now)
    {
        _tbkTokPending = false;
        var r = Str(m, "r");
        Log.Write($"[{Account.Id}] tbk token: {r} {Str(m, "msg")}");
        if (r == "ok") Note(now, $"🏛 Dùng Tín vật Thiên Bảo Khố: thêm giờ ({Raw(m, "left")} phút)" , StatusLevel.Ok);
    }
    private DateTime? _towerAbsentSince;
    private DateTime _towerAbsentFixAt;

    // Lưới an toàn: chế độ là Leo Tháp mà game báo không ở trong tháp quá 2 phút (không phải lúc boss / truy sát)
    // → bấm lại Leo Tháp (trang tự bấm Luyện Công rồi Leo Tháp nếu nút đã sáng)
    private void SuperviseTowerPresence(DateTime now)
    {
        bool absent = Screen == "game" && ModeRules.IsTowerLike(ModeCode) && InTower == 0 && !HuntBusy && !IsModeBlocked(ModeCode, now);
        if (!absent) { _towerAbsentSince = null; return; }
        if (ModeCode == ModeRules.Tower && TbkLeft == 0 && !TbkBoss)
        {
            // Hết phút Thiên Bảo Khố mà vẫn ở chế độ "tower": game không đưa vào nữa → về Luyện Công, không bấm lại
            _towerAbsentSince = null;
            if (now - _towerAbsentFixAt < TimeSpan.FromMinutes(3)) return;
            _towerAbsentFixAt = now;
            Log.Write($"[{Account.Id}] tbk: hết phút hôm nay → Luyện Công");
            RunCommand("mode", ModeRules.Farm);
            return;
        }
        _towerAbsentSince ??= now;
        if (now - _towerAbsentSince < TimeSpan.FromMinutes(2) || now - _towerAbsentFixAt < TimeSpan.FromMinutes(3)) return;
        _towerAbsentFixAt = now;
        Log.Write($"[{Account.Id}] tower stuck: chế độ Leo Tháp nhưng không ở trong tháp {(now - _towerAbsentSince.Value).TotalMinutes:0} phút → vào lại");
        Note(now, $"🗼 Chế độ {ModeRules.Label(ModeCode)} mà nhân vật không ở trong – vào lại", StatusLevel.Warn);
        RunCommand("mode", ModeCode);
    }

    private void SuperviseTowerReturn(DateTime now)
    {
        if (!Account.StayInTower || Account.AutoMode || Screen != "game" || ModeCode != ModeRules.Farm) return;
        // Bạn chọn tháp (không bật 🔁): Thiên Bảo Khố khi còn phút, hết phút thì Leo Tháp
        var back = TbkLeft == 0 && !TbkBoss ? ModeRules.Thap : ModeRules.Tower;
        if (now < _towerReturnAt || IsModeBlocked(back, now) || now - _lastTowerCmd < TowerCmdGap) return;
        _lastTowerCmd = now;
        _pendingAutoMode = back;
        _lastAutoModeCmd = now;
        Log.Write($"[{Account.Id}] back to tower");
        SetStatus($"🗼 Vào lại {ModeRules.Label(back)}", StatusLevel.Ok);
        RunCommand("mode", back);
    }

    private void SuperviseAutoMode(DateTime now)
    {
        if (!Account.AutoMode || Screen != "game" || ModeCode == "" || _ldtBuyingSince is not null) return;
        // Sắp tới đợt Boss Hoàng Kim: đứng ở Luyện Công chờ game đưa đi (SuperviseBossPrep), không đổi sang việc khác
        if (!BossHkSchedule(now) && BossHkSchedule(now + BossPrepAhead)) return;

        // Đã ra lệnh mà sau 60 giây game vẫn không chuyển → game không cho vào chế độ đó lúc này
        if (_pendingAutoMode is { } pending && ModeCode != pending && now - _lastAutoModeCmd > TimeSpan.FromSeconds(60))
        {
            _modeBlockedUntil[pending] = now + ModeBlockDefault;
            Log.Write($"[{Account.Id}] auto mode: game không chuyển sang {pending}, tạm bỏ qua 60 phút");
            _pendingAutoMode = null;
        }

        // Vừa vào game: chờ đọc xong số lượt. Riêng trường hợp game khôi phục chế độ Phó Bản mà đã đọc được 0 lượt
        // (thoát game giữa phó bản) thì không cần chờ đủ – chuyển đi luôn
        bool dgDone = ModeCode == ModeRules.Dungeon && ModeRules.TryFraction(PhoBan, out var dgLeftNow, out _) && dgLeftNow == 0;
        var warmup = dgDone ? TimeSpan.FromSeconds(15) : AutoModeWarmup;
        if (now - _screenSince < warmup || now - _lastAutoModeCheck < AutoModeCheckInterval) return;
        _lastAutoModeCheck = now;
        if (now - _lastAutoModeCmd < AutoModeMinGap) return;
        if (SettingsProvider?.Invoke() is not { } s) return;

        // Đang có truy sát (kể cả dở dang từ trước): để yên cho SuperviseAssassinGo đưa ra Luyện Công và đi đánh tới khi hạ.
        // Quá trâu (máu không giảm 15 phút) → bước Sát Thủ nghỉ 60 phút, vòng chạy tiếp, sau đó quay lại đánh.
        if (HuntBusy && !AssassinStuck(now) && !IsModeBlocked(ModeRules.Assassin, now)) return;
        // Đang trên thuyền / đang đánh Boss tuần / chờ xem số lượt có giảm: để yên ở Luyện Công
        // (nút Nhận rương tuần chỉ sáng khi không ở tháp)
        if (EventRunning(now) || _eventCheck is not null) return;

        WatchStepProgress(now);

        // Hôm nay đã thử mua lệnh bài rồi: không tính "còn mua được" nữa, tránh quay lại Nhiệm Vụ khi đã hết tiền
        var quest = _ldtTriedDay == now.Date ? QuestCounts with { LdtBuy = "" } : QuestCounts;
        if (ModeRules.Decide(quest, PhoBan, m => IsModeBlocked(m, now) || EventTooCloseToBossHk(m, now), s,
                             AssassinTokens, BoatLeft, WeekBossLeft, TbkLeft, TbkBoss) is not { } want) return;

        // Bước Sát Thủ / Đi thuyền / Boss tuần = ở Luyện Công rồi bấm nút trong bảng Nhiệm vụ
        // (SuperviseAssassin / SuperviseEvents); chưa ở Luyện Công thì chuyển sang trước
        bool wasAssassin = _assassinPhase;
        _assassinPhase = want.Mode == ModeRules.Assassin;
        if (_assassinPhase && !wasAssassin) Note(now, $"🗡 Sát Thủ: {want.Reason}");
        var wasEvent = _eventPhase;
        _eventPhase = want.Mode is ModeRules.Boat or ModeRules.WeekBoss ? want.Mode : null;
        if (_eventPhase is { } ev && ev != wasEvent) Note(now, $"{EventIcon(ev)} {ModeRules.Label(ev)}: {want.Reason}");
        var gameMode = _assassinPhase || _eventPhase is not null ? ModeRules.Farm : want.Mode;
        if (gameMode == ModeCode) return;

        _lastAutoModeCmd = now;
        _pendingAutoMode = gameMode;
        Log.Write($"[{Account.Id}] auto mode {ModeCode} -> {want.Mode} ({want.Reason})");
        SetStatus($"🔁 → {ModeRules.Label(want.Mode)} ({want.Reason})", StatusLevel.Ok);
        if (gameMode == ModeRules.Quest) StartQuest(now, byYou: false);
        else RunCommand("mode", gameMode);
    }

    // Vòng tự động đang TẮT (bạn tự chọn chế độ, ví dụ ở bản PC) mà acc đứng ở Phó Bản đã hết lượt: app không tự
    // chuyển, nhưng nhắc một lần để không lặng lẽ đứng mãi (game cho nhân vật đứng luyện công trong chế độ Phó Bản).
    private bool _dgDoneHinted;

    private void HintDungeonDone(DateTime now)
    {
        bool done = !Account.AutoMode && Screen == "game" && ModeCode == ModeRules.Dungeon
                    && ModeRules.TryFraction(PhoBan, out var left, out _) && left == 0;
        if (!done) { _dgDoneHinted = false; return; }
        if (_dgDoneHinted) return;
        _dgDoneHinted = true;
        Note(now, "🏯 Phó bản đã hết lượt – bấm Leo Tháp hoặc bật Tự động để đi tiếp", StatusLevel.Warn);
        SetStatus("🏯 Phó bản xong – bấm Leo Tháp hoặc bật Tự động", StatusLevel.Warn);
    }

    // ---------- Sự kiện 🌹 Tri Ân Nhà Giáo: mỗi ngày một lần tặng đủ Bó Hoa (trang làm, xem teacherFlow trong agent.js) ----------
    // Chạy lúc rảnh: ngoài lúc đánh Boss HK, không chen lúc đang mua lệnh bài / đi thuyền / Boss tuần, sau 0:10 giờ VN.
    // Hết sự kiện (sau TeacherEventEnds) tự thôi. Không thấy bảng sự kiện → thôi hôm đó; lỗi 3 lần → báo, thôi hôm đó.

    public static readonly DateOnly TeacherEventEnds = new(2026, 11, 20);
    private const int TeacherKeep = 40; // giữ sẵn chừng này Bó Hoa cho ngày hôm sau (= số tặng tối đa mỗi ngày)
    private static readonly TimeSpan TeacherRetryGap = TimeSpan.FromMinutes(5);
    private DateOnly _teacherDoneDay;
    private DateTime _teacherLastTry;
    private bool _teacherPending;
    private int _teacherFails;

    private void SuperviseTeacher(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.EventTeacher || Screen != "game" || Away) return;
        var vn = now.ToUniversalTime().AddHours(7);
        var day = DateOnly.FromDateTime(vn);
        if (day > TeacherEventEnds || _teacherDoneDay == day || vn.TimeOfDay < TimeSpan.FromMinutes(10)) return;
        if (_teacherPending && now - _teacherLastTry < TimeSpan.FromMinutes(3)) return; // đang chờ trang trả lời
        _teacherPending = false;
        if (_ldtBuyingSince is not null || EventRunning(now) || now - _screenSince < TimeSpan.FromSeconds(90)
            || now - _teacherLastTry < TeacherRetryGap) return;
        _teacherLastTry = now;
        _teacherPending = true;
        Post(new { t = "teacher", arg = new { keep = TeacherKeep, spendCap = cfg.EventTeacherSpendCap, exchange = cfg.EventTeacherExchange } });
    }

    private void OnTeacherResult(JsonElement m, DateTime now)
    {
        _teacherPending = false;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var r = Str(m, "r");
        int gifted = Int("gifted"), crafted = Int("crafted"), spent = Int("spent");
        Log.Write($"[{Account.Id}] teacher event: {r} gifted={gifted} crafted={crafted} cards={Int("cards")} wraps={Int("wrapsBought")} " +
                  $"spent={spent} vạn today={Int("today")}/{Int("cap")} points={Int("points")} bouquets={Int("bouquets")}");
        var day = VnDate(now);
        switch (r)
        {
            case "busy" or "boss-hk":
                return; // thử lại sau TeacherRetryGap
            case "no-event":
                _teacherDoneDay = day;
                Note(now, "🌹 Tri Ân Nhà Giáo: không thấy bảng sự kiện hôm nay – bỏ qua");
                return;
        }
        if (gifted > 0 || crafted > 0)
        {
            var text = $"💐 Tri Ân Nhà Giáo: tặng {gifted} Bó Hoa (hôm nay {Int("today")}/{Int("cap")}, Điểm Tri Ân {Int("points")})";
            if (crafted > 0) text += $" · ghép {crafted} Bó Hoa{(spent > 0 ? $" (−{spent} vạn)" : "")}";
            Note(now, text + $" · còn {Int("bouquets")} Bó Hoa", StatusLevel.Ok);
        }
        if (Str(m, "exchanged") is { Length: > 0 } ex)
        {
            var gifts = ex.Split('|').GroupBy(x => x).Select(g => $"{g.Count()} {g.Key}");
            Note(now, $"🎁 Tri Ân Nhà Giáo: đổi nguyên liệu thừa lấy {string.Join(", ", gifts)}", StatusLevel.Ok);
        }
        if (r == "ok")
        {
            _teacherDoneDay = day;
            _teacherFails = 0;
            return;
        }
        if (++_teacherFails >= 3)
        {
            _teacherDoneDay = day;
            _teacherFails = 0;
            Raise("event-teacher", $"Tri Ân Nhà Giáo: tặng / ghép / đổi quà không được ({r}) – bỏ qua hôm nay");
        }
    }

    // ---------- 💰 Đổi vạn lượng → KNB: mỗi ngày một lần tới giới hạn 1.000 KNB (trang làm, xem knbFlow trong agent.js) ----------
    // Cùng nhịp với sự kiện: lúc rảnh, sau 0:10 giờ VN, ngoài lúc mua lệnh bài / đi thuyền / Boss tuần / Boss HK.

    private DateOnly _knbDoneDay;
    private DateTime _knbLastTry;
    private bool _knbPending;
    private int _knbFails;

    private void SuperviseKnbBuy(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.DailyKnbBuy || Screen != "game" || Away) return;
        var vn = now.ToUniversalTime().AddHours(7);
        if (_knbDoneDay == DateOnly.FromDateTime(vn) || vn.TimeOfDay < TimeSpan.FromMinutes(10)) return;
        if (_knbPending && now - _knbLastTry < TimeSpan.FromMinutes(3)) return;
        _knbPending = false;
        if (_ldtBuyingSince is not null || _teacherPending || EventRunning(now) || now - _screenSince < TimeSpan.FromSeconds(120)
            || now - _knbLastTry < TeacherRetryGap) return;
        _knbLastTry = now;
        _knbPending = true;
        Post(new { t = "knbBuy" });
    }

    private void OnKnbResult(JsonElement m, DateTime now)
    {
        _knbPending = false;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var r = Str(m, "r");
        int bought = Int("bought"), opened = Int("opened");
        Log.Write($"[{Account.Id}] knb buy: {r} bought={bought} spent={Int("spent")} opened={opened} gained={Int("gained")} done={Int("done")} left={Int("left")}");
        if (r is "busy" or "boss-hk") return;
        if (opened > 0) Note(now, $"🧧 Thiếu vạn lượng: mở {opened} Hồng Bao (+{Int("gained")} vạn)", StatusLevel.Ok);
        if (bought > 0) Note(now, $"💰 Đổi {Int("spent")} vạn → {bought} KNB (hôm nay {Int("done")}/{Int("done") + Int("left")})", StatusLevel.Ok);
        var day = VnDate(now);
        switch (r)
        {
            case "ok":
                _knbDoneDay = day;
                _knbFails = 0;
                return;
            case "no-silver":
                _knbDoneDay = day;
                Note(now, $"💰 Đổi KNB: hết vạn lượng và Hồng Bao, còn {Int("left")} KNB chưa đổi hôm nay", StatusLevel.Warn);
                return;
        }
        if (++_knbFails >= 3)
        {
            _knbDoneDay = day;
            _knbFails = 0;
            Raise("knb-buy", $"Đổi vạn → KNB không được ({r}) – bỏ qua hôm nay");
        }
    }

    // ---------- ✨ Giữ trạng thái có lợi (trang làm, xem buffFlow trong agent.js) ----------
    // Mỗi 2 phút trang xem thanh trạng thái; món nào không có / còn dưới 5 phút thì dùng 1 cái, chừa BuffKeep cái.
    // Món đã chạm mức chừa: thôi xét 60 phút (khỏi mở Hành trang liên tục), báo một lần mỗi ngày.

    public const int BuffKeep = 10;
    private static readonly TimeSpan BuffCheckGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BuffLowPause = TimeSpan.FromMinutes(60);
    private static readonly Dictionary<string, string> BuffNames = new()
    {
        ["tt"] = "Tiên Thảo Lộ", ["ttsp"] = "Tiên Thảo Lộ Đặc Biệt", ["qht"] = "Quế Hoa Tửu",
    };
    private DateTime _buffLastTry;
    private bool _buffPending;
    private readonly Dictionary<string, DateTime> _buffPausedUntil = new();
    private readonly Dictionary<string, DateOnly> _buffLowNoted = new();

    private void SuperviseBuffs(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || Screen != "game" || Away) return;
        if (_buffPending && now - _buffLastTry < TimeSpan.FromMinutes(1)) return;
        _buffPending = false;
        if (now - _buffLastTry < BuffCheckGap || now - _screenSince < TimeSpan.FromSeconds(60) || _ldtBuyingSince is not null) return;
        var items = new List<string>();
        if (cfg.BuffTtl) items.Add("tt");
        if (cfg.BuffTtlSpecial) items.Add("ttsp");
        if (cfg.BuffQht) items.Add("qht");
        items.RemoveAll(k => _buffPausedUntil.TryGetValue(k, out var t) && t > now);
        if (items.Count == 0) return;
        _buffLastTry = now;
        _buffPending = true;
        Post(new { t = "buffs", arg = new { items, keep = BuffKeep, minLeft = 300 } });
    }

    // ---------- 💰 KNB về nhân vật chính: mở Đại Hồng Bao, gửi phần trên mức giữ lại; nhân vật chính nhận thư ----------
    private DateOnly _knbSendDay;
    private DateTime _knbSendTry, _knbCollectAt, _knbManualUntil;
    private bool _knbSendPending;

    // Nút 💰 Gửi KNB: gửi ngay về acc chính (không chờ lượt mỗi ngày, chạy cả khi chưa bật gửi tự động). Acc chính nhận
    // thư sau 3 phút (để các acc kịp mở Đại Hồng Bao và gửi). Trả về "send" / "collect", hoặc lý do không làm.
    public string SendKnbNow(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || cfg.KnbMainName.Length == 0) return "no-main";
        if (Screen != "game" || Away || string.IsNullOrWhiteSpace(Account.CharName)) return "not-in-game";
        var own = cfg.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToArray();
        if (!own.Contains(cfg.KnbMainName)) return "no-main";
        _knbManualUntil = now + TimeSpan.FromMinutes(10);
        if (Account.CharName == cfg.KnbMainName)
        {
            _knbCollectAt = now - TimeSpan.FromMinutes(27);
            return "collect";
        }
        _knbSendTry = now;
        _knbSendPending = true;
        Post(new { t = "knbSend", arg = new { op = "send", to = cfg.KnbMainName, keep = cfg.KnbKeep + GuildKnbStillToGive(cfg, now), openBig = cfg.KnbOpenBig, allowed = own, min = 100, minCard = 100, dp = true } });
        return "send";
    }

    // Ngay sau lượt 🐴 mỗi ngày (SessionManager): gửi KNB + Đồ phổ về acc chính, dùng chung Thẻ Giao Dịch lượt 🐴 vừa mua (nếu
    // có). Bật "Gửi KNB tự động" mới chạy; hôm nay đã gửi thì thôi. Acc chính nhận thư sau 3 phút.
    public void SendKnbAfterHorses(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.KnbSendOn || cfg.KnbMainName.Length == 0 || Screen != "game" || Away || string.IsNullOrWhiteSpace(Account.CharName)) return;
        if (Account.CharName == cfg.KnbMainName) { _knbCollectAt = now - TimeSpan.FromMinutes(27); return; }
        if (_knbSendDay == VnDate(now) || _knbSendPending) return;
        var own = cfg.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToArray();
        if (!own.Contains(cfg.KnbMainName)) return;
        _knbSendTry = now;
        _knbSendPending = true;
        Post(new { t = "knbSend", arg = new { op = "send", to = cfg.KnbMainName, keep = cfg.KnbKeep + GuildKnbStillToGive(cfg, now), openBig = cfg.KnbOpenBig, allowed = own, min = KnbAutoSendMin, minCard = 100, dp = true } });
    }

    private void SuperviseKnbTransfer(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || (!cfg.KnbSendOn && now > _knbManualUntil) || cfg.KnbMainName.Length == 0 || Screen != "game" || Away || string.IsNullOrWhiteSpace(Account.CharName)) return;
        if (_knbSendPending && now - _knbSendTry < TimeSpan.FromMinutes(4)) return;
        _knbSendPending = false;
        if (_ldtBuyingSince is not null || _knbPending || _guildPending || EventRunning(now) || now - _screenSince < TimeSpan.FromSeconds(180)) return;
        var own = cfg.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToArray();
        if (!own.Contains(cfg.KnbMainName)) return; // nhân vật chính phải là một acc trong danh sách
        if (Account.CharName == cfg.KnbMainName)
        {
            // Nhân vật chính: nhận thư KNB mỗi 30 phút
            if (now - _knbCollectAt < TimeSpan.FromMinutes(30)) return;
            _knbCollectAt = now;
            _knbSendTry = now;
            _knbSendPending = true;
            var chars = cfg.Accounts.Where(a => !string.IsNullOrEmpty(a.Sect)).Select(a => new { sect = a.Sect, eqt = a.MainEqt }).ToArray();
            Post(new { t = "knbSend", arg = new { op = "collect", from = own, chars } });
            return;
        }
        // Acc khác: mỗi ngày một lần, sau khi đã đổi KNB và làm việc bang
        if (!cfg.KnbSendOn) return;
        var vn = now.ToUniversalTime().AddHours(7);
        // Thường gửi ngay sau lượt 🐴 (13:00, SendKnbAfterHorses) để dùng chung Thẻ Giao Dịch; lượt 🐴 không chạy (ít acc trong
        // game…) thì tự gửi từ 15:00
        if (_knbSendDay == DateOnly.FromDateTime(vn) || vn.TimeOfDay < TimeSpan.FromHours(15) || now - _knbSendTry < TimeSpan.FromMinutes(10)) return;
        if (cfg.DailyKnbBuy && _knbDoneDay != DateOnly.FromDateTime(vn)) return;
        _knbSendTry = now;
        _knbSendPending = true;
        // Góp KNB vào bang hôm nay chưa xong → giữ lại thêm phần đó (góp bang trước, gửi về acc chính sau).
        // Từ 23/11 gửi thư kèm KNB cần Thẻ Giao Dịch (200 KNB khóa / 24 giờ) → lượt tự động chỉ gửi khi dư từ
        // KnbAutoSendMin trở lên (ít hơn thì để dồn sang hôm sau, không tốn thẻ cho vài trăm KNB). Nút 💰 vẫn gửi từ 100.
        Post(new { t = "knbSend", arg = new { op = "send", to = cfg.KnbMainName, keep = cfg.KnbKeep + GuildKnbStillToGive(cfg, now), openBig = cfg.KnbOpenBig, allowed = own, min = KnbAutoSendMin, minCard = 100, dp = true } });
    }

    public const int KnbAutoSendMin = 3000;

    private void OnKnbSendResult(JsonElement m, DateTime now)
    {
        _knbSendPending = false;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : 0;
        var r = Str(m, "r");
        Log.Write($"[{Account.Id}] knb send: {r} opened={Int("opened")} gained={Int("gained")} sent={Int("sent")} mails={Int("mails")} knb={Int("knb")} card={Str(m, "card")} dp=[{Str(m, "dpSent")}]{(Str(m, "dpErr").Length > 0 ? " dpErr=" + Str(m, "dpErr") : "")}");
        var transferTo = _knbTransferTo;
        if (transferTo.Length > 0 && r is "busy" or "boss-hk" && ++_knbTransferTries < 10)
        {
            _knbTransferRetryAt = now + TimeSpan.FromSeconds(30);
            return;
        }
        _knbTransferTo = "";
        _knbTransferTries = 0;
        if (transferTo.Length > 0)
        {
            var sent = Int("sent");
            if (Int("opened") > 0) Note(now, $"🧧 Mở {Int("opened")} Đại Hồng Bao (+{Int("gained"):N0} KNB) trước khi chuyển", StatusLevel.Ok);
            if (Str(m, "card") == "bought") Note(now, "🤝 Mua Thẻ Giao Dịch (−200 KNB khóa, 24 giờ) để chuyển KNB", StatusLevel.Ok);
            if (sent > 0) Note(now, $"💱 Chuyển {sent:N0} KNB cho {transferTo} (còn {Int("knb"):N0})", StatusLevel.Ok);
            else Note(now, $"💱 Chuyển KNB cho {transferTo} không được ({r}{(Str(m, "card") is { Length: > 0 } c && r == "no-card" ? ": " + c : "")})", StatusLevel.Warn);
            KnbTransferred?.Invoke(transferTo, sent, r);
            return;
        }
        if (r is "busy" or "boss-hk") return;
        var cfg = SettingsProvider?.Invoke();
        var card = Str(m, "card");
        if (card == "bought") Note(now, "🤝 Mua Thẻ Giao Dịch (−200 KNB khóa, 24 giờ) để gửi KNB", StatusLevel.Ok);
        if (r == "no-card")
        {
            Raise("knb-send", $"Gửi KNB cho {cfg?.KnbMainName} không được: không mua được Thẻ Giao Dịch ({card})");
            _knbSendDay = VnDate(now);
            return;
        }
        if (Int("opened") > 0) Note(now, $"🧧 Mở {Int("opened")} Đại Hồng Bao (+{Int("gained"):N0} KNB)", StatusLevel.Ok);
        if (Int("sent") > 0) Note(now, $"💰 Gửi {Int("sent"):N0} KNB cho {cfg?.KnbMainName} (còn {Int("knb"):N0})", StatusLevel.Ok);
        var dpSent = Str(m, "dpSent");
        if (dpSent.Length > 0) Note(now, $"📜 Gửi Đồ phổ cho {cfg?.KnbMainName} để bán: {dpSent}", StatusLevel.Ok);
        if (Str(m, "dpErr").Length > 0) Raise("dp-send", $"Gửi Đồ phổ cho {cfg?.KnbMainName} không được: {Str(m, "dpErr")}");
        if (Int("mails") > 0) Note(now, $"💰 Nhận {Int("mails")} thư KNB từ các acc (có {Int("knb"):N0} KNB)", StatusLevel.Ok);
        // Acc chính: Đồ phổ trong túi – giữ (nâng được Thiên Tứ / đồ môn phái acc bạn đang chơi) hay để bán
        if (Str(m, "dpKeep").Length > 0 || Str(m, "dpSell").Length > 0)
        {
            var text = "📜 Đồ phổ: " + string.Join(" · ", new[] { Str(m, "dpKeep").Length > 0 ? "giữ " + Str(m, "dpKeep") : "", Str(m, "dpSell").Length > 0 ? "để bán " + Str(m, "dpSell") : "" }.Where(x => x.Length > 0));
            Note(now, text, StatusLevel.Ok);
            Log.Write($"[{Account.Id}] {text}");
        }
        if (Account.CharName == cfg?.KnbMainName) return;
        if (_knbCollectingTransfer) { _knbCollectingTransfer = false; return; } // nhận KNB được chuyển tới, không phải lượt gửi hằng ngày
        if (r == "ok") { _knbSendDay = VnDate(now); return; }
        Raise("knb-send", $"Gửi KNB cho {cfg?.KnbMainName} không được ({r})");
        _knbSendDay = VnDate(now);
    }

    // ---------- 💰 Bán đồ thừa khi Hành trang sắp đầy (nút "Bán thừa" của game) ----------
    private DateTime _junkLastTry;
    private bool _junkPending;
    private DateOnly _junkNoneNoted;

    // 💎 Góp KNB vào quỹ bang (bạn bật), MỖI NGÀY MỘT LẦN: từ 00:10 giờ VN, 2,5 phút sau khi vào game. Góp xong (hoặc
    // hôm nay đã góp tay đủ, hoặc không ở trong bang) thì thôi tới hôm sau; chưa đủ KNB sau khi chừa "Mỗi acc giữ lại"
    // thì 60 phút thử lại. Gửi KNB về acc chính giữ lại thêm phần này cho tới khi góp xong.
    private DateOnly _guildKnbDoneDay;
    private DateTime _guildKnbNextTry, _guildKnbAt;
    private bool _guildKnbPending;
    private DateOnly _guildKnbLowNoted;
    public bool GuildKnbDoneToday(DateTime now) => _guildKnbDoneDay == VnDate(now);
    private int GuildKnbStillToGive(AppSettings cfg, DateTime now) => cfg.GuildKnbOn && !GuildKnbDoneToday(now) ? cfg.GuildKnbAmount : 0;

    private void SuperviseGuildKnb(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.GuildKnbOn || Screen != "game" || Away || GuildKnbDoneToday(now)) return;
        var vn = now.ToUniversalTime().AddHours(7);
        if (vn.TimeOfDay < TimeSpan.FromMinutes(10) || now - _screenSince < TimeSpan.FromSeconds(150)) return;
        if (_guildKnbPending)
        {
            if (now - _guildKnbAt < TimeSpan.FromMinutes(2)) return;
            _guildKnbPending = false; // trang không trả lời → 10 phút sau thử lại
            _guildKnbNextTry = _guildKnbAt + TimeSpan.FromMinutes(10);
        }
        if (now < _guildKnbNextTry || _ldtBuyingSince is not null || EventRunning(now)) return;
        _guildKnbAt = now;
        _guildKnbPending = true;
        Post(new { t = "guildKnb", arg = new { amount = cfg.GuildKnbAmount, keep = cfg.KnbKeep + AuctionReserve(cfg) } });
    }

    private void OnGuildKnbResult(JsonElement m, DateTime now)
    {
        _guildKnbPending = false;
        long L(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
        var r = Str(m, "r");
        var reason = Str(m, "reason");
        Log.Write($"[{Account.Id}] guild knb: {r} given={L("given")} done={L("done")} have={L("have")} {reason}");
        var cfg = SettingsProvider?.Invoke();
        switch (r)
        {
            case "busy" or "boss-hk" or "no-data":
                _guildKnbNextTry = now + TimeSpan.FromMinutes(2);
                return;
            case "no-guild":
                _guildKnbDoneDay = VnDate(now);
                return;
            case "ok" when L("given") > 0:
                _guildKnbDoneDay = VnDate(now);
                Note(now, $"💎 Góp {L("given"):N0} KNB vào quỹ bang (hôm nay {L("done"):N0})", StatusLevel.Ok);
                return;
            case "ok" when reason is "enough" or "cap":
                _guildKnbDoneDay = VnDate(now); // đã góp (tay) đủ hôm nay
                return;
            case "ok" when reason == "low":
                _guildKnbNextTry = now + TimeSpan.FromMinutes(60);
                if (_guildKnbLowNoted != VnDate(now))
                {
                    _guildKnbLowNoted = VnDate(now);
                    Note(now, $"💎 Chưa góp KNB vào bang: còn {L("have"):N0} KNB, cần chừa {cfg?.KnbKeep ?? 0:N0} – 60 phút thử lại", StatusLevel.Warn);
                }
                return;
            default:
                _guildKnbNextTry = now + TimeSpan.FromMinutes(10);
                return;
        }
    }

    // 🏯 Sổ KNB của bang: đọc Nhật ký bang (game chỉ giữ 30 dòng) + danh sách thành viên ~3 phút một lần (gọi thẳng
    // dữ liệu bang, không mở bảng); acc không ở trong bang thì 60 phút mới thử lại. App (server) gom vào GuildLedger.
    public event Action<JsonElement>? GuildLogResult;
    private DateTime _guildLogAt, _guildLogOffUntil;
    private bool _guildLogPending;

    private void SuperviseGuildLedger(DateTime now)
    {
        if (GuildLogResult is null || Screen != "game" || Away || now < _guildLogOffUntil) return;
        if (_guildLogPending && now - _guildLogAt < TimeSpan.FromMinutes(1)) return;
        if (now - _guildLogAt < TimeSpan.FromMinutes(3) || now - _screenSince < TimeSpan.FromSeconds(60)) return;
        _guildLogAt = now;
        _guildLogPending = true;
        Post(new { t = "guildLog" });
    }

    private void OnGuildLogResult(JsonElement m, DateTime now)
    {
        _guildLogPending = false;
        var r = Str(m, "r");
        if (r == "no-guild") { _guildLogOffUntil = now + TimeSpan.FromMinutes(60); return; }
        if (r != "ok") { Log.Write($"[{Account.Id}] guild log: {r}"); return; }
        GuildLogResult?.Invoke(m.Clone());
    }

    // 💍 Trang sức theo việc (bạn bật; chung hoặc riêng từng acc): Leo Tháp / Phó bản / Boss Hoàng Kim (từ 2 phút trước
    // đợt) / truy sát / thuyền / Boss tuần → trang sức sức mạnh; Luyện Công / Nhiệm Vụ → Hồng Ảnh (kinh nghiệm). Chỉ đổi
    // khi việc đã đổi ổn định: sang kinh nghiệm phải ở Luyện Công / Nhiệm Vụ 3 phút (chết trong tháp, ra Luyện Công ~1,5
    // phút rồi vào lại thì không đổi qua lại – 11/11 đổi qua lại sau mỗi lần chết); sang sức mạnh thì đổi ngay.
    // Ô trang sức trống mà trong túi có món đeo được → đeo ngay (kể cả khi không đổi chế độ, kể cả khi tính năng tắt).
    public int JewelEmpty { get; private set; }
    public string JewelMode { get; private set; } = "";   // trang sức đang đeo theo tool: "exp" / "power" / ""
    private string _jewelWant = "";
    private DateTime _jewelWantSince, _jewelNextTry, _jewelAt;
    private bool _jewelPending;

    public bool JewelSwapOn(AppSettings cfg) => Account.JewelSwap ?? cfg.JewelSwapOn;

    // 🏯 Trong Lãnh địa bang: đang có Cơ Giáp → sức mạnh (đánh); ngồi Lửa trại → Hồng Ảnh (kinh nghiệm), kể cả acc tắt
    // 💍 (rời lãnh địa thì acc tắt 💍 đeo lại trang sức sức mạnh).
    private bool _landJewel;
    private string LandJewelWanted() => Land is { In: true } l ? (l.CgUp ? "power" : "exp") : "";

    private string JewelWanted(DateTime now)
    {
        var land = LandJewelWanted();
        if (land.Length > 0) return land;
        bool fight = ModeCode is ModeRules.Tower or ModeRules.Thap or ModeRules.Dungeon || BossHkSchedule(now) || BossHkSchedule(now + BossPrepAhead)
                     || HuntBusy || EventRunning(now) || _eventPhase is not null || _assassinPhase;
        if (fight) return "power";
        // 24/11, bạn dặn: Hồng Ảnh chỉ khi làm việc để lên cấp (Luyện Công, Nhiệm vụ Dã Tẩu, Lửa trại – ở trên), và 10 phút
        // tới không có việc đánh (Boss Hoàng Kim) – tránh đổi sang Hồng Ảnh rồi vài giây sau đổi lại. Còn lại (kể cả đứng
        // chờ) → bộ mạnh đã nhớ. Chưa rõ việc (đang tải trang / đang chuyển việc) → giữ nguyên.
        if (ModeCode.Length == 0) return "";
        if (ModeCode is ModeRules.Farm or ModeRules.Quest && !BossHkSchedule(now + JewelExpQuietAhead)) return "exp";
        return "power";
    }
    private static readonly TimeSpan JewelExpQuietAhead = TimeSpan.FromMinutes(10);

    private void SuperviseJewel(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || Screen != "game" || Away) return;
        var on = JewelSwapOn(cfg);
        // 30/11, bạn dặn: tắt 💍 là KHÔNG tự đụng tới đồ đang mặc nữa (cả lửa trại bang lẫn lấp ô trống) – trước đây vẫn đổi
        // qua lại mỗi vài phút, mặc nhầm món làm chậm tiến độ
        if (!on) { _jewelWant = ""; _landJewel = false; return; }
        var landWant = LandJewelWanted();
        if (landWant == "exp") _landJewel = true;
        else if (landWant.Length == 0 && _landJewel && (on || JewelMode != "exp")) _landJewel = false;
        var want = on || landWant.Length > 0 ? JewelWanted(now) : _landJewel ? "power" : "";
        if (want != _jewelWant) { _jewelWant = want; _jewelWantSince = now; }
        bool fill = JewelEmpty > 0;
        if (!fill && (want.Length == 0 || want == JewelMode)) return;
        if (!fill && want == "exp" && landWant.Length == 0 && now - _jewelWantSince < TimeSpan.FromMinutes(3)) return;
        if (fill && (want.Length == 0 || want == JewelMode)) want = "fill"; // chỉ lấp ô trống, không đổi món đang đeo
        if (_jewelPending && now - _jewelAt < TimeSpan.FromMinutes(1)) return;
        _jewelPending = false;
        if (now < _jewelNextTry || _ldtBuyingSince is not null) return;
        _jewelAt = now;
        _jewelPending = true;
        Post(new { t = "jewel", arg = new { mode = want, prefer = JewelMode } });
        if (fill) Log.Write($"[{Account.Id}] jewel: ô trang sức trống ({JewelEmpty}) → đeo món trong túi");
    }

    private void OnJewelResult(JsonElement m, DateTime now)
    {
        _jewelPending = false;
        var r = Str(m, "r");
        var mode = Str(m, "mode");
        var changed = Str(m, "changed");
        Log.Write($"[{Account.Id}] jewel: {r} mode={mode} changed={changed} exp={Raw(m, "exp")}" + (Str(m, "kept").Length > 0 ? $" giữ Hồng Ảnh: {Str(m, "kept")}" : ""));
        switch (r)
        {
            case "ok":
                if (mode != "fill") JewelMode = mode;
                if (changed.Length > 0)
                {
                    var label = mode == "exp" ? "Kinh nghiệm (Hồng Ảnh)" : "Sức mạnh";
                    Note(now, $"💍 Đổi trang sức {label}: {changed}" + (mode == "exp" ? $" · kinh nghiệm {Raw(m, "exp")}%" : ""), StatusLevel.Ok);
                    GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "quest", "", Account.CharName ?? "", $"💍 Trang sức {label}: {changed}") });
                }
                return;
            case "bag-full":
                _jewelNextTry = now + TimeSpan.FromMinutes(10);
                Note(now, "💍 Không đổi được trang sức: hành trang đầy", StatusLevel.Warn);
                return;
            default:
                _jewelNextTry = now + TimeSpan.FromMinutes(2);
                return;
        }
    }

    // 🔒 Đồ có kỹ năng vốn có trong Hành trang chưa khoá → khoá ngay (trang tự tìm món, bấm Khóa trên thẻ món)
    public int InnateUnlocked { get; private set; }
    private bool _innatePending;
    private DateTime _innateLastTry;

    private void SuperviseLockInnate(DateTime now)
    {
        if (InnateUnlocked <= 0 || Screen != "game" || Away) return;
        if (_innatePending && now - _innateLastTry < TimeSpan.FromMinutes(1)) return;
        _innatePending = false;
        if (now - _innateLastTry < TimeSpan.FromSeconds(30) || _ldtBuyingSince is not null) return;
        _innateLastTry = now;
        _innatePending = true;
        Post(new { t = "lockInnate" });
    }

    private void OnLockInnateResult(JsonElement m, DateTime now)
    {
        _innatePending = false;
        var r = Str(m, "r");
        var locked = Str(m, "locked");
        var failed = Str(m, "failed");
        Log.Write($"[{Account.Id}] lock innate: {r} locked={locked} failed={failed}");
        if (r is "busy" or "boss-hk") { _innateLastTry = now - TimeSpan.FromSeconds(20); return; }
        if (locked.Length > 0)
        {
            Note(now, $"🔒 Đã khoá đồ có kỹ năng vốn có: {locked}", StatusLevel.Ok);
            GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "rare", "", Account.CharName ?? "", $"🔒 Tự khoá đồ có kỹ năng vốn có: {locked}") });
        }
        if (failed.Length > 0) Raise("innate-lock", $"Không khoá được đồ có kỹ năng vốn có: {failed} – hãy khoá tay");
    }

    // ---------- 🔄 Chuyển sinh ----------
    // Cấp 200 thì kinh nghiệm không còn tính → bạn bật thì chuyển sinh (tới tối đa 10 lần của game). Trang làm (rebornFlow):
    // bật "Tự cộng điểm" của game, lưu 4 ô kỹ năng để đặt lại khi học lại được, bấm Chuyển sinh và xác nhận. Game không cho
    // chuyển sinh trong Tháp / Phó bản → đang ở tháp thì ra Luyện Công trước. Sau chuyển sinh, tới hết cấp 80 thì chỉ Luyện
    // Công (không vào tháp ở tầng cũ khi còn yếu), trên cấp 80 thì về tháp như cũ.
    public const int RebornLevel = 200, RebornMaxTimes = 10, RebornTowerLevel = 80;
    public int Reborn { get; private set; } = -1;   // số lần đã chuyển sinh (-1 = chưa đọc được)
    public int HorsesToStore { get; private set; }  // ngựa loài mới ở Hành trang chờ cất vào Mã Trường
    private DateTime _rebornAt = DateTime.MinValue, _rebornFarmAt = DateTime.MinValue;
    private bool _rebornPending, _rebornHoldNoted;

    public bool RebornLowLevel => Reborn > 0 && Stats.Level is { } lv && lv <= RebornTowerLevel;
    public bool RebornDue(AppSettings? cfg) =>
        cfg is { RebornOn: true } && Reborn is >= 0 and < RebornMaxTimes && Stats.Level is { } lv && lv >= RebornLevel;
    private bool TowerHeldForReborn(AppSettings? cfg) => RebornLowLevel || RebornDue(cfg);

    private void SuperviseReborn(DateTime now)
    {
        if (Screen != "game" || Away || Maintenance) return;
        var cfg = SettingsProvider?.Invoke();
        bool due = RebornDue(cfg);
        if (!TowerHeldForReborn(cfg)) { _rebornHoldNoted = false; return; }

        // Đang ở tháp: ra Luyện Công (đánh dấu là lệnh của app, không tính là chết trong tháp)
        if (ModeRules.IsTowerLike(ModeCode))
        {
            if (HuntBusy || EventRunning(now) || now - _rebornFarmAt < TimeSpan.FromMinutes(3)) return;
            _rebornFarmAt = now;
            _pendingAutoMode = ModeRules.Farm;
            _lastAutoModeCmd = now;
            if (!_rebornHoldNoted)
            {
                _rebornHoldNoted = true;
                Note(now, due ? $"🔄 Cấp {RebornLevel}: ra Luyện Công để chuyển sinh"
                              : $"🔄 Mới chuyển sinh, cấp {Stats.Level}: Luyện Công tới hết cấp {RebornTowerLevel} rồi mới vào tháp");
            }
            Log.Write($"[{Account.Id}] reborn: tower -> farm (lv {Stats.Level}, reborn {Reborn}, due {due})");
            RunCommand("mode", ModeRules.Farm);
            return;
        }
        if (!due) return;
        if (BossHkSchedule(now + TimeSpan.FromMinutes(10)) || _auctionLive || HuntBusy || EventRunning(now)) return;
        if (InTower == 1 || ModeCode == ModeRules.Dungeon || _ldtBuyingSince is not null) return;
        if (_rebornPending && now - _rebornAt < TimeSpan.FromMinutes(2)) return;
        if (now - _rebornAt < TimeSpan.FromMinutes(5)) return;
        _rebornAt = now;
        _rebornPending = true;
        Log.Write($"[{Account.Id}] reborn: lv {Stats.Level}, reborn {Reborn} → chuyển sinh");
        Post(new { t = "reborn" });
    }

    private void OnRebornResult(JsonElement m, DateTime now)
    {
        _rebornPending = false;
        var r = Str(m, "r");
        Log.Write($"[{Account.Id}] reborn: {r} n={Raw(m, "n")} lv={Raw(m, "lv")} slots={Str(m, "slots")}");
        switch (r)
        {
            case "ok":
                if (int.TryParse(Raw(m, "n"), out var n)) Reborn = n;
                var text = $"🔄 Chuyển sinh lần {Raw(m, "n")}: về cấp 1, cộng điểm lại theo lối đánh cũ; Luyện Công tới hết cấp {RebornTowerLevel} rồi về tháp";
                Note(now, text, StatusLevel.Ok);
                GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "reborn", "", Account.CharName ?? "", text) });
                _rebornHoldNoted = false;
                break;
            case "busy" or "boss-hk" or "in-run":
                _rebornAt = now - TimeSpan.FromMinutes(4); // thử lại sau 1 phút
                break;
            case "low-level" or "max":
                break;
            default:
                _rebornAt = now + TimeSpan.FromMinutes(25); // 30 phút nữa thử lại
                Raise("reborn", $"Chưa chuyển sinh được ({r}) – 30 phút nữa thử lại");
                break;
        }
    }

    // ---------- 🐴 Cất ngựa loài mới vào Mã Trường ----------
    // Trang đếm ngựa loài mới (chưa có trong bộ sưu tập) đang nằm ở Hành trang khi Mã Trường còn chỗ (status "hst", đọc dữ
    // liệu game, không mở bảng). Có thì cất vào – kể cả con đang khoá. Không phải đợi lượt 🐴 (chỉ chạy mỗi ngày một lần).
    private DateTime _horseStoreAt = DateTime.MinValue;

    private void SuperviseHorseStore(DateTime now)
    {
        if (HorsesToStore <= 0 || Screen != "game" || Away || Maintenance) return;
        if (now - _screenSince < TimeSpan.FromMinutes(2) || now - _horseStoreAt < TimeSpan.FromMinutes(30)) return;
        // Không chờ đi thuyền / đánh Sát Thủ xong: cất ngựa chỉ mở bảng Mã Trường vài giây, không đổi chế độ
        if (_ldtBuyingSince is not null) return;
        _horseStoreAt = now;
        Post(new { t = "horseStore" });
    }

    private void OnHorseStoreResult(JsonElement m, DateTime now)
    {
        var r = Str(m, "r");
        var stored = Str(m, "stored");
        Log.Write($"[{Account.Id}] horse store: {r} stored={stored} full={Raw(m, "full")}");
        if (r is "busy" or "boss-hk") { _horseStoreAt = now - TimeSpan.FromMinutes(28); return; } // 2 phút nữa thử lại
        if (r == "ok" && stored.Length > 0)
        {
            Note(now, $"🐴 Cất loài mới vào Mã Trường: {stored}", StatusLevel.Ok);
            GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "quest", "", Account.CharName ?? "", $"🐴 Cất vào Mã Trường: {stored}") });
        }
    }

    private void SuperviseSellJunk(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.AutoSellJunk || Screen != "game" || Away) return;
        if (BagUsed is not { } used || BagMax is not { } max || max - used > cfg.AutoSellFreeSlots) return;
        if (InnateUnlocked > 0) return; // khoá đồ có kỹ năng vốn có trước, rồi mới Bán thừa
        if (_junkPending && now - _junkLastTry < TimeSpan.FromMinutes(2)) return;
        _junkPending = false;
        if (now - _junkLastTry < TimeSpan.FromMinutes(5) || _ldtBuyingSince is not null || EventRunning(now)) return;
        _junkLastTry = now;
        _junkPending = true;
        Post(new { t = "sellJunk" });
    }

    private void OnSellJunkResult(JsonElement m, DateTime now)
    {
        _junkPending = false;
        var r = Str(m, "r");
        int sold = m.TryGetProperty("sold", out var sv) && sv.ValueKind == JsonValueKind.Number ? sv.GetInt32() : 0;
        Log.Write($"[{Account.Id}] sell junk: {r} sold={sold} gold={Str(m, "gold")} bag {Str(m, "before")} -> {Str(m, "after")}");
        if (r is "busy" or "boss-hk") { _junkLastTry = now - TimeSpan.FromMinutes(4); return; }
        if (r == "ok" && sold > 0)
        {
            var gold = Str(m, "gold");
            Note(now, $"💰 Hành trang sắp đầy: bán {sold} món đồ thừa" + (gold.Length > 0 ? $" (+{gold} lượng)" : "")
                + (Str(m, "after").Length > 0 ? $" · {Str(m, "before")} → {Str(m, "after")}" : ""), StatusLevel.Ok);
            if (BagPattern.Match(Str(m, "after")) is { Success: true } a) (BagUsed, BagMax) = (int.Parse(a.Groups[1].Value), int.Parse(a.Groups[2].Value));
            return;
        }
        // Không có đồ thừa (mọi món đều được giữ) → thôi một lúc, nhắc một lần mỗi ngày
        _junkLastTry = now + TimeSpan.FromMinutes(15);
        if (r == "none" && _junkNoneNoted != VnDate(now))
        {
            _junkNoneNoted = VnDate(now);
            Note(now, "💰 Hành trang sắp đầy mà không có đồ thừa để bán – xem lại ⚙ Nhặt đồ (bộ lọc đang giữ quá nhiều)", StatusLevel.Warn);
            if (BagUsed is { } u && BagMax is { } mx) Raise("bag", $"Hòm đồ gần đầy: {u}/{mx} – không có đồ thừa để tự bán");
        }
    }

    // ---------- 🏯 Cửa hàng bang: mỗi ngày một lần (trang làm, xem guildFlow trong agent.js) ----------

    private static readonly Dictionary<string, string> GuildItemNames = new()
    {
        ["cktbk"] = "Tín vật Thiên Bảo Khố", ["ldt"] = "Lệnh Bài Dã Tẩu", ["fdl1"] = "Bình Phúc Duyên Lộ", ["ttsp"] = "Tiên Thảo Lộ Đặc Biệt", ["thbt"] = "Tinh Hồng Bảo Thạch",
        ["h_tm"] = "Trường Mệnh Hoàn", ["h_gt"] = "Gia Tốc Hoàn", ["h_ctr"] = "Cao Trung Hoàn", ["h_cth"] = "Cao Thiểm Hoàn",
        ["h_bp"] = "Băng Phòng Hoàn", ["h_hp"] = "Hỏa Phòng Hoàn", ["h_lp"] = "Lôi Phòng Hoàn", ["h_dp"] = "Độc Phòng Hoàn", ["h_pt"] = "Phi Tốc Hoàn",
    };

    // ---------- 💊 Dùng Hoàn ----------
    // Tháp: chết (hoặc nghỉ tháp xong vào lại) → lúc đã ở trong tháp dùng 6 viên mỗi loại có ích
    // (30 phút), không quá một lần mỗi 25 phút. Boss Hoàng Kim: đầu mỗi đợt 3 viên (15 phút). Trang chọn loại có ích.
    private bool _hoanTowerPending, _hoanBossPending, _hoanPending;
    private DateTime _hoanAt = DateTime.MinValue, _hoanTowerAt = DateTime.MinValue;
    private string _hoanWhy = "";

    private void SuperviseHoan(DateTime now, bool boss)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.HoanOn) { _hoanTowerPending = _hoanBossPending = false; return; }
        if (Screen != "game" || Away || Maintenance) return;
        if (_hoanPending && now - _hoanAt < TimeSpan.FromMinutes(1)) return;
        if (now - _hoanAt < TimeSpan.FromSeconds(20)) return;
        int n;
        if (boss)
        {
            if (!_hoanBossPending || !cfg.HoanBoss) { _hoanBossPending = false; return; }
            (n, _hoanWhy) = (3, "Boss Hoàng Kim");
        }
        else
        {
            if (!_hoanTowerPending || !cfg.HoanTower) { _hoanTowerPending = false; return; }
            if (InTower != 1 || now - _hoanTowerAt < TimeSpan.FromMinutes(25)) return;
            (n, _hoanWhy) = (6, _lastTowerFloor is { } hf ? $"vừa chết ở tầng {hf}" : "vừa chết ở Thiên Bảo Khố");
        }
        _hoanAt = now;
        _hoanPending = true;
        Post(new { t = "hoanUse", arg = new { n } });
    }

    // ---------- 🎁 Rương Phúc Duyên + Đại Hồng Bao (agent.js pdFlow) ----------
    // Mỗi 30 phút: acc phụ đủ 1 000 điểm Phúc Duyên thì mở ×100 rương; mọi acc mở hết Đại Hồng Bao. Acc chính (KnbMainName)
    // KHÔNG mở rương: điểm Phúc Duyên có ích khi ép đồ (30/11, bạn dặn).
    private DateTime _pdAt;
    private bool _pdPending;

    private void SupervisePd(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.PdOpenOn || Screen != "game" || Away || Maintenance || GameDown || EventRunning(now)
            || now - _screenSince < TimeSpan.FromSeconds(150) || BossHkSchedule(now)) return;
        if (_pdPending && now - _pdAt < TimeSpan.FromMinutes(3)) return;
        _pdPending = false;
        if (now - _pdAt < TimeSpan.FromMinutes(30)) return;
        _pdAt = now;
        _pdPending = true;
        Post(new { t = "pd", arg = new { chest = !IsKnbMain(cfg), big = true } });
    }

    private void OnPdResult(JsonElement m, DateTime now)
    {
        _pdPending = false;
        long Num(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
        var r = Str(m, "r");
        Log.Write($"[{Account.Id}] pd: {r} fd={Num("fd")} chests={Num("chests")} dhb={Num("dhb")} knb={Num("knb")} got=[{Str(m, "got")}]");
        if (r is "busy" or "boss-hk") { _pdAt = now - TimeSpan.FromMinutes(25); return; }
        if (Num("chests") > 0)
        {
            var text = $"🎁 Mở {Num("chests")} Rương Phúc Duyên (còn {Num("fd"):N0} điểm): {Str(m, "got")}";
            Note(now, text, StatusLevel.Ok);
            GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "pd", "", Account.CharName ?? "", text) });
        }
        if (Num("dhb") > 0) Note(now, $"🧧 Mở {Num("dhb")} Đại Hồng Bao (+{Num("knb"):N0} KNB)", StatusLevel.Ok);
    }

    // ---------- 💱 Chuyển KNB giữa 2 acc (bảng trên dashboard) ----------
    // Acc gửi: thư kèm KNB đúng số đã nhập (tự mua Thẻ Giao Dịch nếu chưa có – thường chỉ acc chính gửi cho acc phụ).
    // Acc nhận: SessionManager gọi CollectKnbSoon → nhận thư sau ~20 giây.
    private string _knbTransferTo = "";
    private long _knbTransferAmount;
    private int _knbTransferTries;
    private DateTime? _knbTransferRetryAt, _knbCollectSoonAt;
    private bool _knbCollectingTransfer;

    public string TransferKnb(string to, long amount, DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null) return "no-settings";
        if (Screen != "game" || Away || string.IsNullOrWhiteSpace(Account.CharName)) return "not-in-game";
        if (Maintenance || GameDown) return "game-down";
        var own = cfg.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToArray();
        if (!own.Contains(to) || to == Account.CharName) return "bad-target";
        if (amount < 0) return "bad-amount"; // 0 = tất cả (sau khi mở Đại Hồng Bao)
        if (_knbSendPending && now - _knbSendTry < TimeSpan.FromMinutes(4)) return "busy";
        _knbTransferTo = to;
        _knbTransferAmount = amount;
        _knbSendTry = now;
        _knbSendPending = true;
        // Mở hết Đại Hồng Bao trước rồi mới gửi, để KNB trong bao cũng chuyển được
        Post(new { t = "knbSend", arg = new { op = "send", to, amount, keep = 0, openBig = true, allowed = own, min = 1, minCard = 1, dp = false } });
        return "send";
    }

    public void CollectKnbSoon(DateTime now) => _knbCollectSoonAt = now + TimeSpan.FromSeconds(20);

    private void SuperviseKnbCollectSoon(DateTime now)
    {
        // Lần chuyển trước gặp trang đang bận (việc khác / Boss Hoàng Kim): thử lại, tối đa 10 lần
        if (_knbTransferRetryAt is { } rt && now >= rt)
        {
            _knbTransferRetryAt = null;
            var (to, amount) = (_knbTransferTo, _knbTransferAmount);
            _knbTransferTo = "";
            if (TransferKnb(to, amount, now) is not "send" and var why) KnbTransferred?.Invoke(to, 0, why);
            return;
        }
        if (_knbCollectSoonAt is not { } at || now < at) return;
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || Screen != "game" || Away) return;
        if (_knbSendPending && now - _knbSendTry < TimeSpan.FromMinutes(4)) return; // đang bận gửi / nhận khác
        _knbCollectSoonAt = null;
        var own = cfg.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToArray();
        _knbSendTry = now;
        _knbSendPending = true;
        _knbCollectingTransfer = true;
        Post(new { t = "knbSend", arg = new { op = "collect", from = own } });
    }

    // ---------- 🎄 Giáng Sinh (23/11 – 26/12/2026): mỗi 30 phút ghép / tặng Người Tuyết, nhận quà (agent.js gsFlow) ----------
    private DateTime _gsAt;
    private bool _gsPending;
    private string _gsStop = "";
    private static readonly DateTime GsEventEndUtc = new(2026, 12, 26, 17, 0, 0, DateTimeKind.Utc); // 27/12/2026 00:00 giờ VN

    private void SuperviseGs(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.GsOn || _gsStop.Length > 0) return;
        if (Screen != "game" || Away || Maintenance || EventRunning(now) || now - _screenSince < TimeSpan.FromSeconds(120)) return;
        if (_gsPending && now - _gsAt < TimeSpan.FromMinutes(2)) return;
        _gsPending = false;
        if (now - _gsAt < TimeSpan.FromMinutes(30)) return;
        _gsAt = now;
        _gsPending = true;
        // 30/11, bạn dặn: acc dưới cấp GsRedBelowLv (120) dùng KNB làm Người Tuyết Khăn Đỏ (20 triệu KN) để lên cấp sớm; từ
        // cấp đó trở lên không mua Khăn Choàng Đỏ nữa, chỉ Khăn Xanh (bằng lượng) để tiết kiệm KNB
        bool red = cfg.GsRedOn && Stats.Level is { } lv && lv < cfg.GsRedBelowLv;
        Post(new { t = "gs", arg = new { redKnb = red ? cfg.GsRedKnbDay : 0, goldKeep = (long)cfg.GsGoldKeepVan * 10000 } });
    }

    private void OnGsResult(JsonElement m, DateTime now)
    {
        _gsPending = false;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : 0;
        var r = Str(m, "r");
        var moc = m.TryGetProperty("moc", out var mv) && mv.ValueKind == JsonValueKind.Array ? string.Join(",", mv.EnumerateArray().Select(x => x.ToString())) : "";
        Log.Write($"[{Account.Id}] gs: {r} nt={Int("nt")} gg={Int("gg")} bo={Int("bo")} lm={Int("lm")} lang={Int("lang")} tặng={Int("giveNt")}/{Int("giveBo")}/{Int("giveLang")} mốc=[{moc}] hộp={Int("hop")} top={Int("top")} điểm={Int("pt")} đỏ-KNB={Int("redSpent")} | {Str(m, "q")}");
        if (r is "busy" or "boss-hk") { _gsAt = now - TimeSpan.FromMinutes(25); return; } // 5 phút nữa thử lại
        // Sự kiện đã hết hạn thật (hạn game gửi, hoặc quá 27/12/2026 nếu trang chưa đọc được hạn) → thôi tới lần khởi động sau.
        // Còn lại (vd. trang đang "Chưa kết nối máy chủ" nên game chưa nạp sự kiện, 23/11) → 30 phút nữa thử lại.
        if (r == "off")
        {
            long den = m.TryGetProperty("den", out var dv) && dv.ValueKind == JsonValueKind.Number ? (long)dv.GetDouble() : 0;
            var end = den > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(den).UtcDateTime : GsEventEndUtc;
            if (now.ToUniversalTime() > end) _gsStop = r;
            return;
        }
        if (r != "ok") return;                               // low-level / lỗi: 30 phút nữa
        var parts = new List<string>();
        if (Int("nt") > 0) parts.Add($"ghép {Int("nt")} Người Tuyết");
        if (Int("bo") > 0) parts.Add($"{Int("bo")} Khăn Xanh" + (Int("gg") > 0 ? $" (mua {Int("gg")} khăn, −{Int("gg") * 10} vạn)" : ""));
        if (Int("lang") > 0) parts.Add($"{Int("lang")} Khăn Đỏ" + (Int("lm") > 0 ? $" (mua {Int("lm")} khăn)" : ""));
        var give = new List<string>();
        if (Int("giveBo") > 0) give.Add($"{Int("giveBo")} Khăn Xanh");
        if (Int("giveLang") > 0) give.Add($"{Int("giveLang")} Khăn Đỏ");
        if (Int("giveNt") > 0) give.Add($"{Int("giveNt")} Người Tuyết");
        if (give.Count > 0) parts.Add("tặng " + string.Join(", ", give));
        if (moc.Length > 0) parts.Add($"nhận quà mốc {moc} điểm");
        if (Int("hop") > 0) parts.Add("nhận Hộp Quà Ông Già Noel");
        if (Int("top") > 0) parts.Add("nhận quà Bảng Giáng Sinh");
        if (parts.Count == 0) return;
        var text = $"🎄 Giáng Sinh: {string.Join(" · ", parts)} — {Int("pt")} điểm";
        Note(now, text, StatusLevel.Ok);
        GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "gs", "", Account.CharName ?? "", text) });
    }

    private void OnHoanResult(JsonElement m, DateTime now)
    {
        _hoanPending = false;
        var r = Str(m, "r");
        var used = Str(m, "used");
        Log.Write($"[{Account.Id}] hoan ({_hoanWhy}): {r} used={used} useful={Str(m, "useful")}");
        if (r is "busy" or "no-bag") return; // 20 giây nữa thử lại
        bool boss = _hoanWhy.StartsWith("Boss");
        if (boss) _hoanBossPending = false; else { _hoanTowerPending = false; _hoanTowerAt = now; }
        if (r != "ok" || used.Length == 0) return;
        var parts = used.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':'))
            .Select(p => $"{(GuildItemNames.TryGetValue(p[0], out var nm) ? nm : p[0])} ×{(p.Length > 1 ? p[1] : "?")}" + (p.Length > 2 ? $" (còn {p[2]})" : ""));
        var text = $"💊 Dùng Hoàn ({_hoanWhy}): {string.Join(", ", parts)}";
        Note(now, text, StatusLevel.Ok);
        GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "hoan", "", Account.CharName ?? "", text) });
    }
    private DateOnly _guildDoneDay;
    private DateTime _guildLastTry;
    private bool _guildPending;
    private int _guildFails;

    private void SuperviseGuild(DateTime now)
    {
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || Screen != "game" || Away) return;
        var items = new List<string>();
        if (cfg.GuildShop)
        {
            if (cfg.GuildLdt) items.Add("ldt");
            if (cfg.GuildPhucDuyen) items.Add("fdl1");
            if (cfg.GuildTtsp) items.Add("ttsp");
            if (cfg.GuildThbt) items.Add("thbt");
        }
        if (items.Count == 0 && !cfg.HoanOn && !cfg.GuildTbkToken && cfg.GuildDailyAmount <= 0 && !cfg.GuildFurnace && !cfg.GuildWeekAlert) return;
        var vn = now.ToUniversalTime().AddHours(7);
        if (_guildDoneDay == DateOnly.FromDateTime(vn) || vn.TimeOfDay < TimeSpan.FromMinutes(10)) return;
        if (_guildPending && now - _guildLastTry < TimeSpan.FromMinutes(3)) return;
        _guildPending = false;
        if (_ldtBuyingSince is not null || _teacherPending || _knbPending || EventRunning(now)
            || now - _screenSince < TimeSpan.FromSeconds(150) || now - _guildLastTry < TeacherRetryGap) return;
        _guildLastTry = now;
        _guildPending = true;
        Post(new
        {
            t = "guild",
            arg = new
            {
                items, donateCap = cfg.GuildShop ? cfg.GuildDonateCap : 0,
                dailyAmount = cfg.GuildDailyAmount, reserve = cfg.GuildDonateReserve,
                furnace = cfg.GuildFurnace, keep = GuildFurnaceKeep,
                hoan = cfg.HoanOn ? new { keep = cfg.HoanKeepPoints, stock = 60 } : null,
                tbkToken = cfg.GuildTbkToken ? new { keep = cfg.HoanKeepPoints } : null,
            },
        });
    }

    // 🔥 Lò Đốt Đồ: giữ lại (cất vào Rương) – bộ Động Sát May mắn đạt mức cao nhất, bộ Hồng Ảnh Kinh nghiệm đạt mức cao nhất
    private static readonly object[] GuildFurnaceKeep =
    {
        new { set = "Động Sát", attr = "lucky_v" },
        // Hồng Ảnh: trang giữ món % kinh nghiệm cao nhất mỗi loại trong túi (agent.js bestHongAnh), không theo luật này
    };
    private DateOnly _guildWeekAlertDay;

    private void OnGuildResult(JsonElement m, DateTime now)
    {
        _guildPending = false;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var r = Str(m, "r");
        var bought = Str(m, "bought");
        Log.Write($"[{Account.Id}] guild shop: {r} bought={bought} spent={Int("spent")} donated={Int("donated")} mails={Int("mails")} points={Int("points")}");
        if (r is "busy" or "boss-hk") return;
        var day = VnDate(now);
        if (r == "no-guild")
        {
            _guildDoneDay = day;
            Note(now, "🏯 Cửa hàng bang: acc chưa vào bang – bỏ qua hôm nay");
            return;
        }
        var parts = bought.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':'))
            .Select(p => $"{(p.Length > 1 ? p[1] : "?")} {(GuildItemNames.TryGetValue(p[0], out var n) ? n : p[0])}").ToList();
        if (parts.Count > 0 || Int("donated") > 0)
        {
            var text = parts.Count > 0 ? $"🏯 Cửa hàng bang: mua {string.Join(", ", parts)} (−{Int("spent")} điểm, còn {Int("points")})" : "🏯 Cửa hàng bang:";
            if (Int("donated") > 0) text += $" · góp {Int("donated")} vạn";
            if (Int("mails") > 0) text += $" · nhận {Int("mails")} thư";
            Note(now, text, StatusLevel.Ok);
        }
        OnGuildExtras(m, now);
        if (r == "ok")
        {
            _guildDoneDay = day;
            _guildFails = 0;
            return;
        }
        if (++_guildFails >= 3)
        {
            _guildDoneDay = day;
            _guildFails = 0;
            Raise("guild-shop", $"Cửa hàng bang: mua không được ({r}) – bỏ qua hôm nay");
        }
    }

    // Cống hiến hằng ngày, Lò Đốt Đồ, duyệt đơn, điều kiện tuần (thông báo vào nhật ký; thiếu điều kiện → cảnh báo)
    private void OnGuildExtras(JsonElement m, DateTime now)
    {
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        Log.Write($"[{Account.Id}] guild extras: daily={Int("daily")} red={Int("redOpened")} burned={Int("burned")} kept={Str(m, "kept")} stashed={Int("stashed")}"
            + $" burnedNames=[{Str(m, "burnedNames")}] spared=[{Str(m, "spared")}] stashedNames=[{Str(m, "stashedNames")}]");
        void ToGameLog(string text) => GameLogSink?.Invoke(Account.Id, new[] { new GameLog.Entry(now, "quest", "", Account.CharName ?? "", text) });
        if (Int("daily") > 0)
            Note(now, $"🏯 Cống hiến {Int("daily"):N0} vạn vào bang" + (Int("redOpened") > 0 ? $" (mở {Int("redOpened")} Hồng Bao)" : ""), StatusLevel.Ok);
        if (Int("burned") > 0)
        {
            var names = Str(m, "burnedNames");
            var text = $"🔥 Lò Đốt Đồ: góp {Int("burned")} món Hoàng Kim (+{Int("burnPts"):N0} cống hiến)" + (names.Length > 0 ? $": {names}" : "");
            Note(now, text, StatusLevel.Ok);
            ToGameLog(text);
        }
        if (Str(m, "spared").Length > 0) ToGameLog($"🔥 Lò Đốt Đồ không đốt: {Str(m, "spared")}");
        if (Str(m, "stashedNames").Length > 0)
        {
            var text = $"📦 Cất vào Rương (đồ quan trọng): {Str(m, "stashedNames")}";
            Note(now, text, StatusLevel.Ok);
            ToGameLog(text);
        }
        if (Str(m, "kept").Length > 0)
            Note(now, $"🔥 Giữ lại (max %): {Str(m, "kept")}" + (Int("stashed") > 0 ? $" · cất {Int("stashed")} món vào Rương" : " · chưa cất được vào Rương"), Int("stashed") > 0 ? StatusLevel.Ok : StatusLevel.Warn);

        if (!m.TryGetProperty("week", out var w) || w.ValueKind != JsonValueKind.Object) return;
        int W(string n) => w.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? (int)Math.Min(int.MaxValue, v.GetDouble()) : 0;
        string WS(string n) => w.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int points = W("points"), target = W("target"), active = W("active"), fund = W("fund"), level = Math.Max(1, W("cap"));
        int fee = 20000 * level;
        var exempt = w.TryGetProperty("exemptUntil", out var ex) && ex.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)ex.GetDouble()).UtcDateTime : DateTime.MinValue;
        var summary = $"🏯 Bang {WS("name")}: điểm tuần {points:N0}/{target:N0} · {active}/15 người vào game tuần này · quỹ {fund:N0}/{fee:N0} vạn";
        Note(now, summary);
        var cfg = SettingsProvider?.Invoke();
        if (cfg is null || !cfg.GuildWeekAlert) return;
        // Một acc báo là đủ (Bang Chủ / Phó / Trưởng Lão), tránh 3–4 acc cùng báo
        if (WS("role") is not ("chu" or "pho" or "lao")) return;
        if (WS("warning").Length > 0)
        {
            Raise("guild-week", $"Bang {WS("name")}: {WS("warning")} – tuần này không đạt nữa bang sẽ bị giải tán");
            return;
        }
        var vn = now.ToUniversalTime().AddHours(7);
        var nextMonday = vn.Date.AddDays(((int)DayOfWeek.Monday - (int)vn.DayOfWeek + 7) % 7 == 0 ? 7 : ((int)DayOfWeek.Monday - (int)vn.DayOfWeek + 7) % 7);
        bool weekend = vn.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        bool exemptThisWeek = exempt.AddHours(7) >= nextMonday;
        if (!weekend || exemptThisWeek || _guildWeekAlertDay == VnDate(now)) return;
        var lacks = new List<string>();
        if (points < target) lacks.Add($"điểm tuần còn thiếu {target - points:N0}");
        if (active < 15) lacks.Add($"mới {active}/15 người vào game trong tuần");
        if (fund < fee) lacks.Add($"quỹ thiếu {fee - fund:N0} vạn phí duy trì");
        if (lacks.Count == 0) return;
        _guildWeekAlertDay = VnDate(now);
        Raise("guild-week", $"Bang {WS("name")} chưa đủ điều kiện xét thứ Hai: {string.Join("; ", lacks)}");
    }

    private void OnBuffResult(JsonElement m, DateTime now)
    {
        _buffPending = false;
        var r = Str(m, "r");
        string used = Str(m, "used"), low = Str(m, "low"), failed = Str(m, "failed");
        if (used.Length + low.Length + failed.Length > 0 || r is not ("ok" or "busy" or "boss-hk"))
            Log.Write($"[{Account.Id}] buffs: {r} used={used} low={low} failed={failed}");
        // "qht:66" = món : số còn lại
        static IEnumerable<(string Key, string Count)> Items(string s) =>
            s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':')).Select(p => (p[0], p.Length > 1 ? p[1] : "?"));
        string Name(string k) => BuffNames.TryGetValue(k, out var n) ? n : k;
        foreach (var (k, left) in Items(used))
            Note(now, $"✨ Dùng 1 {Name(k)} (còn {left})", StatusLevel.Ok);
        var day = VnDate(now);
        foreach (var (k, left) in Items(low))
        {
            _buffPausedUntil[k] = now + BuffLowPause;
            if (_buffLowNoted.TryGetValue(k, out var d) && d == day) continue;
            _buffLowNoted[k] = day;
            Note(now, $"✨ {Name(k)}: còn {left}, chừa {BuffKeep} – không dùng thêm");
        }
        foreach (var k in failed.Split(',', StringSplitOptions.RemoveEmptyEntries))
            _buffPausedUntil[k] = now + TimeSpan.FromMinutes(30);
    }

    // ---------- Lưới an toàn: một bước kéo dài mà số lượt không đổi → bỏ qua bước đó ----------
    // Ví dụ game đổi chữ trên bảng (đi hết phó bản thì ghi "Hết lượt" chứ không phải "Vào 0/2") khiến app đọc sai
    // "còn lượt" mãi, giữ acc ở Phó Bản hàng giờ trong khi game đã cho nhân vật đứng luyện công.
    // Phó Bản: mỗi phó bản vài phút → 30 phút không giảm lượt = kẹt, bỏ tới hết ngày. Nhiệm Vụ: bỏ 60 phút.

    public static readonly TimeSpan StepStuckAfter = TimeSpan.FromMinutes(30);
    private (string Mode, string Counter, DateTime Since)? _stepWatch;

    private void WatchStepProgress(DateTime now)
    {
        if (!Account.AutoMode || ModeCode is not (ModeRules.Dungeon or ModeRules.Quest))
        {
            _stepWatch = null;
            return;
        }
        var counter = ModeCode == ModeRules.Dungeon ? PhoBan : DaTau;
        if (_stepWatch is not { } w || w.Mode != ModeCode || w.Counter != counter)
        {
            _stepWatch = (ModeCode, counter, now);
            return;
        }
        if (now - w.Since < StepStuckAfter || IsModeBlocked(w.Mode, now)) return;

        _stepWatch = null;
        var until = w.Mode == ModeRules.Dungeon ? NextVnMidnight(now) : now + ModeBlockDefault;
        _modeBlockedUntil[w.Mode] = until;
        Raise($"stuck-{w.Mode}", $"{ModeRules.Label(w.Mode)}: {StepStuckAfter.TotalMinutes:0} phút số lượt không đổi ({(counter.Length > 0 ? counter : "?")}) – " +
                                 $"bỏ qua tới {until:HH:mm}, vòng chạy tiếp");
    }

    // 0 giờ (giờ Việt Nam) hôm sau, theo giờ máy chạy app
    private static DateTime NextVnMidnight(DateTime now)
    {
        var until = DateTime.SpecifyKind(now.ToUniversalTime().AddHours(7).Date.AddDays(1).AddHours(-7), DateTimeKind.Utc).ToLocalTime();
        return until > now ? until : now + ModeBlockDefault;
    }

    // ---------- Bước Sát Thủ: ở Luyện Công, gọi từng con tới khi hết Lệnh Bài Sát Thủ ----------

    private static readonly TimeSpan AssassinSummonGap = TimeSpan.FromSeconds(20);
    private const int AssassinMaxFailures = 3;
    private bool _assassinPhase;
    private DateTime _lastSummonAt;
    private bool _summonPending;
    private int _summonFailures;

    // Lệnh Bài Sát Thủ đang có (đọc từ bảng Nhiệm vụ, "10/60" = có 10, đã hạ 60)
    public int AssassinTokens => ModeRules.TryFraction(Assassin, out var have, out _) ? have
        : int.TryParse(Assassin.Split('/')[0], out var h) ? h : 0;

    // Đang có truy sát (Sát Thủ hoặc Boss Hoàng Kim từ Lệnh Bài): trạng thái game "tên|%máu" hoặc góc nhiệm vụ theo dấu
    public bool AssassinActive => HuntName.Length > 0 || Tracker.Contains("Sát Thủ");
    public string HuntName { get; private set; } = "";
    public int? HuntHp { get; private set; }
    // % máu thấp nhất đã thấy của truy sát hiện tại và lúc nó giảm lần cuối (đánh mãi không giảm → quá trâu)
    private int? _huntBestHp;
    private DateTime _huntProgressAt;
    // Boss của truy sát đang ở bên cạnh (game đã cho xuất hiện); chưa xuất hiện từ lúc nào
    public bool HuntHere { get; private set; }
    private DateTime? _huntAbsentSince;
    private bool _huntAbsentNoted;
    private static readonly TimeSpan HuntGoRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HuntAbsentAlert = TimeSpan.FromMinutes(6);

    private void ApplyHunt(string hunt, DateTime now)
    {
        var parts = hunt.Split('|');
        var name = hunt.Length > 0 ? parts[0] : "";
        int? hp = parts.Length > 1 && int.TryParse(parts[1], out var h) ? h : null;
        bool here = parts.Length > 2 && parts[2] == "1";
        if (name != HuntName)
        {
            if (name.Length > 0) Note(now, $"🗡 Truy sát: {name}" + (hp is { } p0 ? $" (còn {p0}% máu) – đi đánh tiếp" : ""));
            else if (HuntName.Length > 0) Note(now, $"🗡 Xong truy sát: {HuntName}", StatusLevel.Ok);
            HuntName = name;
            _huntBestHp = hp;
            _huntProgressAt = now;
            _assassinStuckNoted = _huntAbsentNoted = false;
            _huntAbsentSince = null;
        }
        HuntHp = hp;
        if (hp is { } v && (_huntBestHp is null || v < _huntBestHp)) { _huntBestHp = v; _huntProgressAt = now; }
        // "15 phút máu không giảm" chỉ tính lúc boss thật sự ở bên cạnh; chưa xuất hiện là chuyện khác (bấm "Đến chỗ" lại)
        if (name.Length == 0) { HuntHere = false; _huntAbsentSince = null; return; }
        if (!here) { _huntProgressAt = now; _huntAbsentSince ??= now; }
        else if (!HuntHere) { _huntAbsentSince = null; _huntAbsentNoted = false; }
        HuntHere = here;
    }

    // Nhiệm vụ Sát Thủ đang mở mà nhân vật không tự tới (vd. sau khi đăng nhập lại) → bấm "Đi đến" vài phút một lần.
    // Quá AssassinStuckAfter vẫn chưa hạ → thôi chờ, cho vòng chạy tiếp (boss vẫn được game giữ lại).
    private static readonly TimeSpan AssassinGoFirst = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AssassinGoEvery = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AssassinStuckAfter = TimeSpan.FromMinutes(15);
    private DateTime? _assassinActiveSince;
    private DateTime _lastGoAt;
    private bool _assassinStuckNoted;

    private bool AssassinStuck(DateTime now) => HuntName.Length > 0
        ? now - _huntProgressAt > AssassinStuckAfter
        : _assassinActiveSince is { } since && now - since > AssassinStuckAfter;

    private void SuperviseAssassinGo(DateTime now)
    {
        if (!AssassinActive) { _assassinActiveSince = null; _assassinStuckNoted = false; _huntLevelGate = 0; return; }
        if (HuntGated) { _assassinPhase = false; return; } // chưa đủ cấp vào bản đồ boss: không bấm, cày tiếp
        _assassinActiveSince ??= now;
        if (!Account.AutoMode || Screen != "game") return;
        if (AssassinStuck(now))
        {
            if (_assassinStuckNoted) return;
            _assassinStuckNoted = true;
            _assassinPhase = false;
            _modeBlockedUntil[ModeRules.Assassin] = now + ModeBlockDefault;
            Raise("assassin-stuck", $"{(HuntName.Length > 0 ? HuntName : "Sát Thủ")}: {AssassinStuckAfter.TotalMinutes:0} phút máu không giảm"
                + (HuntHp is { } hp ? $" (còn {hp}%)" : "") + " – quá trâu cho 1 người, nghỉ 60 phút rồi đánh tiếp (không bỏ truy sát)");
            return;
        }
        // Truy sát dở mà đang ở tháp / Nhiệm Vụ: ra Luyện Công trước (game không cho đi từ tháp / phó bản)
        if (HuntName.Length > 0 && ModeCode != ModeRules.Farm && !IsModeBlocked(ModeRules.Assassin, now))
        {
            if (ModeCode == ModeRules.Dungeon || now - _lastAutoModeCmd < TimeSpan.FromSeconds(60)) return;
            _assassinPhase = true;
            _pendingAutoMode = ModeRules.Farm;
            _lastAutoModeCmd = now;
            Log.Write($"[{Account.Id}] hunt pending ({HuntName}) → farm");
            RunCommand("mode", ModeRules.Farm);
            return;
        }
        // Boss chưa xuất hiện: bấm "Đến chỗ" lại mỗi phút. Game (v1041h5.43) lần bấm đầu chỉ đổi bản đồ; boss chỉ ra
        // khi bãi luyện công khớp đúng tầng / bản đồ của boss, bấm lại lúc đã ở trong bản đồ thì game chỉnh cho khớp.
        var absent = HuntName.Length > 0 && !HuntHere;
        if (absent && _huntAbsentSince is { } gone && now - gone > HuntAbsentAlert && !_huntAbsentNoted)
        {
            _huntAbsentNoted = true;
            Raise("hunt-absent", $"{HuntName}: đã bấm \"Đến chỗ\" nhiều lần trong {HuntAbsentAlert.TotalMinutes:0} phút mà boss không xuất hiện"
                + " – vẫn bấm tiếp (không bỏ truy sát); nếu kéo dài hãy ▶ Chơi acc này xem tận mắt");
        }
        var every = absent ? HuntGoRetry : AssassinGoEvery;
        if (now - _assassinActiveSince < AssassinGoFirst || now - _lastGoAt < every) return;
        _lastGoAt = now;
        RunCommand("assassinGo");
    }

    private void SuperviseAssassin(DateTime now)
    {
        SuperviseAssassinGo(now);
        if (!_assassinPhase || !Account.AutoMode || Screen != "game" || ModeCode != ModeRules.Farm) return;
        if (_summonPending || AssassinActive || AssassinTokens <= 0 || now - _lastSummonAt < AssassinSummonGap) return;
        _lastSummonAt = now;
        _summonPending = true;
        RunCommand("assassin");
    }

    private void OnAssassinResult(string result, DateTime now)
    {
        _summonPending = false;
        _lastSummonAt = now;
        Log.Write($"[{Account.Id}] assassin summon: {result}");
        switch (result)
        {
            case var r when r == "ok" || r.StartsWith("ok-nogo"):
                // ok-nogo: gọi được nhưng không thấy nút "Đi đến" (log ghi chữ các nút để sửa) → SuperviseAssassinGo thử lại
                _summonFailures = 0;
                Note(now, $"🗡 Gọi Sát Thủ (còn {Math.Max(0, AssassinTokens - 1)} lệnh bài)");
                SetStatus("🗡 Đang đánh Sát Thủ", StatusLevel.Ok);
                break;
            case "already" or "busy":
                break; // đang đánh / đang mở bảng → lần sau
            case "no-token":
                Assassin = "0/" + (Assassin.Split('/').ElementAtOrDefault(1) ?? "?");
                break;
            case "need-farm":
                RunCommand("mode", ModeRules.Farm);
                break;
            case "no-tier" or "no-tab":
                // Vừa chuyển sinh, chưa tới cấp Sát Thủ thấp nhất (nút cấp nào cũng mờ): không phải lỗi → bỏ qua 3 giờ, không báo
                _summonFailures = 0;
                _modeBlockedUntil[ModeRules.Assassin] = now + TimeSpan.FromHours(3);
                _assassinPhase = false;
                break;
            default:
                if (++_summonFailures >= AssassinMaxFailures)
                {
                    _summonFailures = 0;
                    _modeBlockedUntil[ModeRules.Assassin] = now + ModeBlockDefault;
                    _assassinPhase = false;
                    Raise("assassin-fail", $"Gọi Sát Thủ không được {AssassinMaxFailures} lần ({result}) – tạm bỏ qua 60 phút");
                }
                break;
        }
    }

    // ---------- Đi thuyền (3 chuyến / ngày) và Boss tuần (3 lượt / tuần): ở Luyện Công, bấm nút trong bảng Nhiệm vụ ----------
    // Đang Leo Tháp thì game làm mờ cả hai nút → luật chuyển về Luyện Công trước. Bấm xong game tự đưa nhân vật đi
    // và trừ lượt ngay lúc bắt đầu. Từ lúc bấm, app luôn đứng yên đủ một lượt (EventRunning) dù trang trả lời thế nào,
    // không bấm dồn. Thành công = số lượt giảm hoặc kênh Hệ thống báo phần thưởng; hết giờ chờ mà không thấy dấu hiệu
    // nào thì tính là hỏng, hỏng EventMaxFailures lần liền thì bỏ qua (thuyền: tới hết ngày; Boss tuần: 60 phút).

    private static readonly TimeSpan BoatRunTime = TimeSpan.FromMinutes(5);     // chuyến 4 phút + chuyển bản đồ
    private static readonly TimeSpan WeekBossRunTime = TimeSpan.FromMinutes(2); // lượt 75 giây
    private static readonly TimeSpan EventCheckGrace = TimeSpan.FromMinutes(2); // chờ trang đọc lại bảng Nhiệm vụ (mỗi 60 giây)
    private static readonly TimeSpan EventCmdGap = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan EventBossHkMargin = TimeSpan.FromMinutes(5); // không bắt đầu ngay trước giờ Boss Hoàng Kim
    private static readonly TimeSpan WeekClaimGap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EventResultTimeout = TimeSpan.FromMinutes(1);
    private const int EventMaxFailures = 3;
    private string? _eventPhase;
    private bool _eventPending;
    private DateTime _eventBusyUntil, _lastEventCmdAt, _lastClaimAt;
    private (string Mode, int LeftBefore)? _eventCheck; // đã bấm, đang chờ lượt đó xong
    private bool _eventDone;                           // lượt đang chờ đã có dấu hiệu thành công
    private int _eventFailures;

    private bool EventRunning(DateTime now) => now < _eventBusyUntil;

    private bool EventTooCloseToBossHk(string mode, DateTime now) =>
        mode is ModeRules.Boat or ModeRules.WeekBoss && BossHkSchedule(now + EventBossHkMargin);

    private static string EventIcon(string mode) => mode == ModeRules.Boat ? "⛵" : "👹";

    private int EventLeft(string mode) => mode == ModeRules.Boat ? BoatLeft : WeekBossLeft;

    // Trả về true nếu đổi
    private bool ApplyEvents(string boat, string weekBoss, DateTime now)
    {
        bool changed = false;
        if (boat.Length > 0 && boat != Boat)
        {
            if (Boat.Length > 0) Log.Write($"[{Account.Id}] boat {Boat} -> {boat}");
            Boat = boat;
            changed = true;
        }
        if (weekBoss.Length > 0 && weekBoss != WeekBoss)
        {
            if (WeekBoss.Length > 0) Log.Write($"[{Account.Id}] week boss {WeekBoss} -> {weekBoss}");
            WeekBoss = weekBoss;
            changed = true;
        }
        if (_eventCheck is { } chk && !_eventDone && EventLeft(chk.Mode) < chk.LeftBefore)
            EventSucceeded(chk.Mode, now);
        return changed;
    }

    // Kênh Hệ thống báo phần thưởng sau chuyến thuyền / lượt Boss tuần
    private void OnEventReward(string kind, string text, DateTime now)
    {
        var mode = kind == "boat" ? ModeRules.Boat : ModeRules.WeekBoss;
        Note(now, $"🎁 {text}", StatusLevel.Ok);
        if (_eventCheck?.Mode == mode && !_eventDone) EventSucceeded(mode, now);
    }

    private void EventSucceeded(string mode, DateTime now)
    {
        _eventDone = true;
        _eventFailures = 0;
        Note(now, $"{EventIcon(mode)} {ModeRules.Label(mode)}: đã tính 1 lượt (còn {EventLeft(mode)})", StatusLevel.Ok);
    }

    private void SuperviseEvents(DateTime now)
    {
        if (!Account.AutoMode || Screen != "game") return;

        // Trang không trả lời lệnh (tải lại giữa chừng…): vẫn chờ hết lượt như đã bấm, số lượt sẽ cho biết kết quả
        if (_eventPending && now - _lastEventCmdAt > EventResultTimeout) _eventPending = false;
        if (_eventPending) return;

        // Lượt đã thành công: chờ hết thời gian của lượt rồi mới sang lượt sau.
        // Chưa thấy dấu hiệu thành công: chờ thêm cho trang đọc lại số lượt, vẫn không có thì tính là hỏng.
        if (_eventCheck is { } chk && (_eventDone ? !EventRunning(now) : now > _eventBusyUntil + EventCheckGrace))
        {
            _eventCheck = null;
            if (!_eventDone) EventFailed(chk.Mode, "số lượt không giảm – gục ngã hoặc hết giờ", now);
            _eventDone = false;
        }
        if (EventRunning(now) || _eventCheck is not null) return;

        // Rương tuần: chỉ nhận khi đã đánh hết 3 lượt (nút sáng từ lượt đầu, nhận sớm thì theo hạng lúc đó)
        var cfg = SettingsProvider?.Invoke() ?? new AppSettings();
        if (cfg.AutoModeWeekBoss && WeekClaimable && WeekBossLeft == 0 && now - _lastClaimAt > WeekClaimGap)
        {
            _lastClaimAt = _lastEventCmdAt = now;
            _eventPending = true;
            RunCommand("weekClaim");
            return;
        }

        if (_eventPhase is not { } phase || ModeCode != ModeRules.Farm || now - _lastEventCmdAt < EventCmdGap) return;
        if (EventTooCloseToBossHk(phase, now) || EventLeft(phase) <= 0) return;
        _lastEventCmdAt = now;
        _eventPending = true;
        _eventCheck = (phase, EventLeft(phase));
        _eventDone = false;
        // Tính giờ từ lúc bấm (không đợi trang trả lời) → không bao giờ bấm lượt sau khi lượt này chưa hết
        _eventBusyUntil = now + (phase == ModeRules.Boat ? BoatRunTime : WeekBossRunTime);
        RunCommand(phase == ModeRules.Boat ? "boat" : "weekBoss");
    }

    private void OnEventResult(string name, string result, DateTime now)
    {
        _eventPending = false;
        Log.Write($"[{Account.Id}] {name}: {result}");
        if (name == "weekClaim")
        {
            if (result.StartsWith("ok"))
            {
                WeekBoss = WeekBoss.Replace(" claim", "");
                Note(now, "🎁 Nhận rương Boss tuần", StatusLevel.Ok);
            }
            return;
        }

        var mode = name == "boat" ? ModeRules.Boat : ModeRules.WeekBoss;
        if (result.StartsWith("ok"))
        {
            Note(now, mode == ModeRules.Boat ? "⛵ Lên thuyền" : "👹 Khiêu chiến Boss tuần", StatusLevel.Ok);
            SetStatus(mode == ModeRules.Boat ? "⛵ Đang đi thuyền" : "👹 Đang đánh Boss tuần", StatusLevel.Ok);
            return;
        }
        // Bảng không có nút "Lên thuyền": nhân vật đang ở trên thuyền → cứ chờ như đã bấm.
        // Lỗi khác sau khi bấm: chờ hết lượt, số lượt sẽ cho biết có đi được không.
        if (result == "no-button" || result.StartsWith("error")) return;

        // Chưa bấm được gì: huỷ thời gian chờ
        _eventCheck = null;
        _eventBusyUntil = now;
        if (result is "busy" or "boss-hk" or "not-ready") return; // đang mở bảng / giờ Boss HK → lần sau
        EventFailed(mode, result, now); // nút mờ, không có tab…
    }

    private void EventFailed(string mode, string why, DateTime now)
    {
        var label = ModeRules.Label(mode);
        if (++_eventFailures < EventMaxFailures)
        {
            Note(now, $"{EventIcon(mode)} {label} không thành ({why}) – thử lại", StatusLevel.Warn);
            return;
        }
        _eventFailures = 0;
        _eventPhase = null;
        // Thuyền: tới 0 giờ (giờ Việt Nam) hôm sau; Boss tuần: 60 phút
        var until = mode == ModeRules.Boat ? NextVnMidnight(now) : now + ModeBlockDefault;
        _modeBlockedUntil[mode] = until;
        Note(now, $"{EventIcon(mode)} {label} hỏng {EventMaxFailures} lần liền ({why}) – bỏ qua tới {until:HH:mm}", StatusLevel.Warn);
    }

    // ---------- Nhiệm Vụ: mua Lệnh Bài Dã Tẩu trước rồi mới vào ----------

    // Số lệnh bài cần mua để hôm nay dùng hết lượt lệnh bài: (tối đa dùng − đã dùng) − đang có.
    // Chưa đọc được số liệu → 100 (trang tự giới hạn theo số còn mua được hôm nay).
    public int TokensWanted()
    {
        if (!ModeRules.TryFraction(LdtUsed, out var used, out var usedMax) || !int.TryParse(LdtHave, out var have))
            return LdtDailyBuyMax;
        return Math.Clamp(usedMax - used - have, 0, LdtDailyBuyMax);
    }

    private bool BoughtFullToday => ModeRules.TryFraction(LdtBuy, out var bought, out var max) && bought >= max;

    // Bạn bấm Nhiệm Vụ: luôn kiểm tra và mua nếu còn thiếu. Luật 🔁: chỉ thử mua một lần mỗi ngày.
    private void StartQuest(DateTime now, bool byYou)
    {
        var want = BoughtFullToday ? 0 : TokensWanted();
        bool tried = _ldtTriedDay == now.Date;
        // Bạn bấm: luôn chạy lượt chuẩn bị (nhận quà + mua nếu thiếu). Luật 🔁: chỉ khi cần mua và hôm nay chưa thử.
        if (Screen != "game" || (!byYou && (want <= 0 || tried)))
        {
            RunCommand("mode", ModeRules.Quest);
            return;
        }
        if (want > 0) _ldtTriedDay = now.Date;
        _ldtBuyingSince = now;
        _questByRule = !byYou;
        Log.Write($"[{Account.Id}] quest prep: gifts + buy {want} Dã Tẩu tokens");
        SetStatus(want > 0 ? $"🛒 Nhận quà, mua {want} lệnh bài…" : "🎁 Đang nhận quà…", StatusLevel.Warn);
        Post(new { t = "buyLdt", arg = new { want, keepKnb = 0 } });
    }

    private void OnLdtResult(JsonElement m, DateTime now)
    {
        _ldtBuyingSince = null;
        int Int(string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        var r = Str(m, "r");
        int bought = Int("bought"), spent = Int("spent"), converted = Int("converted"), opened = Int("opened"), gained = Int("gained"), left = Int("left");
        if (Str(m, "boughtToday") is { Length: > 0 } bt) LdtBuy = bt;
        if (m.TryGetProperty("have", out var hv) && hv.ValueKind == JsonValueKind.Number) LdtHave = hv.GetInt32().ToString();
        Log.Write($"[{Account.Id}] buy tokens: {r} bought={bought} spent={spent} converted={converted} opened={opened} gained={gained} left={left}");

        var parts = new List<string>();
        if (opened > 0) parts.Add($"mở {opened} Đại Hồng Bao (+{gained} KNB)");
        if (converted > 0) parts.Add($"đổi {converted} KNB → KNB khóa");
        var extra = parts.Count > 0 ? " · " + string.Join(" · ", parts) : "";
        if (bought > 0) Note(now, $"🛒 Mua {bought} lệnh bài Dã Tẩu (−{spent} KNB khóa){extra}", StatusLevel.Ok);
        switch (r)
        {
            case "ok": break;
            case "short": Raise("ldt-short", $"Chỉ mua được {bought} lệnh bài, còn thiếu {left} – hết KNB và Đại Hồng Bao"); break;
            case "busy": Note(now, "🛒 Chưa mua được lệnh bài: đang mở bảng trong game, sẽ thử lại lần bấm Nhiệm Vụ / Auto sau"); _ldtTriedDay = null; break;
            // "Kẹt" = bấm mua mà game không bán thêm (acc mới, thiếu KNB khóa, hay hết suất trong ngày dù bảng còn ghi thiếu –
            // gặp cả ở acc cấp cao, 26–30/11). Không phải lỗi giao diện: hôm nay thôi, chỉ ghi log, không báo.
            case "stuck": Log.Write($"[{Account.Id}] buy tokens: stuck – thôi hôm nay, không báo"); break;
            default: Raise("ldt-error", $"Mua lệnh bài bị lỗi ({r}), đã mua {bought}"); break;
        }
        InfoChanged?.Invoke();
        GoQuest(now);
    }

    private void GoQuest(DateTime now)
    {
        if (_questByRule)
        {
            _pendingAutoMode = ModeRules.Quest;
            _lastAutoModeCmd = now;
        }
        else
        {
            _userModeAt = now;
        }
        RunCommand("mode", ModeRules.Quest);
    }

    // ---------- Kéo quái (chỉ khi Leo Tháp, acc có bật 🏃) ----------

    // Thông số kéo quái của acc này: riêng của acc (nếu đặt) hoặc cài đặt chung
    public (string Direction, int Distance, int Interval, int FleeHp) KiteParams(AppSettings s) => (
        Account.KiteDirection ?? s.KiteDirection, Account.KiteDistance ?? s.KiteDistance,
        Account.KiteInterval ?? s.KiteIntervalSeconds, Account.KiteFleeHp ?? s.KiteFleeHp);

    private string _kiteCfgSent = "";
    private DateTime _kiteCfgAt;

    private void SuperviseKite(DateTime now)
    {
        if (SettingsProvider?.Invoke() is not { } s) return;
        var (dir, dist, interval, flee) = KiteParams(s);
        var crowd = Account.KiteCrowd ?? s.KiteCrowd;
        var pauseMs = Account.KitePauseMs ?? s.KitePauseMs;
        // Kiểu "Hàng dọc": trang tự chạy theo vị trí thật (agent.js kiteTick); app chỉ gửi cấu hình khi đổi / 30 giây một lần
        // Gửi sẵn cả khi chưa ở tháp (trang tự chỉ né trong tháp): trước đây chờ app thấy chế độ Leo Tháp mới bật → 2–3 giây
        // đầu mỗi lần vào tháp không né, đúng lúc quái mọc (12/11: các lần chết ngay sau khi vào lại tháp)
        bool lineOn = dir == KiteDirections.Line && Account.Kite && Screen == "game";
        var cfg = lineOn ? $"{dist}|{pauseMs}ms|{flee}|>{crowd}" : "off";
        if (cfg != _kiteCfgSent || (lineOn && now - _kiteCfgAt > TimeSpan.FromSeconds(30)))
        {
            if (cfg != _kiteCfgSent) Log.Write($"[{Account.Id}] kite line: {cfg}");
            _kiteCfgSent = cfg;
            _kiteCfgAt = now;
            Post(new { t = "kiteCfg", arg = lineOn ? new { on = true, step = dist, pauseMs, crowd, near = 400, fleeHp = flee, span = 700, margin = 260 } : null });
            if (lineOn) SetStatus("🏃 Kéo quái: hàng dọc giữa phòng", StatusLevel.Ok);
        }
        if (dir == KiteDirections.Line) return;

        if (!Account.Kite || Screen != "game" || ModeCode != "tower") return;
        if (now - _lastKiteAt < TimeSpan.FromSeconds(interval)) return;

        _lastKiteAt = now;
        var (dx, dy) = KiteDirections.Offset(dir, dist, _kiteStep);
        if (dir == KiteDirections.Square)
        {
            // Hình vuông theo minimap: trang tự quyết định đã tới góc chưa (xem OnKiteResult)
            RunCommand("kite", new { mode = "square", side = dist, step = _kiteStep, dx, dy });
        }
        else
        {
            _kiteStep++;
            RunCommand("kite", new { mode = "relative", dx, dy });
        }
    }

    private void OnKiteResult(string result)
    {
        // Chỉ ghi log khi kết quả đổi, không ghi mỗi lần kéo
        if (result != _lastKiteResult) Log.Write($"[{Account.Id}] kite: {result}");
        _lastKiteResult = result;

        // Hình vuông: tới góc rồi → góc kế tiếp; nhắm 3 lần chưa tới (bị Auto kéo đi) → bỏ qua góc đó
        if (result == "ok-next" || result == "ok-rel") { _kiteStep++; _kiteTries = 0; }
        else if (result == "ok" && ++_kiteTries >= 3) { _kiteStep++; _kiteTries = 0; }

        switch (result)
        {
            case "ok" or "ok-next": SetStatus("🏃 Đang kéo quái", StatusLevel.Ok); break;
            case "ok-rel": SetStatus("🏃 Kéo quái (không đọc được minimap)", StatusLevel.Warn); break;
            case "manual": SetStatus("Kéo quái tạm dừng: Auto đang tắt", StatusLevel.Warn); break;
            case "not-tower": break; // vừa rời tháp, lần sau bộ giám sát tự bỏ qua
            case "busy": break;      // đang mở bảng hoặc đang chạy dở, đợi lần sau
            default: SetStatus($"Kéo quái lỗi ({result})", StatusLevel.Error); break;
        }
    }

    // Phần thưởng tháp (kênh Hệ thống của game): chỉ ghi log mốc 100 tầng, và mọi lần có đồ Hoàng Kim. Không thông báo.
    private void OnTowerReward(int floor, string reward, DateTime now)
    {
        if (reward.Length == 0) return;
        bool milestone = floor > 0 && floor % 100 == 0, golden = reward.Contains("Hoàng Kim");
        // Dòng nhặt đồ Hoàng Kim không ghi tầng → lấy tầng đang đứng (nếu đang trong tháp)
        if (floor <= 0 && golden)
        {
            Log.Write($"[{Account.Id}] golden item: {reward}");
            Note(now, TowerFloor is { } f ? $"👑 {reward} (tháp tầng {f})" : $"👑 {reward}", StatusLevel.Ok);
            return;
        }
        if (!milestone && !golden) return;
        Log.Write($"[{Account.Id}] tower reward {floor}: {reward}");
        Note(now, golden ? $"👑 Tháp tầng {floor}: {reward}" : $"🏆 Mốc tháp {floor}: {reward}", StatusLevel.Ok);
    }

    // ---------- Tiện ích ----------

    // Báo vấn đề cho trung tâm cảnh báo và ghi vào nhật ký hoạt động
    private void Raise(string key, string message)
    {
        var now = _lastNow == default ? DateTime.Now : _lastNow;
        Note(now, "⚠ " + message, StatusLevel.Warn);
        // Ghi vào báo cáo cuối ngày (bỏ qua cảnh báo thường gặp, không phải việc hỏng)
        if (key is not ("idle" or "bag" or "kicked" or "login-net"))
        {
            if (_problemsDay != VnDate(now)) { _problemsToday.Clear(); _problemsDay = VnDate(now); }
            _problemsToday.Add(Shorten(message, 70) ?? message);
        }
        Problem?.Invoke(key, message);
    }

    // ---------- Không đọc được số liệu từ game ----------
    // Trang thấy bảng nhưng chữ không đúng mẫu (game vừa đổi giao diện…). Báo một lần mỗi ngày cho mỗi loại,
    // ghi đoạn chữ vào log để sửa. Bước liên quan tự bỏ qua (số liệu "chưa biết" thì luật không chọn bước đó).

    private static readonly Dictionary<string, string> UnreadableLabels = new()
    {
        ["knb"] = "số KNB", ["daTau"] = "số Dã Tẩu", ["dungeons"] = "số lượt Phó bản", ["boat"] = "số chuyến thuyền",
        ["weekBoss"] = "số lượt Boss tuần", ["assassin"] = "số Lệnh Bài Sát Thủ", ["shop"] = "Kỳ Trân Các (lệnh bài Dã Tẩu)",
        ["teacher"] = "bảng sự kiện Tri Ân Nhà Giáo",
    };
    private readonly Dictionary<string, DateOnly> _unreadableNoted = new();

    private void OnUnreadable(string what, string sample, DateTime now)
    {
        Log.Write($"[{Account.Id}] unreadable {what}: {sample}");
        var day = VnDate(now);
        if (_unreadableNoted.TryGetValue(what, out var d) && d == day) return;
        _unreadableNoted[what] = day;
        var label = UnreadableLabels.GetValueOrDefault(what, what);
        Raise($"unreadable-{what}", $"Không đọc được {label} từ game – có thể game vừa đổi giao diện; bước liên quan tạm bỏ qua");
    }

    // ---------- Báo cáo cuối ngày (23:55 giờ Việt Nam, trước khi game đặt lại lượt) ----------

    private static readonly TimeSpan SummaryAt = new(23, 55, 0);
    private readonly List<string> _problemsToday = new();
    private DateOnly _problemsDay, _summaryDay, _floorDay;
    private int? _dayStartFloor;

    private static DateOnly VnDate(DateTime now) => DateOnly.FromDateTime(now.ToUniversalTime().AddHours(7));

    private void SuperviseDailySummary(DateTime now)
    {
        var vn = now.ToUniversalTime().AddHours(7);
        var day = DateOnly.FromDateTime(vn);
        if (TowerFloor is { } f && _floorDay != day) { _floorDay = day; _dayStartFloor = f; }
        if (Screen != "game" || vn.TimeOfDay < SummaryAt || _summaryDay == day) return;
        _summaryDay = day;
        Note(now, DailySummary(day), _problemsDay == day && _problemsToday.Count > 0 ? StatusLevel.Warn : StatusLevel.Ok);
    }

    // "📋 Tổng kết 28/10: Dã Tẩu 200/200 ✅ · Lệnh bài mua 100/100 ✅ · Phó bản 0/12 ✅ · Thuyền 0/3 ✅ · … · Tháp +85 tầng · 1 lỗi: …"
    public string DailySummary(DateOnly day)
    {
        string Mark(bool ok) => ok ? "✅" : "❌";
        var parts = new List<string>();
        if (ModeRules.TryFraction(DaTau, out var dtDone, out var dtMax)) parts.Add($"Dã Tẩu {dtDone}/{dtMax} {Mark(dtDone >= dtMax)}");
        if (ModeRules.TryFraction(LdtBuy, out var bought, out var buyMax)) parts.Add($"Lệnh bài mua {bought}/{buyMax} {Mark(bought >= buyMax)}");
        if (ModeRules.TryFraction(PhoBan, out var dgLeft, out _)) parts.Add($"Phó bản còn {dgLeft} {Mark(dgLeft == 0)}");
        if (Boat.Length > 0) parts.Add($"Thuyền còn {BoatLeft} {Mark(BoatLeft == 0)}");
        if (WeekBoss.Length > 0) parts.Add($"Boss tuần còn {WeekBossLeft}");
        if (Assassin.Length > 0) parts.Add($"LB Sát Thủ còn {AssassinTokens}");
        if (TowerFloor is { } floor && _dayStartFloor is { } start && floor > start) parts.Add($"Tháp +{floor - start} tầng (tới {floor})");
        var problems = _problemsDay == day ? _problemsToday.Distinct().ToList() : new List<string>();
        if (problems.Count > 0) parts.Add($"{problems.Count} lỗi: {string.Join("; ", problems.Take(3))}");
        return $"📋 Tổng kết {day.ToString("dd'/'MM")}: " + (parts.Count > 0 ? string.Join(" · ", parts) : "chưa đọc được số liệu");
    }

    private void SetStatus(string text, StatusLevel level)
    {
        StatusText = text;
        StatusLevel = level;
        StatusChanged?.Invoke();
    }

    // Trường chữ trong tin trạng thái; thiếu (trang chạy bản script cũ) thì coi là rỗng
    private static string Raw(JsonElement s, string name) => s.TryGetProperty(name, out var v) ? v.ToString() : "";
    private static string Str(JsonElement s, string name) =>
        s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Shorten(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";
}
