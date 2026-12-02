using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteMapper;

/// <summary>
/// 2.4G 에어마우스 리모컨(620A:0407) 전용 리매퍼 — Interception(선택적 필터) 버전.
///
/// 안전 설계:
///  - 필터 predicate 가 "리모컨 하드웨어 ID(620A:0407)" 장치에만 1을 반환한다.
///    -> 물리 키보드는 드라이버를 거치지 않고 그대로 통과. 이 앱이 죽어도 영향 없음.
///  - 루프에서 예외가 나면 즉시 interception_destroy_context() 로 필터를 해제한다.
///  - 리모컨이 나중에 연결되면 10초마다 장치 번호를 다시 스캔한다.
/// </summary>
internal static class Program
{
    internal static readonly string AppDir = AppContext.BaseDirectory;
    internal static readonly string ConfigPath = Path.Combine(AppDir, "config.json");
    internal static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteMapper", "mapper.log");

    internal static Config Cfg = new();
    internal static bool Enabled = true;

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const ushort FILTER_KEY_ALL = 0xFFFF;
    private const ushort KEY_UP = 0x01;
    private const ushort KEY_E0 = 0x02;

    private const int MaxKeyboardDevices = 10;
    private const int MaxMouseDevices = 20;
    private static readonly HashSet<int> RemoteDevices = new();
    private static bool _leftSwallowed;

    private static Form _window;
    private static NotifyIcon _tray;
    private static ToolStripMenuItem _toggleItem;
    private static InterceptionPredicate _predicate;
    private static IntPtr _ctx = IntPtr.Zero;
    private static readonly HashSet<int> SwallowedScans = new();
    private static readonly ConcurrentDictionary<int, CancellationTokenSource> Repeats = new();
    private static readonly ConcurrentDictionary<int, string> HeldButtons = new();
    private static readonly Dictionary<int, long> LastTapMs = new();
    private static readonly HashSet<int> _capsSwallowed = new();
    private static Dictionary<int, string> _capsMap = new();
    private static bool _capsHeld;
    private static bool _capsUsed;
    private static CancellationTokenSource _autoScroll;
    private static int _autoDir;
    private static readonly object LogLock = new();

    [STAThread]
    private static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("UNHANDLED " + e.ExceptionObject);
        using var mutex = new Mutex(true, "RemoteMapper.SingleInstance", out bool isNew);
        if (!isNew) return;

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
        timeBeginPeriod(1); // 타이머 해상도 1ms (스크롤 끊김 감소)
        if (args.Contains("--console"))
        {
            AllocConsole();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        }

        LoadConfig(createIfMissing: true);
        Log($"시작(Interception, 선택적 필터). 장치 {Cfg.Device.Vid}:{Cfg.Device.Pid}");

        try
        {
            _window = new HiddenWindow();
            IntPtr hwnd = _window.Handle;
            if (!RegisterHotKey(hwnd, 1, MOD_CONTROL | MOD_ALT, 0x52))
                Log("전역 단축키 등록 실패");

            BuildTray();
            StartCapture();
            Log("준비 완료.");
            Application.Run(_window);
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex);
            ReleaseFilter();
        }

        ReleaseFilter();
        _tray?.Dispose();
    }

    // ---------------- Interception ----------------

    private static void StartCapture()
    {
        new Thread(CaptureLoop) { IsBackground = true, Name = "interception" }.Start();
        Log("Interception 캡처 스레드 시작");
    }

    private static void ReleaseFilter()
    {
        if (_ctx != IntPtr.Zero)
        {
            interception_destroy_context(_ctx);
            _ctx = IntPtr.Zero;
            Log("필터 해제");
        }
    }

    private static int DeviceFilter(int device) => RemoteDevices.Contains(device) ? 1 : 0;

    private static void RescanLoop()
    {
        while (true)
        {
            Thread.Sleep(10000);
            try { if (_ctx != IntPtr.Zero) ScanRemoteDevices(); } catch { }
        }
    }

    private static bool ScanRemoteDevices()
    {
        bool changed = false;
        var buffer = new byte[1024];
        for (int d = 1; d <= MaxMouseDevices; d++)
        {
            bool isKbd = interception_is_keyboard(d) != 0;
            bool isMouse = interception_is_mouse(d) != 0;
            if (!isKbd && !isMouse) continue;

            Array.Clear(buffer, 0, buffer.Length);
            interception_get_hardware_id(_ctx, d, buffer, (uint)buffer.Length);
            var hw = Encoding.Unicode.GetString(buffer).TrimEnd('\0');
            bool match = !string.IsNullOrEmpty(hw) &&
                         hw.Contains($"VID_{Cfg.Device.Vid}", StringComparison.OrdinalIgnoreCase) &&
                         hw.Contains($"PID_{Cfg.Device.Pid}", StringComparison.OrdinalIgnoreCase);

            bool had = RemoteDevices.Contains(d);
            if (had) RemoteDevices.Remove(d);
            if (match) RemoteDevices.Add(d);

            if (had != match)
            {
                changed = true;
                Log($"장치 {d} ({(isKbd ? "kbd" : "mouse")}): {hw} {(match ? "<= 리모컨" : "")}");
            }
        }
        return changed;
    }

    private static void CaptureLoop()
    {
        var stroke = new Stroke();
        try
        {
            // Interception 컨텍스트는 생성/필터/receive 를 같은 스레드에서 해야 안전하다.
            _ctx = interception_create_context();
            if (_ctx == IntPtr.Zero) { Log("interception_create_context 실패"); return; }

            ScanRemoteDevices();
            _predicate = DeviceFilter;
            interception_set_filter(_ctx, _predicate, 0xFFFF);
            Log("Interception 필터 등록 (리모컨 장치만)");

            while (true)
            {
                int device = interception_wait_with_timeout(_ctx, 2000);
                if (device <= 0)
                {
                    // 리모컨이 늦게 연결되거나 장치 번호가 바뀐 경우 다시 스캔해서 필터 갱신
                    if (ScanRemoteDevices())
                        interception_set_filter(_ctx, _predicate, 0xFFFF);
                    continue;
                }
                if (interception_receive(_ctx, device, ref stroke, 1) <= 0) continue;

                if (interception_is_mouse(device) != 0)
                {
                    HandleMouseStroke(device, ref stroke);
                    continue;
                }

                bool down = (stroke.state & KEY_UP) == 0;
                int vk = ScanToVk(stroke.code, (stroke.state & KEY_E0) != 0);
                if (Cfg.Debug) Log($"STROKE dev={device} code=0x{stroke.code:X2} state=0x{stroke.state:X} vk=0x{vk:X2} down={down}");

                // ---- Caps Lock 레이어 (Caps + 키 = F1~F12) ----
                if (vk == 0x14 && _capsMap.Count > 0)
                {
                    if (down)
                    {
                        if (_capsHeld) continue; // 자동반복 무시
                        _capsHeld = true;
                        _capsUsed = false;
                        SwallowedScans.Add(stroke.code);
                    }
                    else
                    {
                        if (!_capsHeld) continue;
                        _capsHeld = false;
                        _capsSwallowed.Clear();
                        SwallowedScans.Remove(stroke.code);
                        if (!_capsUsed) SendCombo("CapsLock"); // 단독 탭 = 원래 캡스락
                    }
                    continue;
                }

                if (_capsHeld && vk != 0 && _capsMap.TryGetValue(vk, out var capsTarget))
                {
                    if (down)
                    {
                        if (_capsSwallowed.Add(stroke.code))
                        {
                            _capsUsed = true;
                            SendCombo(capsTarget);
                            Log($"caps:0x{vk:X2} -> {capsTarget}");
                        }
                    }
                    else _capsSwallowed.Remove(stroke.code);
                    continue;
                }

                var sig = $"key:{vk:X2}";
                var binding = vk != 0 ? Find(sig) : null;
                bool remap = binding != null && Enabled &&
                             !string.Equals(binding.Action?.Type ?? "none", "none", StringComparison.OrdinalIgnoreCase);

                if (remap)
                {
                    if (down)
                    {
                        if (!SwallowedScans.Add(stroke.code)) continue; // 키 자동반복 무시
                        if (!TryStartHold(binding, sig, stroke.code))
                            ExecutePressed(binding, sig, stroke.code);
                    }
                    else
                    {
                        FinishHold(stroke.code);
                        ExecuteReleased(binding, sig, stroke.code);
                        SwallowedScans.Remove(stroke.code);
                    }
                    continue;
                }

                if (SwallowedScans.Contains(stroke.code))
                {
                    if (!down) SwallowedScans.Remove(stroke.code);
                    continue;
                }

                interception_send(_ctx, device, ref stroke, 1);
            }
        }
        catch (Exception ex)
        {
            Log("캡처 루프 예외 -> 필터 해제: " + ex.Message);
            ReleaseFilter();
        }
    }

    private static void HandleMouseStroke(int device, ref Stroke stroke)
    {
        // MouseStroke: state@0, flags@2, rolling@4, x@8, y@12, information@16
        ushort state = stroke.code;

        bool leftDown = (state & 0x0001) != 0;
        bool leftUp = (state & 0x0002) != 0;

        if (leftDown)
        {
            var b = Find("mouse:1");
            bool remap = b != null && Enabled &&
                         !string.Equals(b.Action?.Type ?? "none", "none", StringComparison.OrdinalIgnoreCase);
            if (remap)
            {
                _leftSwallowed = true;
                ExecuteClick(b, "mouse:1");
                return;
            }
        }
        else if (leftUp && _leftSwallowed)
        {
            _leftSwallowed = false;
            return;
        }

        interception_send(_ctx, device, ref stroke, 1);
    }

    private static int ScanToVk(int scan, bool extended)
    {
        if (extended)
        {
            switch (scan)
            {
                case 0x48: return 0x26;
                case 0x50: return 0x28;
                case 0x4B: return 0x25;
                case 0x4D: return 0x27;
                case 0x47: return 0x24;
                case 0x4F: return 0x23;
                case 0x49: return 0x21;
                case 0x51: return 0x22;
                case 0x53: return 0x2E;
                case 0x52: return 0x2D;
                case 0x5D: return 0x5D;
                case 0x1C: return 0x0D;
            }
        }
        return (int)MapVirtualKeyW((uint)scan, 1);
    }

    // ---------------- 설정 ----------------

    internal static void LoadConfig(bool createIfMissing)
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                if (!createIfMissing) return;
                var def = Config.CreateDefault();
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(def,
                    new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
            }

            var json = File.ReadAllText(ConfigPath);
            var opts = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString,
            };
            Cfg = JsonSerializer.Deserialize<Config>(json, opts) ?? Config.CreateDefault();
            Cfg.Bindings ??= new List<Binding>();
            if (string.IsNullOrWhiteSpace(Cfg.Device?.Vid) || string.IsNullOrWhiteSpace(Cfg.Device?.Pid))
                Cfg.Device = new DeviceId { Vid = "620A", Pid = "0407" };
            Enabled = Cfg.Enabled;

            _capsMap = new Dictionary<int, string>();
            if (Cfg.CapsLayer?.Enabled != false && Cfg.CapsLayer?.Map != null)
            {
                foreach (var kv in Cfg.CapsLayer.Map)
                {
                    if (int.TryParse(kv.Key, System.Globalization.NumberStyles.HexNumber, null, out int k))
                        _capsMap[k] = kv.Value;
                }
            }
            UpdateToggleText();
            Log($"설정 로드: {ConfigPath}");
        }
        catch (Exception ex)
        {
            Log($"설정 로드 실패: {ex.Message}");
        }
    }

    private static Binding Find(string sig) =>
        Cfg.Bindings.FirstOrDefault(b => b.Enabled &&
            string.Equals(Norm(b.Match ?? ""), sig, StringComparison.OrdinalIgnoreCase));

    private static string Norm(string match)
    {
        var m = (match ?? "").Trim();
        if (m.StartsWith("key:", StringComparison.OrdinalIgnoreCase))
        {
            var v = m[4..].Trim();
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) v = v[2..];
            return "key:" + v.ToUpperInvariant();
        }
        if (m.StartsWith("mouse:", StringComparison.OrdinalIgnoreCase))
            return "mouse:" + m[6..].Trim().ToUpperInvariant();
        return m;
    }

    private sealed class HoldState
    {
        public CancellationTokenSource Cts;
        public bool Fired;
        public Binding Normal;
        public string Sig;
    }

    private static readonly Dictionary<int, HoldState> Holds = new();

    // 같은 키에 "key:XXhold" 바인딩이 있으면: 짧게 = 원래 액션, 길게(holdMs) = hold 액션
    private static bool TryStartHold(Binding b, string sig, int scan)
    {
        var hold = Find($"{sig}hold");
        if (hold == null || !Enabled) return false;
        if (!string.Equals(hold.Action?.Type ?? "none", "send", StringComparison.OrdinalIgnoreCase)) return false;

        var st = new HoldState { Cts = new CancellationTokenSource(), Normal = b, Sig = sig };
        Holds[scan] = st;

        int ms = hold.Action.HoldMs > 0 ? hold.Action.HoldMs : 600;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ms, st.Cts.Token);
                if (st.Cts.IsCancellationRequested) return;
                st.Fired = true;
                ExecutePressed(hold, $"{sig}hold", -100 - scan);
                Log($"{sig} 길게 -> {hold.Action.Keys}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("홀드 오류: " + ex.Message); }
        });
        return true;
    }

    private static void FinishHold(int scan)
    {
        if (!Holds.TryGetValue(scan, out var st)) return;
        Holds.Remove(scan);
        try { st.Cts.Cancel(); st.Cts.Dispose(); } catch { }
        if (!st.Fired) ExecutePressed(st.Normal, st.Sig, scan);
    }

    private static void ExecutePressed(Binding b, string sig, int scan)
    {
        if (!Enabled) return;
        try
        {
            switch ((b.Action?.Type ?? "none").ToLowerInvariant())
            {
                case "send":
                    SendCombo(b.Action.Keys);
                    Log($"{sig} [{b.Name}] -> send {b.Action.Keys}");
                    if (b.Action.Repeat)
                        StartRepeat(scan, () => SendCombo(b.Action.Keys), b.Action.InitialDelayMs, b.Action.IntervalMs);
                    break;
                case "scroll":
                    HandleScrollPress(b.Action, sig, scan);
                    break;
                case "mousebutton":
                    HeldButtons[scan] = b.Action.Button ?? "right";
                    SendMouseButton(HeldButtons[scan], down: true);
                    Log($"{sig} [{b.Name}] -> {HeldButtons[scan]} down");
                    break;
                case "run":
                    Process.Start(new ProcessStartInfo(b.Action.Path, b.Action.Args ?? "") { UseShellExecute = true });
                    Log($"{sig} [{b.Name}] -> run {b.Action.Path} {b.Action.Args}");
                    break;
            }
        }
        catch (Exception ex) { Log($"{sig} 실행 실패: {ex.Message}"); }
    }

    private static void ExecuteClick(Binding b, string sig)
    {
        int id = -Math.Abs(Environment.TickCount);
        ExecutePressed(b, sig, id);
        ExecuteReleased(b, sig, id);
    }

    private static void ExecuteReleased(Binding b, string sig, int scan)
    {
        StopRepeat(scan);
        if (HeldButtons.TryRemove(scan, out var button))
        {
            SendMouseButton(button, down: false);
            Log($"{sig} [{b.Name}] -> {button} up");
        }
    }

    // 더블탭 = 자동 스크롤 토글, 한 번 탭 = 1회 스크롤(+자동 정지)
    private static void HandleScrollPress(ActionSpec a, string sig, int scan)
    {
        int dir = Math.Sign(a.Step == 0 ? 120 : a.Step);
        long now = Environment.TickCount64;
        bool dbl = LastTapMs.TryGetValue(scan, out long t) && now - t <= 420;
        LastTapMs[scan] = now;

        if (dbl && a.DoubleTapAuto)
        {
            StopRepeat(scan);
            if (_autoDir == dir) { StopAutoScroll(); Log($"{sig} 자동 스크롤 정지"); }
            else StartAutoScroll(dir, a, sig);
            return;
        }

        if (_autoDir != 0) StopAutoScroll();
        StartScroll(scan, a);
        Log($"{sig} [{a.Type}] -> scroll {a.Step}{(dbl ? " (dbl)" : "")}");
    }

    private static void StartAutoScroll(int dir, ActionSpec a, string sig)
    {
        StopAutoScroll();
        var cts = new CancellationTokenSource();
        _autoScroll = cts;
        _autoDir = dir;

        int step = a.AutoStep > 0 ? a.AutoStep : 30;
        int interval = a.AutoIntervalMs > 0 ? a.AutoIntervalMs : 90;

        Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    SendMouseWheel(dir * step);
                    await Task.Delay(Math.Max(5, interval), cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("자동 스크롤 오류: " + ex.Message); }
        });
        Log($"{sig} 자동 스크롤 시작 dir={dir} step={step} interval={interval}ms");
    }

    private static void StopAutoScroll()
    {
        if (_autoScroll != null)
        {
            try { _autoScroll.Cancel(); _autoScroll.Dispose(); } catch { }
            _autoScroll = null;
        }
        _autoDir = 0;
    }

    // 짧게 눌러도 1회는 즉시 스크롤하고, 누르고 있으면 S자(가속→일정) 곡선으로 빨라진다.
    private static void StartScroll(int scan, ActionSpec a)
    {
        StopRepeat(scan);
        var cts = new CancellationTokenSource();
        Repeats[scan] = cts;

        int dir = Math.Sign(a.Step == 0 ? 120 : a.Step);
        int initialStep = Math.Abs(a.Step == 0 ? 120 : a.Step);
        int maxStep = a.MaxStep > 0 ? a.MaxStep : initialStep * 2;
        int startInterval = a.StartIntervalMs > 0 ? a.StartIntervalMs : 100;
        int minInterval = a.MinIntervalMs > 0 ? a.MinIntervalMs : 30;
        int rampMs = a.RampMs > 0 ? a.RampMs : 700;

        Task.Run(async () =>
        {
            try
            {
                SendMouseWheel(dir * initialStep); // 짧은 탭 = 1회 스크롤
                double elapsed = 0;
                while (!cts.IsCancellationRequested)
                {
                    double p = Math.Min(1.0, elapsed / rampMs);
                    double e = p * p * (3 - 2 * p); // smoothstep
                    int interval = (int)(startInterval - (startInterval - minInterval) * e);
                    int delta = (int)(initialStep + (maxStep - initialStep) * e);

                    await Task.Delay(Math.Max(1, interval), cts.Token);
                    SendMouseWheel(dir * Math.Max(1, delta));
                    elapsed += interval;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("스크롤 오류: " + ex.Message); }
        });
    }

    private static void StartRepeat(int scan, Action tick, int initialDelayMs, int intervalMs)
    {
        StopRepeat(scan);
        var cts = new CancellationTokenSource();
        Repeats[scan] = cts;
        Task.Run(async () =>
        {
            try
            {
                if (initialDelayMs > 0) await Task.Delay(initialDelayMs, cts.Token);
                while (!cts.IsCancellationRequested)
                {
                    tick();
                    await Task.Delay(intervalMs, cts.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("반복 실행 오류: " + ex.Message); }
        });
    }

    private static void StopRepeat(int scan)
    {
        if (Repeats.TryRemove(scan, out var cts))
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
    }

    private static void SendMouseWheel(int delta)
    {
        var input = new INPUT
        {
            type = 0,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = 0x0800, // MOUSEEVENTF_WHEEL
                    mouseData = unchecked((uint)delta),
                },
            },
        };
        var arr = new[] { input };
        SendInput(1, arr, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseButton(string button, bool down)
    {
        uint flag = (button ?? "right").ToLowerInvariant() switch
        {
            "left" => down ? 0x0002u : 0x0004u,
            "middle" => down ? 0x0020u : 0x0040u,
            _ => down ? 0x0008u : 0x0010u, // right
        };
        var input = new INPUT
        {
            type = 0,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } },
        };
        var arr = new[] { input };
        SendInput(1, arr, Marshal.SizeOf<INPUT>());
    }

    // ---------------- 트레이 ----------------

    private static void BuildTray()
    {
        _tray = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true,
            Text = "Remote Mapper",
        };

        var menu = new ContextMenuStrip();
        _toggleItem = new ToolStripMenuItem("사용 중", null, (_, _) => ToggleEnabled());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripMenuItem("설정 다시 읽기", null, (_, _) => LoadConfig(false)));
        menu.Items.Add(new ToolStripMenuItem("로그 열기", null, (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(LogPath) { UseShellExecute = true }); } catch { }
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("종료", null, (_, _) => Application.Exit()));
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ToggleEnabled();
        UpdateToggleText();
    }

    private static void ToggleEnabled()
    {
        Enabled = !Enabled;
        if (!Enabled) StopAutoScroll();
        UpdateToggleText();
        Log(Enabled ? "활성화" : "일시중지");
    }

    private static void UpdateToggleText()
    {
        if (_toggleItem == null) return;
        _toggleItem.Text = Enabled ? "사용 중 (끄기)" : "일시중지됨 (켜기)";
        _toggleItem.Checked = Enabled;
    }

    // ---------------- 입력 주입 ----------------

    internal static void SendCombo(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return;
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<ushort>();
        ushort main = 0;
        foreach (var p in parts)
        {
            if (!KeyVk.TryGetValue(p, out var vk)) { Log($"알 수 없는 키 이름: {p}"); return; }
            if (vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C) mods.Add(vk);
            else main = vk;
        }
        if (main == 0) return;

        var inputs = new List<INPUT>();
        foreach (var m in mods) inputs.Add(KeyInput(m, false));
        inputs.Add(KeyInput(main, false));
        inputs.Add(KeyInput(main, true));
        for (int i = mods.Count - 1; i >= 0; i--) inputs.Add(KeyInput(mods[i], true));

        var arr = inputs.ToArray();
        uint sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        if (sent != arr.Length) Log($"SendInput 실패 {Marshal.GetLastWin32Error()} ({sent}/{arr.Length})");
    }

    private static INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = 1,
        U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? 0x0002u : 0u } },
    };

    internal static readonly Dictionary<string, ushort> KeyVk = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Ctrl"] = 0x11, ["Control"] = 0x11, ["Alt"] = 0x12, ["Shift"] = 0x10, ["Win"] = 0x5B,
        ["Enter"] = 0x0D, ["Return"] = 0x0D, ["Esc"] = 0x1B, ["Escape"] = 0x1B, ["Space"] = 0x20,
        ["Tab"] = 0x09, ["Backspace"] = 0x08, ["Delete"] = 0x2E, ["Insert"] = 0x2D,
        ["Up"] = 0x26, ["Down"] = 0x28, ["Left"] = 0x25, ["Right"] = 0x27,
        ["Home"] = 0x24, ["End"] = 0x23, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        ["MediaPlayPause"] = 0xB3, ["MediaNext"] = 0xB0, ["MediaPrev"] = 0xB1, ["MediaStop"] = 0xB2,
        ["VolumeUp"] = 0xAF, ["VolumeDown"] = 0xAE, ["VolumeMute"] = 0xAD,
        ["BrowserBack"] = 0xA6, ["BrowserForward"] = 0xA7, ["BrowserHome"] = 0xAC,
        ["Sleep"] = 0x5F, ["PrintScreen"] = 0x2C, ["Menu"] = 0x5D,
        ["CapsLock"] = 0x14, ["Caps"] = 0x14,
    };

    static Program()
    {
        for (char c = 'A'; c <= 'Z'; c++) KeyVk[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++) KeyVk[c.ToString()] = c;
        for (int i = 1; i <= 24; i++) KeyVk["F" + i] = (ushort)(0x6F + i);
    }

    // ---------------- 공용 ----------------

    internal static void Log(string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {msg}";
        lock (LogLock)
        {
            try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch { }
        }
        try { Console.WriteLine(line); } catch { }
    }

    private sealed class HiddenWindow : Form
    {
        public HiddenWindow()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            Opacity = 0;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == 1) ToggleEnabled();
            base.WndProc(ref m);
        }
    }

    internal sealed class Config
    {
        public DeviceId Device { get; set; } = new();
        public bool Enabled { get; set; } = true;
        public bool Debug { get; set; }

        public CapsLayerSpec CapsLayer { get; set; } = new();

        [JsonPropertyName("bindings")]
        public List<Binding> Bindings { get; set; } = new();

        public static Config CreateDefault() => new()
        {
            Device = new DeviceId { Vid = "620A", Pid = "0407" },
            Enabled = true,
            Bindings = new List<Binding>
            {
                new() { Name = "위", Match = "key:26", Action = new ActionSpec { Type = "none" } },
                new() { Name = "아래", Match = "key:28", Action = new ActionSpec { Type = "none" } },
                new() { Name = "왼쪽", Match = "key:25", Action = new ActionSpec { Type = "none" } },
                new() { Name = "오른쪽", Match = "key:27", Action = new ActionSpec { Type = "none" } },
                new() { Name = "OK", Match = "key:0D", Action = new ActionSpec { Type = "none" } },
                new() { Name = "메뉴", Match = "key:5D", Action = new ActionSpec { Type = "none" } },
            },
        };
    }

    internal sealed class DeviceId
    {
        public string Vid { get; set; } = "620A";
        public string Pid { get; set; } = "0407";
    }

    internal sealed class CapsLayerSpec
    {
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("map")]
        public Dictionary<string, string> Map { get; set; } = new();
    }

    internal sealed class Binding
    {
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string Match { get; set; } = "";
        public ActionSpec Action { get; set; } = new();
    }

    internal sealed class ActionSpec
    {
        public string Type { get; set; } = "none";
        public string Keys { get; set; }
        public string Path { get; set; }
        public string Args { get; set; }

        // send: 눌고 있는 동안 반복
        public bool Repeat { get; set; }
        public int InitialDelayMs { get; set; }
        public int IntervalMs { get; set; }

        // scroll: 첫 스텝(짧은 탭)과 최대 스텝, 가속 곡선
        public int Step { get; set; } = 120;
        public int MaxStep { get; set; } = 240;
        public int StartIntervalMs { get; set; } = 100;
        public int MinIntervalMs { get; set; } = 30;
        public int RampMs { get; set; } = 700;

        // 더블탭 자동 스크롤
        public bool DoubleTapAuto { get; set; }
        public int AutoStep { get; set; } = 30;
        public int AutoIntervalMs { get; set; } = 90;

        // hold: 길게 누르는 시간(ms)
        public int HoldMs { get; set; } = 600;

        // mousebutton: left / right / middle
        public string Button { get; set; }
    }

    // ---------------- P/Invoke ----------------

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Stroke
    {
        // 키보드: code@0, state@2, information@4
        // 마우스: state@0, flags@2, rolling@4, x@8, y@12, information@16
        [FieldOffset(0)] public ushort code;
        [FieldOffset(2)] public ushort state;
        [FieldOffset(4)] public ushort rolling;
        [FieldOffset(8)] public int x;
        [FieldOffset(12)] public int y;
        [FieldOffset(16)] public uint information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private delegate int InterceptionPredicate(int device);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr interception_create_context();

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void interception_destroy_context(IntPtr context);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void interception_set_filter(IntPtr context, InterceptionPredicate predicate, ushort filter);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_receive(IntPtr context, int device, ref Stroke stroke, uint nstroke);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_wait(IntPtr context);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_wait_with_timeout(IntPtr context, uint milliseconds);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_send(IntPtr context, int device, ref Stroke stroke, uint nstroke);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_is_keyboard(int device);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int interception_is_mouse(int device);

    [DllImport("interception.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern ushort interception_get_hardware_id(IntPtr context, int device, byte[] buffer, uint size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);
}

