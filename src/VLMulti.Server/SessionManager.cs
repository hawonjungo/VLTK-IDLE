using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using VLMulti.Core;
using VLMulti.Core.Accounts;
using VLMulti.Core.Alerts;
using VLMulti.Core.GameData;
using VLMulti.Core.Sessions;
using VLMulti.Core.Settings;

namespace VLMulti.Server;

// Toàn bộ bản Server: trình duyệt, các acc, bộ giám sát, cảnh báo, cài đặt.
// Thứ tự khoá: GameSession.Gate rồi mới tới _gate (sự kiện của acc chạy trong Gate và gọi vào đây).
public sealed class SessionManager : IAsyncDisposable
{
    private static readonly TimeSpan SaveStateEvery = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly ServerOptions _options;
    private readonly AppSettings _settings;
    private readonly CredentialStore _credentials;
    private readonly AlertCenter _alerts = new(TimeSpan.FromMinutes(10));
    private readonly Dictionary<string, GameSession> _sessions = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1); // bật/tắt acc lần lượt
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private string _initScript = "";
    private bool _settingsDirty;
    private DateTime _lastStateSave;
    // Xem trực tiếp: chỉ một acc mỗi lúc. Mở acc khác thì phiên đang xem bị dừng.
    private readonly SemaphoreSlim _liveLock = new(1, 1);
    private CancellationTokenSource? _liveCts;
    private string? _liveId;
    private CancellationTokenSource? _loopCts;
    private Task? _loop;
    // 🐴 Mã Trường: quét / chuyển ngựa giữa các acc (chỉ khi bạn bấm)
    private readonly HorseCoordinator _horses = new();

    public SessionManager(ServerOptions options)
    {
        _options = options;
        _settings = SettingsStore.Load(AppPaths.SettingsFile);
        _credentials = new CredentialStore(AppPaths.CredentialsFile, new AesKeyFileProtector(Path.Combine(AppPaths.DataDir, "secret.key")));
        _alerts.Raised += a => Log.Write($"ALERT [{a.AccountId}] {a.Message}");
    }

    public ServerOptions Options => _options;

    public async Task StartAsync()
    {
        _playwright = await Playwright.CreateAsync();
        // Gỡ lỗi: đặt biến môi trường VLMULTI_DEBUG_PORT (ví dụ 9333) để xem trang game qua DevTools (chỉ máy này truy cập)
        var debugArgs = int.TryParse(Environment.GetEnvironmentVariable("VLMULTI_DEBUG_PORT"), out var debugPort)
            ? new[] { $"--remote-debugging-port={debugPort}", "--remote-debugging-address=127.0.0.1" }
            : Array.Empty<string>();
        _browser = await _playwright.Chromium.LaunchAsync(new() { Headless = _options.Headless, Args = debugArgs });
        _initScript = ServerScripts.Build(_options.MaxFps);
        Log.Write($"server started: {_options.ViewportWidth}x{_options.ViewportHeight}, fps {_options.MaxFps}");

        if (_options.Paused) Log.Write("server paused: game sessions not started");
        else
            foreach (var acc in _settings.Accounts.Where(a => a.Enabled && !IsPlaying(a.Id)))
                await StartSessionAsync(acc, TimeSpan.FromSeconds(Sessions.Count * 6));

        _loopCts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_loopCts.Token));
    }

    private List<GameSession> Sessions
    {
        get { lock (_gate) return _sessions.Values.ToList(); }
    }

    private async Task StartSessionAsync(AccountSlot acc, TimeSpan loginStagger)
    {
        var session = new GameSession(acc, _options);
        var c = session.Controller;
        c.AutoRecover = _settings.AutoRecover;
        c.IdleAlertAfter = TimeSpan.FromMinutes(_settings.IdleAlertMinutes);
        c.LoginStagger = loginStagger;
        c.SettingsProvider = () => _settings;
        c.CredentialProvider = id => { lock (_gate) return _credentials.Get(id); };
        c.Problem += (key, message) => Raise(key, acc, message);
        // Tên nhân vật, môn phái mới → lưu cài đặt (tiền/cấp đổi liên tục thì không cần lưu)
        // Tầng tháp: lưu mỗi 50 tầng (không ghi file mỗi lần lên tầng)
        var saved = (acc.CharName, acc.Sect, acc.MainEqt, (acc.LastTowerFloor ?? 0) / 50);
        c.InfoChanged += () =>
        {
            if (saved == (acc.CharName, acc.Sect, acc.MainEqt, (acc.LastTowerFloor ?? 0) / 50)) return;
            saved = (acc.CharName, acc.Sect, acc.MainEqt, (acc.LastTowerFloor ?? 0) / 50);
            lock (_gate) _settingsDirty = true;
        };
        c.LootFound += (src, text) => OnLoot(acc, src, text);
        c.GuildLogResult += m => _guildLedger.Ingest(m, DateTime.Now);
        c.HorseResult += m => _horses.OnResult(acc.Id, m);
        c.ChoSeen += OnChoSeen;
        c.ChoSellResult += OnChoSellResult;
        c.KnbTransferred += (to, sent, r) => OnKnbTransferred(acc.Id, to, sent, r);
        c.HtResult += m => OnHtResult(acc.Id, m);

        lock (_gate) _sessions[acc.Id] = session;
        try
        {
            await session.StartAsync(_browser!, _settings.GameUrl, _initScript);
        }
        catch (Exception ex)
        {
            session.Locked(ctl => ctl.OnInitFailed(ex.Message));
        }
    }

    // ---------- Vòng lặp nền: giám sát mỗi 3 giây, lưu dữ liệu ----------

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Core.Sessions.AccountController.SuperviseInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var now = DateTime.Now;
            var sessions = Sessions;
            SuperviseGameDown(now, sessions);
            foreach (var s in sessions) s.Locked(c => c.Tick(now));
            SuperviseHorsesInLand(now);
            SuperviseCho(now);
            SuperviseHt(now);

            if (now - _lastStateSave > SaveStateEvery)
            {
                _lastStateSave = now;
                foreach (var s in sessions) s.RequestSaveState();
            }

            bool save;
            lock (_gate) { save = _settingsDirty; _settingsDirty = false; }
            if (save) SaveSettings();
        }
    }

    // ---------- Cảnh báo & đồ phổ ----------

    private void Raise(string key, AccountSlot acc, string message)
    {
        lock (_gate) _alerts.Raise(key, acc.Id, acc.DisplayName, message, DateTime.Now);
    }

    private void OnLoot(AccountSlot source, string src, string text)
    {
        AccountSlot? owner;
        string name;
        lock (_gate)
        {
            owner = LootParser.OwnerOf(_settings.Accounts, source, src, text);
            if (owner is null) return; // đồ của người chơi khác
            name = LootParser.DoPhoNameOf(text) ?? text;
            // Cùng một thông báo đến từ nhiều acc → chỉ tính một lần
            if (!_alerts.Raise("loot:" + text, owner.Id, owner.DisplayName, $"🎉 Đồ phổ: {name}", DateTime.Now)) return;
            Log.Write($"LOOT [{owner.Id}] {text}");
            owner.LastDoPho = name;
            owner.LastDoPhoAt = DateTime.Now;
            _settingsDirty = true;
        }
        // Ghi vào nhật ký của acc nhặt được. Chạy riêng: đang trong khoá của acc báo tin, khoá thêm acc khác
        // ngay tại đây có thể kẹt nhau khi nhiều acc cùng báo một thông báo hệ thống.
        if (Find(owner.Id) is { } session)
            _ = Task.Run(() => session.Locked(c => c.Note(DateTime.Now, $"🎉 Đồ phổ: {name}", StatusLevel.Ok)));
    }

    // ---------- Trạng thái cho trang web ----------

    public object Snapshot()
    {
        var now = DateTime.Now;
        string? liveId;
        lock (_gate) liveId = _liveId;
        var sessions = Sessions.ToDictionary(s => s.Account.Id);
        var rows = _settings.Accounts.Select(acc =>
        {
            if (!sessions.TryGetValue(acc.Id, out var s))
                return (object)new
                {
                    id = acc.Id, name = acc.DisplayName, sect = acc.Sect, enabled = false, lastDoPho = acc.LastDoPho, lastDoPhoAt = acc.LastDoPhoAt,
                    playingSince = PlayingSince(acc.Id),
                };

            lock (s.Gate)
            {
                var c = s.Controller;
                var st = c.Stats;
                var (health, healthReason) = c.HealthAt(now);
                return new
                {
                    id = acc.Id,
                    name = acc.DisplayName,
                    sect = acc.Sect,
                    enabled = true,
                    selected = acc.Selected,
                    kite = acc.Kite,
                    kiteDir = acc.KiteDirection, kiteDist = acc.KiteDistance, kiteInterval = acc.KiteInterval, kiteFlee = acc.KiteFleeHp,
                    kiteCrowd = acc.KiteCrowd, kitePause = acc.KitePauseMs,
                    jewelSwap = acc.JewelSwap,
                    autoMode = acc.AutoMode,
                    hasPassword = HasPassword(acc.Id),
                    savedUser = SavedUser(acc.Id),
                    screen = c.Screen,
                    screenLabel = c.ScreenLabel,
                    status = c.StatusText,
                    statusLevel = c.StatusLevel.ToString().ToLowerInvariant(),
                    info = c.InfoLine,
                    level = st.Level,
                    gold = st.Gold is { } g ? MoneyParser.Format(g) : null,
                    goldValue = st.Gold,
                    knb = st.Knb,
                    knbLocked = c.KnbLocked,
                    daTau = c.DaTauToday,
                    daTauMax = c.DaTauMaxPerDay,
                    ldtHave = c.LdtHave,
                    ldtUsed = c.LdtUsed,
                    ldtBuy = c.LdtBuy,
                    phoBan = c.PhoBan,
                    mode = c.Maintenance ? "🛠 Bảo trì" : c.ModeText,
                    modeCode = c.ModeCode,
                    // Tầng gần nhất (cả khi đang ngoài tháp), đang ở trong tháp không, số tầng lên trong 1 giờ qua
                    tower = c.Tower.LastFloor,
                    inTower = c.TowerFloor is not null,
                    climbed1h = c.Tower.ClimbedLastHour(now) is { } cl ? (int?)cl.Floors : null,
                    climbedMins = c.Tower.ClimbedLastHour(now) is { } cm ? (int?)Math.Round((now - cm.Since).TotalMinutes) : null,
                    ratePerHour = st.GoldPerHour(now) is { } r ? MoneyParser.Format((long)r) : null,
                    floorsPerHour = c.Tower.FloorsPerHour(now) is { } fr ? (int?)Math.Round(fr) : null,
                    towerFalls = c.Tower.Falls,
                    health = health.ToString().ToLowerInvariant(),
                    healthReason,
                    idleSeconds = c.LastActivityAt == default ? (int?)null : (int)(now - c.LastActivityAt).TotalSeconds,
                    bagUsed = c.BagUsed,
                    bagMax = c.BagMax,
                    bagFull = c.BagNearlyFull,
                    exp = c.Exp,
                    doPho = c.DoPhoHeld,
                    bossHk = c.BossHk,
                    assassin = c.Assassin,
                    maintenance = c.Maintenance,
                    boat = c.Boat,
                    hoanTran = c.HoanTran,
                    weekBoss = c.WeekBoss.Replace(" claim", ""),
                    autoChain = acc.AutoMode && c.Screen == "game"
                        ? c.AutoChain(now).Select(x => new { mode = x.Mode, label = x.Label, state = x.State, detail = x.Detail }).ToList()
                        : null,
                    autoCheckedAgo = c.LastAutoCheckAt == default ? (int?)null : (int)(now - c.LastAutoCheckAt).TotalSeconds,
                    tracker = c.Tracker,
                    activity = c.Activity.Items.Take(15).Select(ActivityJson).ToList(), // 3 dòng trên thẻ, mở rộng thì 15
                    live = liveId == acc.Id,
                    levelsGained = st.LevelsGained,
                    lastDoPho = acc.LastDoPho,
                    lastDoPhoAt = acc.LastDoPhoAt,
                };
            }
        }).ToList();

        lock (_gate)
        {
            return new
            {
                accounts = rows,
                autoRecover = _settings.AutoRecover,
                paused = _options.Paused,
                alerts = _alerts.Items.Take(50).Select(a => new { at = a.At, account = a.AccountName, message = a.Message }),
                live = liveId,
                gameUrl = _settings.GameUrl,
                settings = new
                {
                    kiteDirection = _settings.KiteDirection,
                    kiteDistance = _settings.KiteDistance,
                    kiteFleeHp = _settings.KiteFleeHp,
                    kiteCrowd = _settings.KiteCrowd,
                    kitePause = _settings.KitePauseMs,
                    kiteInterval = _settings.KiteIntervalSeconds,
                    kiteDirections = KiteDirections.All.Select(d => new { id = d, label = KiteDirections.Label(d) }),
                    autoDungeon = _settings.AutoModeDungeon,
                    autoQuest = _settings.AutoModeQuest,
                    autoAssassin = _settings.AutoModeAssassin,
                    autoBoat = _settings.AutoModeBoat,
                    autoWeekBoss = _settings.AutoModeWeekBoss,
                    eventTeacher = _settings.EventTeacher,
                    eventTeacherCap = _settings.EventTeacherSpendCap,
                    eventTeacherExchange = _settings.EventTeacherExchange,
                    dailyKnb = _settings.DailyKnbBuy,
                    buffTtl = _settings.BuffTtl,
                    buffTtlSpecial = _settings.BuffTtlSpecial,
                    buffQht = _settings.BuffQht,
                    guildShop = _settings.GuildShop,
                    guildLdt = _settings.GuildLdt, guildTbkToken = _settings.GuildTbkToken,
                    guildPhucDuyen = _settings.GuildPhucDuyen,
                    guildTtsp = _settings.GuildTtsp,
                    guildThbt = _settings.GuildThbt,
                    guildDonateCap = _settings.GuildDonateCap,
                    autoSellJunk = _settings.AutoSellJunk,
                    guildDailyAmount = _settings.GuildDailyAmount,
                    guildDonateReserve = _settings.GuildDonateReserve,
                    guildFurnace = _settings.GuildFurnace,
                    guildWeekAlert = _settings.GuildWeekAlert,
                    guildKnbOn = _settings.GuildKnbOn,
                    jewelSwapOn = _settings.JewelSwapOn,
                    guildLandOn = _settings.GuildLandOn,
                    auctionOn = _settings.AuctionOn,
                    auctionMaxKnb = _settings.AuctionMaxKnb,
                    rebornOn = _settings.RebornOn,
                    hoanOn = _settings.HoanOn, hoanTower = _settings.HoanTower, hoanBoss = _settings.HoanBoss, hoanKeepPoints = _settings.HoanKeepPoints,
                    gsOn = _settings.GsOn, gsRedOn = _settings.GsRedOn, gsRedKnbDay = _settings.GsRedKnbDay, gsRedBelowLv = _settings.GsRedBelowLv, pdOpenOn = _settings.PdOpenOn, htOn = _settings.HtOn, htHourVn = _settings.HtHourVn, htToVn = _settings.HtToVn, htStatus = HtStatus, gsGoldKeepVan = _settings.GsGoldKeepVan,
                    guildKnbAmount = _settings.GuildKnbAmount,
                    knbSendOn = _settings.KnbSendOn,
                    knbOpenBig = _settings.KnbOpenBig,
                    knbMainName = _settings.KnbMainName,
                    knbKeep = _settings.KnbKeep,
                    charNames = _settings.Accounts.Select(a => a.CharName).Where(n => !string.IsNullOrWhiteSpace(n)),
                    autoSellFreeSlots = _settings.AutoSellFreeSlots,
                    autoFallback = _settings.AutoModeFallback,
                    towerRest = _settings.TowerRestMinutes,
                },
                server = new { viewport = $"{_options.ViewportWidth}x{_options.ViewportHeight}", fps = _options.MaxFps },
            };
        }
    }

    private bool HasPassword(string id)
    {
        lock (_gate) return _credentials.Has(id);
    }

    // Tên tài khoản game đã lưu (không giải mã mật khẩu), để hộp 🔑 hiện rõ acc nào đã lưu
    private string? SavedUser(string id)
    {
        lock (_gate) return _credentials.UserOf(id);
    }

    private static object ActivityJson(ActivityEntry e) =>
        new { at = e.At, text = e.Text, level = e.Level.ToString().ToLowerInvariant() };

    // Toàn bộ nhật ký hoạt động của một acc (200 dòng gần nhất)
    public object? ActivityOf(string id)
    {
        if (Find(id) is not { } s) return null;
        lock (s.Gate) return s.Controller.Activity.Items.Select(ActivityJson).ToList();
    }

    public async Task<byte[]?> SnapshotOfAsync(string id) =>
        Find(id) is { } s ? await s.SnapshotAsync() : null;

    // ---------- Lệnh từ trang web ----------

    private GameSession? Find(string id)
    {
        lock (_gate) return _sessions.GetValueOrDefault(id);
    }

    private AccountSlot? AccountOf(string id) => _settings.Accounts.FirstOrDefault(a => a.Id == id);

    public bool Click(string id, double x, double y)
    {
        if (Find(id) is not { } s) return false;
        s.Click(x, y);
        return true;
    }

    // ---------- 📺 Xem trực tiếp ----------

    // Tin từ trình duyệt người xem: {"t":"click","x":0.5,"y":0.5} | {"t":"wheel","x","y","dy"} | {"t":"key","key":"Escape"} | {"t":"ping"}
    private sealed record LiveInput(string T, double X, double Y, double Dy, string? Key);
    private static readonly JsonSerializerOptions LiveJson = new() { PropertyNameCaseInsensitive = true };

    public async Task RunLiveAsync(string id, WebSocket ws, CancellationToken aborted)
    {
        if (Find(id) is not { } session)
        {
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Acc không chạy", CancellationToken.None);
            return;
        }

        // Dừng phiên xem đang có (acc khác hoặc tab khác) rồi mới bắt đầu
        var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        lock (_gate)
        {
            _liveCts?.Cancel();
            _liveCts = cts;
        }
        await _liveLock.WaitAsync(CancellationToken.None);
        var idleLimit = TimeSpan.FromMinutes(_options.LiveIdleMinutes);
        using var idle = new CancellationTokenSource(idleLimit);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, idle.Token);
        var send = new SemaphoreSlim(1, 1); // WebSocket chỉ cho một lần gửi mỗi lúc
        string endReason = "Đã đóng";
        try
        {
            if (cts.IsCancellationRequested) return;
            lock (_gate) _liveId = id;
            lock (session.Gate) session.Controller.Watched = true; // đang xem: không tự tải lại acc này

            async Task SendAsync(ArraySegment<byte> data, WebSocketMessageType type)
            {
                await send.WaitAsync(stop.Token);
                try { await ws.SendAsync(data, type, true, stop.Token); }
                finally { send.Release(); }
            }

            await session.StartLiveAsync(frame => SendAsync(frame, WebSocketMessageType.Binary));
            var info = JsonSerializer.Serialize(new { t = "info", width = _options.LiveWidth, height = _options.LiveHeight, idleMinutes = _options.LiveIdleMinutes });
            await SendAsync(Encoding.UTF8.GetBytes(info), WebSocketMessageType.Text);

            var buffer = new byte[4096];
            while (!stop.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buffer, stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) { endReason = "Trình duyệt đóng kết nối"; break; }
                if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage) continue;
                LiveInput? input;
                try { input = JsonSerializer.Deserialize<LiveInput>(buffer.AsSpan(0, r.Count), LiveJson); }
                catch (JsonException) { continue; }
                if (input is null) continue;
                if (input.T != "ping") idle.CancelAfter(idleLimit); // có thao tác → tính lại thời gian chờ
                switch (input.T)
                {
                    case "click": session.Click(input.X, input.Y); break;
                    case "wheel": session.Wheel(input.X, input.Y, input.Dy); break;
                    case "key" when input.Key is { } key: session.Key(key); break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            endReason = idle.IsCancellationRequested ? $"Tự tắt sau {_options.LiveIdleMinutes} phút không thao tác"
                : aborted.IsCancellationRequested ? "Đã đóng" : "Đang xem acc khác";
        }
        catch (Exception ex)
        {
            endReason = "Lỗi: " + ex.Message.Split('\n')[0];
            Log.Write($"[{id}] live view error: {ex}");
        }
        finally
        {
            lock (_gate)
            {
                if (_liveId == id) _liveId = null;
                if (_liveCts == cts) _liveCts = null;
            }
            lock (session.Gate) session.Controller.Watched = false;
            Log.Write($"[{id}] live view ended: {endReason} (kết nối: {ws.State})");
            try { await session.StopLiveAsync(); } catch (InvalidOperationException) { }
            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    var end = JsonSerializer.Serialize(new { t = "end", reason = endReason });
                    await ws.SendAsync(Encoding.UTF8.GetBytes(end), WebSocketMessageType.Text, true, CancellationToken.None);
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                }
                catch (WebSocketException) { }
            }
            cts.Dispose();
            _liveLock.Release();
        }
    }

    public bool Reload(string id)
    {
        if (Find(id) is not { } s) return false;
        s.Locked(c => c.ManualReload());
        return true;
    }

    public bool ToggleKite(string id)
    {
        if (Find(id) is not { } s) return false;
        s.Locked(c => c.SetKite(!c.Account.Kite, DateTime.Now));
        SaveSettings();
        return true;
    }

    // Thông số kéo quái riêng của acc (null = dùng cài đặt chung) và bật/tắt
    public bool SetKiteConfig(string id, KiteConfigRequest req)
    {
        if (Find(id) is not { } s) return false;
        s.Locked(c =>
        {
            var a = c.Account;
            a.KiteDirection = string.IsNullOrEmpty(req.Direction) ? null : req.Direction;
            a.KiteDistance = req.Distance;
            a.KiteInterval = req.Interval;
            a.KiteFleeHp = req.FleeHp;
            a.KiteCrowd = req.Crowd;
            a.KitePauseMs = req.PauseMs;
            if (req.On is { } on && on != a.Kite) c.SetKite(on, DateTime.Now);
        });
        SaveSettings();
        return true;
    }

    // 💍 Đổi trang sức riêng acc: theo chung → bật → tắt → theo chung
    public bool CycleJewelSwap(string id)
    {
        if (Find(id) is not { } s) return false;
        s.Locked(c => c.Account.JewelSwap = c.Account.JewelSwap switch { null => true, true => false, false => null });
        SaveSettings();
        return true;
    }

    public bool ToggleAutoMode(string id)
    {
        if (Find(id) is not { } s) return false;
        s.Locked(c => c.SetAutoMode(!c.Account.AutoMode, DateTime.Now));
        SaveSettings();
        return true;
    }

    public bool SetSelected(string id, bool selected)
    {
        if (AccountOf(id) is not { } acc) return false;
        acc.Selected = selected;
        SaveSettings();
        return true;
    }

    // Đổi chế độ cho các acc đang được chọn (☑)
    public int Mode(string code)
    {
        var targets = Sessions.Where(s => s.Account.Selected).ToList();
        foreach (var s in targets) s.Locked(c => c.RequestMode(code, DateTime.Now));
        SaveSettings(); // nhớ acc nào bạn chọn Leo Tháp
        return targets.Count;
    }

    public void EnterAll()
    {
        foreach (var s in Sessions) s.Locked(c => c.RunCommand("enter"));
    }

    public void SetAutoRecover(bool on)
    {
        _settings.AutoRecover = on;
        foreach (var s in Sessions) s.Locked(c => c.AutoRecover = on);
        SaveSettings();
    }

    public bool Paused => _options.Paused;

    // Tạm dừng: đóng game của mọi acc (lưu phiên đăng nhập trước khi đóng) để nhường acc cho máy khác.
    // Chạy lại: mở lại các acc đang bật, đăng nhập lệch nhau 6 giây như lúc khởi động.
    public async Task SetPausedAsync(bool paused)
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (paused == _options.Paused) return;
            _options.Paused = paused;
            _options.Save();
            if (paused)
            {
                List<GameSession> closing;
                lock (_gate)
                {
                    closing = _sessions.Values.ToList();
                    _sessions.Clear();
                    _liveCts?.Cancel();
                }
                foreach (var s in closing) await s.DisposeAsync();
                Log.Write("server paused: all game sessions closed");
            }
            else
            {
                foreach (var acc in _settings.Accounts.Where(a => a.Enabled && !IsPlaying(a.Id)))
                    await StartSessionAsync(acc, TimeSpan.FromSeconds(Sessions.Count * 6));
                Log.Write("server resumed");
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // ---------- ▶ Chơi trên trình duyệt của bạn ----------

    private bool IsPlaying(string id)
    {
        lock (_gate) return _options.PlayingElsewhere.ContainsKey(id);
    }

    private DateTime? PlayingSince(string id)
    {
        lock (_gate) return _options.PlayingElsewhere.TryGetValue(id, out var t) ? t : null;
    }

    // Nhả acc cho bạn chơi: đóng game của acc trên server (lưu dữ liệu trình duyệt trước) để bạn đăng nhập ở trình duyệt
    // của mình mà không bị giành lại. Các acc khác chạy bình thường.
    public async Task<string?> PlayAsync(string id)
    {
        if (AccountOf(id) is not { } acc) return "Không có acc này";
        await _lifecycle.WaitAsync();
        try
        {
            if (_options.Paused) return "Server đang tạm dừng – các acc đã thoát game, cứ mở game mà chơi";
            if (!acc.Enabled) return "Acc này đang tắt";
            GameSession? session;
            lock (_gate)
            {
                _options.PlayingElsewhere[id] = DateTime.Now;
                _options.Save();
                _sessions.Remove(id, out session);
                if (_liveId == id) _liveCts?.Cancel();
            }
            if (session is not null) await session.DisposeAsync();
            Log.Write($"[{id}] handed to the user (play in own browser)");
            return null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Bạn chơi xong (đóng tab game / bấm Trả lại server): mở lại acc, tự đăng nhập và chạy tiếp việc cũ
    // (vòng tự động, Leo Tháp… lưu trong cài đặt acc nên không mất)
    public async Task<string?> ReturnAsync(string id)
    {
        if (AccountOf(id) is not { } acc) return "Không có acc này";
        await _lifecycle.WaitAsync();
        try
        {
            DateTime since;
            lock (_gate)
            {
                if (!_options.PlayingElsewhere.Remove(id, out since)) return null; // đã trả rồi (hai tab cùng báo)
                _options.Save();
            }
            var played = DateTime.Now - since;
            Log.Write($"[{id}] returned by the user after {played.TotalMinutes:0} min");
            if (_options.Paused || !acc.Enabled || Find(id) is not null) return null;
            await StartSessionAsync(acc, TimeSpan.Zero);
            Find(id)?.Locked(c => c.Note(DateTime.Now, $"🎮 Bạn chơi xong ({Math.Max(1, (int)played.TotalMinutes)} phút) – server đăng nhập lại và chạy tiếp", StatusLevel.Ok));
            return null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<string?> SetEnabledAsync(string id, bool enabled)
    {
        if (AccountOf(id) is not { } acc) return "Không có acc này";
        await _lifecycle.WaitAsync();
        try
        {
            if (_options.Paused) return "Server đang tạm dừng – bấm Chạy lại trước";
            if (enabled)
            {
                lock (_gate) if (_options.PlayingElsewhere.Remove(id)) _options.Save();
                if (Find(id) is not null) return null;
                acc.Enabled = true;
                SaveSettings();
                await StartSessionAsync(acc, TimeSpan.Zero);
                Log.Write($"[{id}] enabled");
                return null;
            }

            GameSession? session;
            lock (_gate)
            {
                if (_sessions.Count <= 1) return "Phải còn ít nhất 1 acc đang chạy";
                if (!_sessions.Remove(id, out session)) return null;
            }
            acc.Enabled = false;
            SaveSettings();
            await session.DisposeAsync();
            Log.Write($"[{id}] disabled");
            return null;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public bool SetCredentials(string id, string user, string password)
    {
        if (AccountOf(id) is null || string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password)) return false;
        lock (_gate) _credentials.Set(id, user.Trim(), password);
        Find(id)?.Locked(c => c.ResetLoginState());
        Log.Write($"[{id}] password saved for {user.Trim()}");
        return true;
    }

    public void ClearAlerts()
    {
        lock (_gate) _alerts.Clear();
    }

    public void UpdateSettings(SettingsUpdate u)
    {
        lock (_gate)
        {
            if (u.KiteDirection is { } d) _settings.KiteDirection = d;
            if (u.KiteDistance is { } dist) _settings.KiteDistance = dist;
            if (u.KiteInterval is { } iv) _settings.KiteIntervalSeconds = iv;
            if (u.KiteFleeHp is { } kf) _settings.KiteFleeHp = kf;
            if (u.KiteCrowd is { } kc) _settings.KiteCrowd = kc;
            if (u.KitePauseMs is { } kp) _settings.KitePauseMs = kp;
            if (u.AutoDungeon is { } ad) _settings.AutoModeDungeon = ad;
            if (u.AutoQuest is { } aq) _settings.AutoModeQuest = aq;
            if (u.AutoAssassin is { } aa) _settings.AutoModeAssassin = aa;
            if (u.AutoBoat is { } ab) _settings.AutoModeBoat = ab;
            if (u.AutoWeekBoss is { } aw) _settings.AutoModeWeekBoss = aw;
            if (u.EventTeacher is { } et) _settings.EventTeacher = et;
            if (u.EventTeacherCap is { } ec) _settings.EventTeacherSpendCap = ec;
            if (u.EventTeacherExchange is { } ex) _settings.EventTeacherExchange = ex;
            if (u.DailyKnb is { } dk) _settings.DailyKnbBuy = dk;
            if (u.BuffTtl is { } b1) _settings.BuffTtl = b1;
            if (u.BuffTtlSpecial is { } b2) _settings.BuffTtlSpecial = b2;
            if (u.BuffQht is { } b3) _settings.BuffQht = b3;
            if (u.GuildShop is { } g0) _settings.GuildShop = g0;
            if (u.GuildLdt is { } g1) _settings.GuildLdt = g1;
            if (u.GuildTbkToken is { } gtk) _settings.GuildTbkToken = gtk;
            if (u.GuildPhucDuyen is { } g2) _settings.GuildPhucDuyen = g2;
            if (u.GuildTtsp is { } g3) _settings.GuildTtsp = g3;
            if (u.GuildThbt is { } g4) _settings.GuildThbt = g4;
            if (u.GuildDonateCap is { } gd) _settings.GuildDonateCap = gd;
            if (u.AutoSellJunk is { } sj) _settings.AutoSellJunk = sj;
            if (u.AutoSellFreeSlots is { } sf) _settings.AutoSellFreeSlots = sf;
            if (u.GuildDailyAmount is { } gda) _settings.GuildDailyAmount = gda;
            if (u.GuildDonateReserve is { } gdr) _settings.GuildDonateReserve = gdr;
            if (u.GuildFurnace is { } gf) _settings.GuildFurnace = gf;
            if (u.GuildWeekAlert is { } gw) _settings.GuildWeekAlert = gw;
            if (u.GuildKnbOn is { } gko) _settings.GuildKnbOn = gko;
            if (u.JewelSwapOn is { } jso) _settings.JewelSwapOn = jso;
            if (u.GuildLandOn is { } glo) _settings.GuildLandOn = glo;
            if (u.AuctionOn is { } ao) _settings.AuctionOn = ao;
            if (u.AuctionMaxKnb is { } am) _settings.AuctionMaxKnb = am;
            if (u.RebornOn is { } rbo) _settings.RebornOn = rbo;
            if (u.HoanOn is { } ho) _settings.HoanOn = ho;
            if (u.HoanTower is { } ht) _settings.HoanTower = ht;
            if (u.HoanBoss is { } hb) _settings.HoanBoss = hb;
            if (u.HoanKeepPoints is { } hk) _settings.HoanKeepPoints = hk;
            if (u.GsOn is { } gso) _settings.GsOn = gso;
            if (u.GsRedOn is { } gsr) _settings.GsRedOn = gsr;
            if (u.GsRedKnbDay is { } gsk) _settings.GsRedKnbDay = Math.Clamp(gsk, 0, 100000);
            if (u.GsRedBelowLv is { } gsl) _settings.GsRedBelowLv = Math.Clamp(gsl, 0, 200);
            if (u.PdOpenOn is { } pdo) _settings.PdOpenOn = pdo;
            if (u.HtOn is { } hto) { _settings.HtOn = hto; _htNextTry = DateTime.MinValue; }
            if (u.HtHourVn is >= 0 and <= 23 and var hth) { _settings.HtHourVn = hth; _htNextTry = DateTime.MinValue; }
            if (u.HtToVn is >= 1 and <= 24 and var htt) { _settings.HtToVn = htt; _htNextTry = DateTime.MinValue; }
            if (u.GsGoldKeepVan is { } gsg) _settings.GsGoldKeepVan = Math.Clamp(gsg, 0, 1000000);
            if (u.GuildKnbAmount is { } gka) _settings.GuildKnbAmount = gka;
            if (u.KnbMainName is { } km) _settings.KnbMainName = km;
            if (u.KnbSendOn is { } ks) _settings.KnbSendOn = ks;
            if (u.KnbOpenBig is { } kb) _settings.KnbOpenBig = kb;
            if (u.KnbKeep is { } kk) _settings.KnbKeep = kk;
            if (u.AutoFallback is { } af) _settings.AutoModeFallback = af;
            if (u.TowerRest is { } tr) _settings.TowerRestMinutes = tr;
        }
        SaveSettings();
    }

    private void SaveSettings()
    {
        lock (_gate)
        {
            _settings.Normalize();
            SettingsStore.Save(AppPaths.SettingsFile, _settings);
        }
    }

    // ---------- 🏯 Sổ KNB của bang ----------
    private readonly GuildLedger _guildLedger = new();
    public object GuildKnbWeek(DateOnly day)
    {
        int target;
        lock (_gate) target = _settings.GuildKnbAmount;
        return _guildLedger.Week(day, target, DateTime.Now);
    }

    // ---------- 🐴 Mã Trường ----------

    // Các acc đang trong game; tên nhân vật của mọi acc của bạn (chỉ gửi ngựa cho những tên này)
    private (List<HorseMember> Members, List<string> Names) HorseParty()
    {
        var members = new List<HorseMember>();
        foreach (var s in Sessions)
        {
            string screen = "";
            s.Locked(c => screen = c.Screen);
            var acc = s.Controller.Account;
            if (screen != "game" || string.IsNullOrWhiteSpace(acc.CharName)) continue;
            members.Add(new HorseMember(acc.Id, acc.CharName!,
                msg => s.Locked(c => c.PostRaw(msg)),
                text => s.Locked(c => c.Note(DateTime.Now, text, StatusLevel.Ok)),
                text => s.Locked(c => c.WriteGameLog("quest", text))));
        }
        List<string> names;
        lock (_gate) names = _settings.Accounts.Select(a => a.CharName ?? "").Where(n => n.Length > 0).Distinct().ToList();
        return (members, names);
    }

    // 🐴 Lượt Mã Trường tự động mỗi ngày một lần: quét, chuyển ngựa giữa các nhân vật của bạn, bán con thừa không acc nào
    // cần (trừ ngựa Thần). Thứ 4 / thứ 7 (bật Lãnh địa bang): khi mọi acc đang trong game đều ngồi Lửa trại (không có Cơ
    // Giáp) được 1 phút, không mở Rương Ngựa. Ngày khác (hoặc tới 23:10 mà chưa ngồi Lửa trại): từ 13:00 giờ VN, ngoài
    // đợt Boss Hoàng Kim, không acc nào trong Lãnh địa → chạy và mở Rương Ngựa.
    private DateOnly _horseLandDay;
    private DateTime? _horseLandSince;

    private void SuperviseHorsesInLand(DateTime now)
    {
        var day = DateOnly.FromDateTime(now.ToUniversalTime().AddHours(7));
        if (_horseLandDay == day || _horses.Busy || _horses.Phase == "ready") { _horseLandSince = null; return; }
        bool on;
        lock (_gate) on = _settings.GuildLandOn;
        int inGame = 0, sitting = 0;
        foreach (var s in Sessions)
            s.Locked(c =>
            {
                if (c.Screen != "game" || string.IsNullOrWhiteSpace(c.Account.CharName)) return;
                inGame++;
                if (c.Land is { In: true, CgUp: false }) sitting++;
            });
        var vn = now.ToUniversalTime().AddHours(7);
        bool landDay = on && (vn.DayOfWeek is DayOfWeek.Wednesday or DayOfWeek.Saturday) && vn.TimeOfDay < new TimeSpan(23, 10, 0);
        if (!landDay)
        {
            _horseLandSince = null;
            // Chờ đủ mọi acc đang bật vào game (thiếu một acc thì không biết acc đó cần gì → không bán được con nào);
            // vừa khởi động lại máy chủ thì các acc vào dần. Tới 14:00 vẫn thiếu thì chạy với các acc đang có.
            int enabled;
            lock (_gate) enabled = _settings.Accounts.Count(a => a.Enabled);
            if (inGame < 2 || sitting > 0 || vn.Hour < 13 || (inGame < enabled && vn.Hour < 14)) return;
            var utc = now.ToUniversalTime();
            if (Core.GameData.BossHkSchedule.IsActive(utc) || Core.GameData.BossHkSchedule.IsActive(utc.AddMinutes(20))) return;
            _horseLandDay = day;
            var (dm, dn) = HorseParty();
            Log.Write($"horse: lượt mỗi ngày – tự quét {dm.Count} acc, mở Rương Ngựa");
            _ = Task.Run(async () =>
            {
                if (await _horses.ScanAsync(dm, dn, openChests: true) && _horses.Plan.Count + _horses.Sales.Count > 0)
                    await _horses.SendAsync(dm, dn);
                KnbAfterHorses();
            });
            return;
        }
        if (inGame < 2 || sitting < inGame) { _horseLandSince = null; return; }
        _horseLandSince ??= now;
        if (now - _horseLandSince < TimeSpan.FromMinutes(1)) return;
        _horseLandDay = day;
        _horseLandSince = null;
        var (members, names) = HorseParty();
        Log.Write($"horse: ngồi Lửa trại – tự quét {members.Count} acc");
        _ = Task.Run(async () =>
        {
            if (await _horses.ScanAsync(members, names, openChests: false) && _horses.Plan.Count + _horses.Sales.Count > 0)
                await _horses.SendAsync(members, names);
            KnbAfterHorses();
        });
    }

    // Xong lượt 🐴 mỗi ngày: các acc gửi KNB + Đồ phổ về acc chính ngay (dùng chung Thẻ Giao Dịch 24 giờ lượt 🐴 vừa mua)
    private void KnbAfterHorses()
    {
        var now = DateTime.Now;
        foreach (var s in Sessions) s.Locked(c => c.SendKnbAfterHorses(now));
    }

    // ---------- 🛡 Hoàn Trận: tự đánh đủ lượt mỗi ngày, theo cặp ----------
    // Game chỉ cho tối đa 2 người chung mạng (cùng IP) mỗi phòng → các acc trong game chia cặp (acc chính đi đầu). Mỗi cặp:
    // vào phòng người khác đang chờ còn đủ 2 chỗ (đông người nhất trước); không có thì acc đầu cặp tạo phòng, acc kia vào, rao
    // lên kênh Thế giới mỗi ~65 giây, đủ người + mọi người sẵn sàng thì bắt đầu. Chờ quá 15 phút → rời phòng, thử lại. Trang mỗi
    // acc tự đánh (agent.js htTick) và báo kết quả. Chỉ bắt đầu trong khung HtHourVn–HtToVn giờ VN, không khi 35 phút tới có
    // Boss Hoàng Kim, chỉ acc đang rảnh (HtFree). Trong lúc chờ / đánh, 2 acc của cặp tạm dừng việc khác (HtBusy).
    private DateOnly _htDay;
    private DateTime _htNextTry;
    private Task? _htTask;
    private readonly DateTime _htBootAt = DateTime.Now; // vừa khởi động: chờ các acc vào game hết đã
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _htWait = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, bool Win, int Dot)> _htDone = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _htRooms = new(); // phòng một cặp của mình đang vào
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _htPairStatus = new();
    public string HtStatus => string.Join(" · ", _htPairStatus.OrderBy(x => x.Key).Select(x => x.Value));
    private static readonly TimeSpan HtMatchMax = TimeSpan.FromMinutes(40), HtLobbyMax = TimeSpan.FromMinutes(15);

    private bool HtWindow(DateTime now)
    {
        int from, to;
        lock (_gate) { from = _settings.HtHourVn; to = _settings.HtToVn; }
        var vn = now.ToUniversalTime().AddHours(7).TimeOfDay;
        return vn >= TimeSpan.FromHours(from) && vn < TimeSpan.FromHours(to) - TimeSpan.FromMinutes(35) && !BossSoon(now);
    }

    private void SuperviseHt(DateTime now)
    {
        bool on; string main;
        lock (_gate) { on = _settings.HtOn; main = _settings.KnbMainName; }
        if (!on || _htTask is { IsCompleted: false } || now < _htNextTry || _gameDown || now - _htBootAt < TimeSpan.FromMinutes(5)) return;
        var today = DateOnly.FromDateTime(now.ToUniversalTime().AddHours(7));
        if (_htDay == today || !HtWindow(now)) return;
        var ps = Sessions.Where(s =>
        {
            bool ok = false;
            s.Locked(c => ok = c.Screen == "game" && !c.Away && !c.Maintenance && !c.GameDown && !string.IsNullOrEmpty(c.Account.CharName) && c.HtFree(now));
            return ok;
        }).OrderBy(s => s.Account.CharName == main ? 0 : 1).ToList();
        if (ps.Count == 0) return;
        var pairs = ps.Chunk(2).Select(p => p.ToList()).ToList();
        _htNextTry = now + TimeSpan.FromMinutes(10);
        _htPairStatus.Clear();
        _htTask = Task.Run(async () =>
        {
            var res = await Task.WhenAll(pairs.Select((p, i) => HtPairAsync(p, i))).ConfigureAwait(false);
            if (res.All(r => r)) { _htDay = today; Log.Write("ht: mọi acc đã đánh đủ lượt hôm nay"); }
        });
    }

    private void OnHtResult(string accId, JsonElement m)
    {
        var op = m.TryGetProperty("op", out var ov) ? ov.GetString() ?? "" : "";
        if (op == "done")
        {
            _htDone[accId] = (DateTime.Now, m.TryGetProperty("thang", out var t) && t.ValueKind == JsonValueKind.True, m.TryGetProperty("dot", out var d) && d.TryGetInt32(out var dd) ? dd : 0);
            return;
        }
        if (_htWait.TryRemove(accId + ":" + op, out var tcs)) tcs.TrySetResult(m);
    }

    private async Task<JsonElement?> HtAsk(GameSession s, string op, object arg, int seconds = 20)
    {
        var key = s.Account.Id + ":" + op;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _htWait[key] = tcs;
        bool posted = false;
        s.Locked(c => posted = c.HtPost(arg));
        if (!posted) { _htWait.TryRemove(key, out _); return null; }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(seconds))).ConfigureAwait(false);
        _htWait.TryRemove(key, out _);
        return done == tcs.Task ? tcs.Task.Result : null;
    }

    private static bool HtOk(JsonElement? m) => m is { } x && x.TryGetProperty("r", out var r) && r.GetString() == "ok";
    private static bool HtHasLuot(JsonElement? m) => m is { } x && x.TryGetProperty("luot", out var l) && l.ValueKind == JsonValueKind.Array && l.GetArrayLength() >= 2
        && l[0].TryGetInt32(out var u) && l[1].TryGetInt32(out var mx) && u < mx;
    private static JsonElement? HtPhong(JsonElement? m) => m is { } x && x.TryGetProperty("phong", out var p) && p.ValueKind == JsonValueKind.Object ? p : null;
    private static string HtS(JsonElement? e, string k) => e is { } x && x.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
    private static int HtI(JsonElement? e, string k) => e is { } x && x.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static bool BossSoon(DateTime now)
    {
        var utc = now.ToUniversalTime();
        for (int m = 0; m <= 35; m += 5) if (BossHkSchedule.IsActive(utc.AddMinutes(m))) return true;
        return false;
    }

    // Một cặp đánh tới hết lượt / hết khung giờ. Trả về true khi cả cặp đã hết lượt hôm nay.
    private async Task<bool> HtPairAsync(List<GameSession> pair, int idx)
    {
        var lead = pair[0];
        var mate = pair.Count > 1 ? pair[1] : null;
        string names = string.Join(" + ", pair.Select(s => s.Account.CharName));
        void Say(string text) { _htPairStatus[idx] = $"{DateTime.Now:HH:mm} {names}: {text}"; Log.Write($"ht [{string.Join("+", pair.Select(s => s.Account.Id))}]: {text}"); }
        void Busy(bool on) { foreach (var s in pair) s.Locked(c => c.SetHtBusy(on, DateTime.Now)); }
        async Task LeaveAll() { foreach (var s in pair) await HtAsk(s, "roi", new { op = "roi" }, 10).ConfigureAwait(false); }
        await Task.Delay(TimeSpan.FromSeconds(idx * 20)).ConfigureAwait(false); // các cặp không cùng lúc chọn một phòng
        int wins = 0, played = 0;
        try
        {
            for (int attempt = 0; attempt < 12; attempt++)
            {
                if (!HtWindow(DateTime.Now)) { Say(played > 0 ? $"đánh {played} trận (thắng {wins}) – hết khung giờ, để sau" : "hết khung giờ / sắp Boss – để sau"); return false; }
                var lx = await HtAsk(lead, "xem", new { op = "xem" }).ConfigureAwait(false);
                var mx = mate is null ? null : await HtAsk(mate, "xem", new { op = "xem" }).ConfigureAwait(false);
                if (!HtOk(lx) || mate is not null && !HtOk(mx)) { Say("không đọc được Hoàn Trận – để sau"); return false; }
                if (lx!.Value.TryGetProperty("bat", out var bat) && bat.ValueKind == JsonValueKind.False) { Say("Hoàn Trận đang đóng"); return false; }
                if (!HtHasLuot(lx) && !(mate is not null && HtHasLuot(mx))) { Say(played > 0 ? $"xong: {played} trận, thắng {wins}" : "đã đủ lượt hôm nay"); return true; }
                int canDu = HtI(lx, "canDu") is > 0 and var cd ? cd : 8;
                Busy(true);
                var start = DateTime.Now;
                bool running = HtS(HtPhong(lx), "tt") == "chay" || HtS(HtPhong(mx), "tt") == "chay";
                string roomId = "";
                if (!running)
                {
                    if (HtPhong(lx) is not null || HtPhong(mx) is not null) await LeaveAll().ConfigureAwait(false);
                    // 1. Vào phòng người khác còn đủ chỗ cho cả cặp
                    bool host = false;
                    var rooms = lx.Value.TryGetProperty("ds", out var ds) && ds.ValueKind == JsonValueKind.Array ? ds.EnumerateArray().ToList() : new();
                    foreach (var r in rooms.Where(r => HtI(r, "max") - HtI(r, "n") >= pair.Count && HtI(r, "n") > 0).OrderByDescending(r => HtI(r, "n")))
                    {
                        var id = HtS(r, "id");
                        if (!_htRooms.TryAdd(id, 0)) continue;
                        var idv = r.GetProperty("id");
                        if (HtOk(await HtAsk(lead, "vao", new { op = "vao", id = idv }).ConfigureAwait(false))
                            && (mate is null || HtOk(await HtAsk(mate, "vao", new { op = "vao", id = idv }).ConfigureAwait(false))))
                        { roomId = id; break; }
                        await LeaveAll().ConfigureAwait(false);
                        _htRooms.TryRemove(id, out _);
                    }
                    // 2. Không có: tạo phòng, rao lên kênh Thế giới
                    if (roomId.Length == 0)
                    {
                        var tao = await HtAsk(lead, "tao", new { op = "tao" }).ConfigureAwait(false);
                        if (!HtOk(tao) || !tao!.Value.TryGetProperty("id", out var idv) || idv.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                        { Say($"không tạo được phòng ({HtS(tao, "r")})"); Busy(false); await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false); continue; }
                        roomId = idv.ToString();
                        _htRooms.TryAdd(roomId, 0);
                        host = true;
                        if (mate is not null) await HtAsk(mate, "vao", new { op = "vao", id = idv }).ConfigureAwait(false);
                    }
                    Say(host ? "tạo phòng, đang rao tìm người" : "vào phòng người khác, chờ chủ phòng bắt đầu");
                    // 3. Chờ trong phòng
                    DateTime lastMoi = DateTime.MinValue, lastSs = DateTime.Now;
                    bool started = false;
                    while (DateTime.Now - start < HtLobbyMax && !started)
                    {
                        if (host && DateTime.Now - lastMoi > TimeSpan.FromSeconds(65)) { lastMoi = DateTime.Now; await HtAsk(lead, "moi", new { op = "moi" }, 10).ConfigureAwait(false); }
                        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        var px = await HtAsk(lead, "xem", new { op = "xem" }).ConfigureAwait(false);
                        var ph = HtPhong(px);
                        if (ph is null) { if (HtOk(px)) break; else continue; } // bị mời ra / phòng đóng
                        var tt = HtS(ph, "tt");
                        if (tt == "chay") { started = true; break; }
                        host = HtS(ph, "chu") == HtS(px, "me"); // chủ phòng rời → game có thể chuyển chủ cho mình
                        int n = HtI(ph, "n"), ss = HtI(ph, "ss");
                        _htPairStatus[idx] = $"{DateTime.Now:HH:mm} {names}: {(host ? "phòng mình" : "phòng người khác")} {n}/{canDu}, sẵn sàng {ss}/{Math.Max(0, n - 1)}";
                        if (host && n >= canDu && ss >= n - 1)
                        {
                            var bd = await HtAsk(lead, "bd", new { op = "bd" }).ConfigureAwait(false);
                            if (HtOk(bd)) { started = true; break; }
                            Log.Write($"ht [{lead.Account.Id}]: bắt đầu: {HtS(bd, "r")}");
                        }
                        if (DateTime.Now - lastSs > TimeSpan.FromSeconds(30))
                        {
                            lastSs = DateTime.Now;
                            foreach (var s in pair) if (!(host && s == lead)) await HtAsk(s, "ss", new { op = "ss" }, 10).ConfigureAwait(false);
                        }
                        if (BossSoon(DateTime.Now)) break;
                    }
                    if (!started)
                    {
                        Say("không đủ người / không bắt đầu – rời phòng, thử lại");
                        await LeaveAll().ConfigureAwait(false);
                        _htRooms.TryRemove(roomId, out _);
                        Busy(false);
                        await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                        continue;
                    }
                }
                Say("đang đánh");
                var playStart = DateTime.Now;
                bool Done(GameSession s) => _htDone.TryGetValue(s.Account.Id, out var d) && d.At >= start;
                while (DateTime.Now - playStart < HtMatchMax && !pair.All(Done))
                {
                    foreach (var s in pair.Where(s => !Done(s))) await HtAsk(s, "play", new { op = "play" }, 5).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                }
                _htRooms.TryRemove(roomId, out _);
                var res = pair.Where(Done).Select(s => _htDone[s.Account.Id]).FirstOrDefault();
                Busy(false);
                if (res.At == default) { Say($"quá {HtMatchMax.TotalMinutes:0} phút chưa có kết quả"); await LeaveAll().ConfigureAwait(false); continue; }
                played++;
                if (res.Win) wins++;
                Say($"trận {played}: {(res.Win ? "thắng" : $"thua ở đợt {res.Dot}")} ({(DateTime.Now - start).TotalMinutes:0} phút)");
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            return false;
        }
        catch (Exception ex) { Say("lỗi: " + ex.Message); return false; }
        finally { Busy(false); }
    }

    // ---------- 🏪 Chợ: giá Đồ phổ + acc chính tự bày bán ----------
    // Mỗi 5 phút một acc đọc danh sách Chợ (cho.ds, chỉ đọc). data/cho.csv: "add,utc,id,giá,tiền,người bán,bày lúc,hết hạn,
    // của mình,tên" khi thấy món mới; "gone,utc,id,sớm" khi món biến mất – sớm=1 (còn hơn 5 phút mới hết hạn) gần như chắc
    // là đã bán. Giữ 7 ngày gần nhất trong bộ nhớ để tính giá (ChoPrices) và hiện bảng giá (🏪 trên trang).
    private sealed class ChoListing
    {
        public string Name = "";   // tên món ghép (bỏ "Đồ phổ ")
        public string Cur = "knb"; // tiền rao (chỉ tính giá rao bằng KNB)
        public long Price, Het;
        public bool Mine, Open = true, Sold;
        public DateTime At;
    }
    private DateTime _choAt = DateTime.MinValue, _choSellAt = DateTime.MinValue, _choSeenAt = DateTime.MinValue;
    private Dictionary<long, ChoListing>? _cho;
    private JsonElement? _choItems; // kết quả lượt bày gần nhất của acc chính
    private DateTime _choItemsAt;
    private readonly object _choGate = new();
    private static readonly TimeSpan ChoKeep = TimeSpan.FromDays(7);
    private static string ChoName(string n) => n.StartsWith("Đồ phổ ") ? n["Đồ phổ ".Length..] : n;

    // 30/11: game ngừng nhiều giờ lúc cập nhật → mọi acc "Chưa kết nối máy chủ", app tải lại liên tục và báo "Đứng yên" hàng
    // trăm lần. Từ 2 acc trong game trở lên mà TẤT CẢ cùng mất kết nối quá 1 phút (trước mốc tự tải lại 2 phút) → game ngừng:
    // mọi acc chờ như bảo trì. Mỗi 10 phút tải lại 1 acc để thử; có acc nào trong game mà kết nối được → chạy lại bình thường.
    private bool _gameDown;
    private DateTime _gameDownProbeAt;
    private int _gameDownProbeIdx;
    public static readonly TimeSpan GameDownAfter = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan GameDownProbeEvery = TimeSpan.FromMinutes(10);

    private void SuperviseGameDown(DateTime now, IReadOnlyList<GameSession> sessions)
    {
        int inGame = 0, offline = 0, online = 0;
        foreach (var s in sessions)
            s.Locked(c =>
            {
                if (c.Screen != "game") return;
                inGame++;
                if (c.OfflineSince is null) online++;
                else if (now - c.OfflineSince.Value > GameDownAfter) offline++;
            });
        if (!_gameDown && inGame >= 2 && offline == inGame)
        {
            _gameDown = true;
            _gameDownProbeAt = now;
            Log.Write($"game down: all {inGame} in-game sessions offline");
            foreach (var s in sessions) s.Locked(c => c.SetGameDown(true, now));
        }
        else if (_gameDown && online > 0)
        {
            _gameDown = false;
            Log.Write("game back: a session is online");
            foreach (var s in sessions) s.Locked(c => c.SetGameDown(false, now));
        }
        else if (_gameDown && now - _gameDownProbeAt > GameDownProbeEvery && sessions.Count > 0)
        {
            _gameDownProbeAt = now;
            sessions[_gameDownProbeIdx++ % sessions.Count].Locked(c => c.ProbeReload(now));
        }
    }

    private void SuperviseCho(DateTime now)
    {
        if (now - _choAt >= TimeSpan.FromMinutes(5))
            foreach (var s in Sessions)
            {
                bool ok = false;
                s.Locked(c => { if (c.Screen == "game" && !c.Away) { c.PostRaw(new { t = "choPeek" }); ok = true; } });
                if (ok) { _choAt = now; break; }
            }
        SuperviseChoSell(now);
    }

    private void LoadCho()
    {
        if (_cho is not null) return;
        _cho = new();
        var file = Path.Combine(AppPaths.DataDir, "cho.csv");
        if (!File.Exists(file)) return;
        var since = DateTime.UtcNow - ChoKeep;
        foreach (var line in File.ReadLines(file))
        {
            var f = SplitCsv(line);
            if (f.Count > 9 && f[0] == "add" && long.TryParse(f[2], out var id)
                && DateTime.TryParse(f[1], null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) && at >= since)
                _cho[id] = new ChoListing { Name = ChoName(f[9]), Cur = f[4].Length > 0 ? f[4] : "knb", Price = long.TryParse(f[3], out var p) ? p : 0, Het = long.TryParse(f[7], out var h) ? h : 0, Mine = f[8] == "1", At = at };
            else if (f.Count > 3 && f[0] == "gone" && long.TryParse(f[2], out var gid) && _cho.TryGetValue(gid, out var g)) { g.Open = false; g.Sold = f[3] == "1"; }
        }
    }

    private static List<string> SplitCsv(string line)
    {
        var res = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool q = false;
        foreach (var ch in line)
        {
            if (ch == '"') { q = !q; continue; }
            if (ch == ',' && !q) { res.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        res.Add(sb.ToString());
        return res;
    }

    private void OnChoSeen(JsonElement m)
    {
        if (!m.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            // Acc đọc bị lỗi (vd. "Chưa kết nối máy chủ" ngay sau khởi động): 2 phút nữa thử lại
            Log.Write("cho: " + (m.TryGetProperty("err", out var e) ? e.ToString() : "no rows"));
            _choAt = DateTime.Now - TimeSpan.FromMinutes(3);
            return;
        }
        long nowMs = m.TryGetProperty("now", out var nv) && nv.TryGetInt64(out var nn) ? nn : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static string Csv(string x) => "\"" + x.Replace("\"", "'").Replace(',', ' ') + "\"";
        lock (_choGate)
        {
            try
            {
                LoadCho();
                var open = _cho!.Where(x => x.Value.Open).ToList();
                if (rows.GetArrayLength() == 0 && open.Count > 5) return; // Chợ trả về rỗng bất thường: không coi là bán hết
                var utcNow = DateTime.UtcNow;
                var utc = utcNow.ToString("yyyy-MM-ddTHH:mmZ");
                var seen = new HashSet<long>();
                var lines = new List<string>();
                foreach (var r in rows.EnumerateArray())
                {
                    if (!r.TryGetProperty("id", out var idv) || !idv.TryGetInt64(out var id)) continue;
                    seen.Add(id);
                    if (_cho.ContainsKey(id)) continue;
                    long L(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
                    string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    bool mine = r.TryGetProperty("mine", out var mv) && mv.ValueKind == JsonValueKind.True;
                    _cho[id] = new ChoListing { Name = ChoName(S("n")), Cur = S("cur") is { Length: > 0 } cur ? cur : "knb", Price = L("p"), Het = L("h"), Mine = mine, At = utcNow };
                    lines.Add($"add,{utc},{id},{L("p")},{S("cur")},{Csv(S("s"))},{L("c")},{L("h")},{(mine ? 1 : 0)},{Csv(S("n"))}");
                }
                foreach (var (id, x) in open.Where(x => !seen.Contains(x.Key)))
                {
                    x.Open = false;
                    x.Sold = x.Het - nowMs > 5 * 60_000;
                    lines.Add($"gone,{utc},{id},{(x.Sold ? 1 : 0)}");
                }
                foreach (var old in _cho.Where(x => !x.Value.Open && x.Value.At < utcNow - ChoKeep).Select(x => x.Key).ToList()) _cho.Remove(old);
                if (lines.Count > 0) File.AppendAllLines(Path.Combine(AppPaths.DataDir, "cho.csv"), lines);
                _choSeenAt = DateTime.Now;
            }
            catch (Exception ex) { Log.Write("cho: " + ex.Message); }
        }
    }

    private Dictionary<string, (long P, long Floor, string Src)> ChoPrices()
    {
        Dictionary<string, long> manual;
        lock (_gate) manual = new(_settings.ChoPrices, StringComparer.OrdinalIgnoreCase);
        List<(string, long, bool, bool)> others;
        lock (_choGate)
        {
            LoadCho();
            others = _cho!.Values.Where(x => !x.Mine && x.Cur == "knb").Select(x => (x.Name, x.Price, x.Open, x.Sold)).ToList();
        }
        return ChoPricing.Table(others, manual);
    }

    // Acc chính bày bán mỗi 15 phút (đang trong game, ngoài đợt Boss – trang tự kiểm tra). Tắt bán thì vẫn đọc túi 30 phút
    // một lần để trang hiện danh sách Đồ phổ. Cần dữ liệu Chợ mới (đọc trong 20 phút qua).
    private void SuperviseChoSell(DateTime now)
    {
        bool on; string main; object[] chars;
        lock (_gate)
        {
            on = _settings.ChoSellOn;
            main = _settings.KnbMainName;
            // Phái + loại vũ khí chiêu chính của từng acc → giữ Đồ phổ đúng nhánh (agent.js dpKeepWhy)
            chars = _settings.Accounts.Where(a => !string.IsNullOrEmpty(a.Sect)).Select(a => (object)new { sect = a.Sect, eqt = a.MainEqt }).ToArray();
        }
        if (main.Length == 0 || now - _choSellAt < TimeSpan.FromMinutes(on ? 15 : 30) || now - _choSeenAt > TimeSpan.FromMinutes(20)) return;
        var prices = ChoPrices().ToDictionary(x => x.Key, x => new { p = x.Value.P, floor = x.Value.Floor, src = x.Value.Src });
        foreach (var s in Sessions)
        {
            bool ok = false;
            s.Locked(c =>
            {
                if (c.Account.CharName != main || c.Screen != "game" || c.Away || c.HtBusy) return;
                c.PostRaw(new { t = "choSell", arg = new { prices, chars, maxMine = 8, sell = on } });
                ok = true;
            });
            if (ok) { _choSellAt = now; return; }
        }
    }

    private void OnChoSellResult(JsonElement m)
    {
        var r = m.TryGetProperty("r", out var rv) ? rv.GetString() : "";
        if (r is "busy" or "boss-hk") { _choSellAt = DateTime.Now - TimeSpan.FromMinutes(12); return; }
        lock (_choGate) { _choItems = m; _choItemsAt = DateTime.Now; }
    }

    // 🏪 trên trang: bảng giá (món có trên Chợ 3 ngày qua) + Đồ phổ của acc chính
    public object ChoSnapshot()
    {
        var prices = ChoPrices();
        bool on; string main;
        lock (_gate) { on = _settings.ChoSellOn; main = _settings.KnbMainName; }
        lock (_choGate)
        {
            LoadCho();
            var rows = _cho!.Values.Where(x => !x.Mine && x.Price > 0 && x.Cur == "knb").GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g =>
            {
                var asks = g.Select(x => x.Price).OrderBy(x => x).ToList();
                var open = g.Where(x => x.Open).Select(x => x.Price).ToList();
                var sold = g.Where(x => x.Sold).Select(x => x.Price).OrderBy(x => x).ToList();
                prices.TryGetValue(g.Key, out var pr);
                return new
                {
                    n = g.Key, open = open.Count, min = open.Count > 0 ? open.Min() : 0, med = asks[asks.Count / 2], seen = asks.Count,
                    sold = sold.Count, soldMed = sold.Count > 0 ? sold[sold.Count / 2] : 0, p = pr.P, floor = pr.Floor, src = pr.Src ?? "",
                };
            }).OrderByDescending(x => x.sold).ThenByDescending(x => x.seen).ThenBy(x => x.n).ToList();
            return new
            {
                on, main, rows, items = _choItems, itemsAt = _choItemsAt == default ? null : _choItemsAt.ToString("HH:mm"),
                prices = prices.Select(x => new { n = x.Key, p = x.Value.P, floor = x.Value.Floor, src = x.Value.Src }),
                listings = _cho.Count, soldTotal = _cho.Values.Count(x => x.Sold),
            };
        }
    }

    public void ChoSetPrice(string name, long price)
    {
        lock (_gate)
        {
            if (price > 0) _settings.ChoPrices[ChoName(name)] = price; else _settings.ChoPrices.Remove(ChoName(name));
            _settingsDirty = true;
        }
        _choSellAt = DateTime.MinValue; // bày ở lượt sau, không chờ 15 phút
    }

    public void ChoSetOn(bool on)
    {
        lock (_gate) { _settings.ChoSellOn = on; _settingsDirty = true; }
        _choSellAt = DateTime.MinValue;
    }

    // 💱 Chuyển KNB giữa 2 acc (bảng trên dashboard): acc gửi gửi thư kèm đúng số KNB, acc nhận nhận thư ngay sau đó.
    // Lịch sử giữ 30 lần gần nhất (trong bộ nhớ).
    public sealed record KnbTransferRow(DateTime At, string From, string FromName, string To, long Amount, string Status, long Sent);
    private readonly List<KnbTransferRow> _knbTransfers = new();

    public IReadOnlyList<KnbTransferRow> KnbTransfers() { lock (_gate) return _knbTransfers.ToList(); }

    public string? KnbTransfer(string fromId, string to, long amount)
    {
        var sessions = Sessions;
        var from = sessions.FirstOrDefault(s => s.Account.Id == fromId);
        if (from is null) return "Không thấy acc gửi";
        to = (to ?? "").Trim();
        if (!sessions.Any(s => s.Account.CharName == to)) return "Acc nhận không phải acc của bạn trên server này";
        if (amount < 0) return "Số KNB không hợp lệ"; // 0 = tất cả
        var now = DateTime.Now;
        string r = "";
        string fromName = "";
        from.Locked(c => { r = c.TransferKnb(to, amount, now); fromName = c.Account.CharName ?? ""; });
        if (r != "send")
            return r switch
            {
                "not-in-game" => $"{fromName} không ở trong game",
                "game-down" => "Máy chủ game đang ngừng",
                "bad-target" => "Acc nhận không hợp lệ",
                "busy" => $"{fromName} đang gửi / nhận thư khác, thử lại sau ít phút",
                _ => r,
            };
        lock (_gate)
        {
            _knbTransfers.Insert(0, new KnbTransferRow(now, fromId, fromName, to, amount, "đang gửi", 0));
            if (_knbTransfers.Count > 30) _knbTransfers.RemoveAt(_knbTransfers.Count - 1);
        }
        Log.Write($"knb transfer: {fromId} → {to}: {amount}");
        return null;
    }

    private void OnKnbTransferred(string fromId, string to, long sent, string r)
    {
        lock (_gate)
        {
            var i = _knbTransfers.FindIndex(x => x.From == fromId && x.To == to && x.Status == "đang gửi");
            if (i >= 0) _knbTransfers[i] = _knbTransfers[i] with { Status = sent > 0 ? "đã gửi" : $"lỗi: {r}", Sent = sent };
        }
        Log.Write($"knb transfer: {fromId} → {to}: {r} sent={sent}");
        if (sent <= 0) return;
        var now = DateTime.Now;
        foreach (var s in Sessions) if (s.Account.CharName == to) s.Locked(c => c.CollectKnbSoon(now));
    }

    // 💰 Nút Gửi KNB: mọi acc khác gửi ngay phần KNB trên mức giữ lại về acc chính; acc chính nhận thư sau 3 phút
    public (string? Error, int Senders, string Main) KnbSendNow()
    {
        string main;
        lock (_gate) main = _settings.KnbMainName;
        if (main.Length == 0) return ("Chưa chọn acc chính (Cài đặt › 💰 KNB)", 0, "");
        var now = DateTime.Now;
        int senders = 0;
        bool mainIn = false;
        foreach (var s in Sessions)
            s.Locked(c =>
            {
                var r = c.SendKnbNow(now);
                if (r == "send") senders++;
                if (r == "collect") mainIn = true;
            });
        if (!mainIn) return ($"{main} không ở trong game – chưa nhận được thư", 0, main);
        if (senders == 0) return ("Không có acc nào khác đang trong game", 0, main);
        Log.Write($"knb: gửi ngay – {senders} acc gửi về {main}");
        return (null, senders, main);
    }

    public string? HorseScan(bool openChests)
    {
        if (_horses.Busy) return "Đang chạy, chờ xong đã";
        var (members, names) = HorseParty();
        if (members.Count == 0) return "Không có acc nào đang trong game";
        _ = Task.Run(() => _horses.ScanAsync(members, names, openChests));
        return null;
    }

    public string? HorseSend()
    {
        if (_horses.Phase != "ready") return "Chưa có danh sách chuyển – bấm Quét trước";
        var (members, names) = HorseParty();
        _ = Task.Run(() => _horses.SendAsync(members, names));
        return null;
    }

    public void HorseCancel() => _horses.Cancel();

    public object HorseSnapshot() => new
    {
        phase = _horses.Phase,
        at = _horses.UpdatedAt,
        lines = _horses.Lines,
        accounts = _horses.Accounts.Select(a => new { a.Id, name = a.CharName, a.Result, a.Have, a.Total, spares = a.Spares.Count }),
        plan = _horses.Plan.Select(p => new { from = p.FromName, to = p.ToName, horse = p.Horse.Name, locked = p.Horse.Locked, inStable = p.Horse.Where == "st" }),
        sales = _horses.Sales.GroupBy(x => x.CharName).Select(g => new
        {
            name = g.Key,
            count = g.Count(),
            horses = string.Join(", ", g.GroupBy(x => x.Horse.Name).Select(x => x.Count() > 1 ? $"{x.Key} ×{x.Count()}" : x.Key)),
        }),
    };

    // Nhập mật khẩu hàng loạt (lệnh --import-credentials), dùng khi chuyển từ bản Desktop sang
    public static int ImportCredentials(IEnumerable<(string Id, string User, string Password)> items)
    {
        var store = new CredentialStore(AppPaths.CredentialsFile, new AesKeyFileProtector(Path.Combine(AppPaths.DataDir, "secret.key")));
        int n = 0;
        foreach (var (id, user, pass) in items)
        {
            store.Set(id, user, pass);
            n++;
        }
        return n;
    }

    public async ValueTask DisposeAsync()
    {
        _loopCts?.Cancel();
        if (_loop is not null) { try { await _loop; } catch (OperationCanceledException) { } }
        foreach (var s in Sessions) await s.DisposeAsync(); // lưu dữ liệu trình duyệt rồi đóng
        SaveSettings();
        if (_browser is not null) await _browser.CloseAsync();
        _playwright?.Dispose();
        Log.Write("server stopped");
    }
}

public sealed record KiteConfigRequest(bool? On, string? Direction, int? Distance, int? Interval, int? FleeHp,
    int? Crowd = null, int? PauseMs = null);

public sealed record SettingsUpdate(
    string? KiteDirection, int? KiteDistance, int? KiteInterval,
    bool? AutoDungeon, bool? AutoQuest, string? AutoFallback, int? TowerRest, bool? AutoAssassin = null,
    bool? AutoBoat = null, bool? AutoWeekBoss = null, bool? EventTeacher = null, int? EventTeacherCap = null,
    bool? EventTeacherExchange = null, bool? DailyKnb = null, bool? BuffTtl = null, bool? BuffTtlSpecial = null, bool? BuffQht = null,
    bool? GuildShop = null, bool? GuildLdt = null, bool? GuildTbkToken = null, bool? GuildPhucDuyen = null, bool? GuildTtsp = null, bool? GuildThbt = null, int? GuildDonateCap = null,
    bool? AutoSellJunk = null, int? AutoSellFreeSlots = null,
    int? GuildDailyAmount = null, int? GuildDonateReserve = null, bool? GuildFurnace = null,
    bool? GuildWeekAlert = null, string? KnbMainName = null, int? KnbKeep = null, bool? KnbSendOn = null, bool? KnbOpenBig = null,
    int? KiteFleeHp = null, int? KiteCrowd = null, int? KitePauseMs = null, bool? GuildKnbOn = null, int? GuildKnbAmount = null, bool? JewelSwapOn = null,
    bool? GuildLandOn = null, bool? AuctionOn = null, int? AuctionMaxKnb = null, bool? RebornOn = null,
    bool? HoanOn = null, bool? HoanTower = null, bool? HoanBoss = null, int? HoanKeepPoints = null,
    bool? GsOn = null, bool? GsRedOn = null, int? GsRedKnbDay = null, int? GsGoldKeepVan = null,
    int? GsRedBelowLv = null, bool? PdOpenOn = null, bool? HtOn = null, int? HtHourVn = null, int? HtToVn = null);
