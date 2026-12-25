using System.Collections.Concurrent;
using System.Diagnostics;

namespace MuseDivePc;

/// <summary>
/// Executes AdvLink command lines like the MuseDive firmware's advp_cmd.c:
/// same verbs and reply texts, one constant vector per stroke (because iOS
/// accelerates by report speed). v0.1.2: the report interval is shortened by
/// SpeedScale (default 1.5x, i.e. 8 ms -> ~5.3 ms) while the delta per report
/// is unchanged, so the pointer travels the same distance, just sooner.
/// SpeedScale 1.0 restores the exact firmware pacing. Click stays 60 ms.
/// </summary>
internal sealed class Commander
{
    private const double BaseStepMs = 8.0;
    public const double DefaultSpeedScale = 1.5;
    public const double MinSpeedScale = 0.5;
    public const double MaxSpeedScale = 3.0;
    private const int DefaultSpeed = 10;
    private const int MaxSpeed = 40;
    private const int MaxMoveUnits = 4000;
    private const int ClickMs = 60;
    private const int KeyMs = 30;
    private const int TypeBudgetMs = 4000;
    private const int IdleReleaseMs = 5000;

    private readonly Board _board;
    private readonly BlockingCollection<(string Line, bool Local)> _queue = new(6);
    private readonly Thread _worker;
    private byte _buttons;
    private byte _modifiers;
    private readonly byte[] _keys = new byte[6];
    private bool _failed;
    private long _lastReportAtMs;
    private long _releaseAtMs; // 0 = none
    private readonly (string Id, string Text)[] _replies = new (string, string)[8];
    private int _replyNext;
    private readonly object _speedLock = new();
    private double _speedScale = DefaultSpeedScale;

    /// <summary>Report-rate multiplier. 1.0 = firmware pacing (8 ms/report).</summary>
    public double SpeedScale
    {
        get { lock (_speedLock) return _speedScale; }
        set { lock (_speedLock) _speedScale = Math.Clamp(value, MinSpeedScale, MaxSpeedScale); }
    }

    private double StepMs => BaseStepMs / SpeedScale;

    public event Action<string>? Log;

    public Commander(Board board, double speedScale = DefaultSpeedScale)
    {
        _board = board;
        SpeedScale = speedScale;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "advp-hid" };
    }

    public void Start() => _worker.Start();

    /// <summary>Queue an app line "&lt;id&gt; &lt;command&gt;". False when the queue is full.</summary>
    public bool Enqueue(string line) => _queue.TryAdd((line, false));

    /// <summary>Queue a local test command body (no id); the reply is printed, not notified.</summary>
    public bool EnqueueLocal(string body) => _queue.TryAdd(($"local {body}", true));

    private void WorkerLoop()
    {
        while (true)
        {
            // Never let an unexpected exception kill command handling silently:
            // log it, drop any held buttons/keys, and keep serving the queue.
            try
            {
                WorkerStep();
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[cmd] worker error (continuing): {ex.GetType().Name}: {ex.Message}");
                _buttons = 0;
                _modifiers = 0;
                Array.Clear(_keys);
                _releaseAtMs = 0;
                _failed = true; // idle-release path retries ReleaseAll once HID is back
                Thread.Sleep(50);
            }
        }
    }

    private void WorkerStep()
    {
        if (_queue.TryTake(out var item, 50))
        {
            var line = item.Line;
            var space = line.IndexOf(' ');
            string output;
            if (space <= 0 || space >= 12)
            {
                output = $"{line[..Math.Min(11, line.Length)]} err missing request id";
            }
            else
            {
                var id = line[..space];
                var body = line[(space + 1)..];
                var reply = Run(body);
                output = $"{id} {reply}";
                if (!body.StartsWith("result", StringComparison.Ordinal))
                {
                    _replies[_replyNext++ % 8] = (id, reply);
                }
            }
            if (item.Local) Log?.Invoke($"[test] {output}");
            else if (!_board.SendReply(output)) Log?.Invoke($"[cmd] reply not delivered: {output}");
            else Log?.Invoke($"[cmd] -> {output}");
        }

        var now = NowMs();
        var timedOut = _releaseAtMs != 0 && now >= _releaseAtMs;
        var forgotten = _buttons != 0 && _releaseAtMs == 0 && now - _lastReportAtMs > IdleReleaseMs;
        if ((timedOut || forgotten || (_failed && _board.HidReady)) && _board.HidReady)
        {
            _failed = false;
            ReleaseAll();
        }
    }

    private static long NowMs() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    /// <summary>Deadline sleep: Task.Delay/Thread.Sleep alone are too coarse for ms pacing.</summary>
    private static void SleepMs(double ms) =>
        SleepUntil(Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * ms / 1000.0));

    private static void SleepUntil(long deadline)
    {
        while (true)
        {
            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            var remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
            if (remainingMs > 2) Thread.Sleep((int)remainingMs - 1);
            else Thread.SpinWait(200);
        }
    }

    // ---------- HID report helpers (retry for 100 ms like the firmware) ----------

    private void Mouse(sbyte dx, sbyte dy, sbyte wheel, sbyte pan)
    {
        var start = NowMs();
        while (!_failed && !_board.SendMouse(_buttons, dx, dy, wheel, pan))
        {
            if (!_board.HidReady || NowMs() - start > 100) _failed = true;
            else Thread.Sleep(1);
        }
        _lastReportAtMs = NowMs();
    }

    private void Keyboard()
    {
        var start = NowMs();
        while (!_failed && !_board.SendKeyboard(_modifiers, _keys))
        {
            if (!_board.HidReady || NowMs() - start > 100) _failed = true;
            else Thread.Sleep(1);
        }
        _lastReportAtMs = NowMs();
    }

    private void ReleaseAll()
    {
        _buttons = 0;
        _modifiers = 0;
        Array.Clear(_keys);
        _releaseAtMs = 0;
        Mouse(0, 0, 0, 0);
        Keyboard();
        _board.SendConsumer(0);
    }

    private void MovePaced(long dx, long dy, long speed)
    {
        speed = Math.Clamp(speed, 1, MaxSpeed);
        var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
        var n = (long)Math.Ceiling(distance / speed);
        long sentX = 0, sentY = 0;
        // Deadline pacing (not sleep-after-send) so send overhead does not
        // stretch the interval; if we fall a full interval behind, rebase
        // instead of bursting queued reports at the iPhone.
        var intervalTicks = (long)(Stopwatch.Frequency * StepMs / 1000.0);
        var nextAt = Stopwatch.GetTimestamp();
        for (long i = 1; i <= n && !_failed; i++)
        {
            // Rounding is carried report to report so the sum is exactly (dx, dy).
            var x = dx * i / n - sentX;
            var y = dy * i / n - sentY;
            sentX += x;
            sentY += y;
            Mouse((sbyte)x, (sbyte)y, 0, 0);
            nextAt += intervalTicks;
            var now = Stopwatch.GetTimestamp();
            if (nextAt < now - intervalTicks) nextAt = now;
            SleepUntil(nextAt);
        }
    }

    private void Home(bool down)
    {
        // Left first, then along the left edge: pushing along the top edge from the
        // right opened Control Center on the real board.
        // Corner-seeking: overshoot is harmless here, so scale the interval too.
        var homeMs = Math.Max(2.0, 4.0 / SpeedScale);
        for (var i = 0; i < 25 && !_failed; i++) { Mouse(-127, 0, 0, 0); SleepMs(homeMs); }
        for (var i = 0; i < 10 && !_failed; i++) { Mouse(0, down ? (sbyte)127 : (sbyte)-127, 0, 0); SleepMs(homeMs); }
    }

    private bool PressToken(string token)
    {
        (string Name, byte Usage, byte Modifier)[] named =
        {
            ("enter", 0x28, 0), ("esc", 0x29, 0), ("backspace", 0x2A, 0), ("tab", 0x2B, 0),
            ("space", 0x2C, 0), ("right", 0x4F, 0), ("left", 0x50, 0), ("down", 0x51, 0),
            ("up", 0x52, 0), ("ctrl", 0, 0x01), ("shift", 0, 0x02), ("alt", 0, 0x04),
            ("cmd", 0, 0x08),
        };
        byte usage = 0;
        var found = false;
        foreach (var entry in named)
        {
            if (token != entry.Name) continue;
            usage = entry.Usage;
            _modifiers |= entry.Modifier;
            found = true;
            break;
        }
        if (!found)
        {
            if (token.Length != 1 || !HidData.AsciiKey(token[0], out usage, out var shift))
                return false;
            if (shift) _modifiers |= 0x02;
        }
        for (var i = 0; usage != 0 && i < 6; i++)
        {
            if (_keys[i] == 0) { _keys[i] = usage; break; }
        }
        Keyboard();
        return true;
    }

    // ---------- command dispatch ----------

    private string Run(string line)
    {
        var space = line.IndexOf(' ');
        var verb = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..];
        if (verb.Length >= 12) return "err unknown command";

        var numbers = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long Number(int index, long fallback) =>
            index < numbers.Length && long.TryParse(numbers[index], out var value) ? value : fallback;
        var a = Number(0, 0);
        var b = Number(1, 0);
        var c = Number(2, DefaultSpeed);

        switch (verb)
        {
            case "result":
                foreach (var (id, text) in _replies)
                    if (rest.Length > 0 && id == rest) return $"ok {text}";
                return "err unknown id (not among the last 8 replies)";
            case "enroll.open":
            {
                if (rest.Length == 0) return $"ok {_board.EnrollOpen(60)}";
                if (int.TryParse(rest, out var seconds) && seconds is >= 1 and <= 120)
                    return $"ok {_board.EnrollOpen(seconds)}";
                return "err usage: enroll.open [SECONDS] (1-120)";
            }
            case "ping":
                return "ok";
            case "pace":
                return "ok 3";
        }

        if (!_board.HidReady) return "err Bluetooth HID not paired";

        var stroke = verb is "move" or "flick";
        if (stroke && (a is < -MaxMoveUnits or > MaxMoveUnits || b is < -MaxMoveUnits or > MaxMoveUnits))
            return $"err out of range (max {MaxMoveUnits})";

        _failed = false;
        switch (verb)
        {
            case "reset":
                ReleaseAll();
                break;
            case "home":
                Home(rest == "down");
                break;
            case "move":
                MovePaced(a, b, c);
                break;
            case "click":
                _buttons |= 1; Mouse(0, 0, 0, 0);
                SleepMs(ClickMs);
                _buttons &= unchecked((byte)~1); Mouse(0, 0, 0, 0);
                break;
            case "press":
                _releaseAtMs = 0;
                _buttons |= 1; Mouse(0, 0, 0, 0);
                break;
            case "press_for":
                if (a is < 1 or > 60000) return "err usage: press_for MS (1-60000)";
                _buttons |= 1; Mouse(0, 0, 0, 0);
                _releaseAtMs = NowMs() + a;
                break;
            case "release":
                _releaseAtMs = 0;
                _buttons &= unchecked((byte)~1); Mouse(0, 0, 0, 0);
                break;
            case "flick":
                _releaseAtMs = 0;
                _buttons |= 1; Mouse(0, 0, 0, 0);
                MovePaced(a, b, c);
                _buttons &= unchecked((byte)~1); Mouse(0, 0, 0, 0);
                break;
            case "scroll":
                Mouse(0, 0, ClampSbyte(a), ClampSbyte(b));
                break;
            case "key":
                if (rest == "eject")
                {
                    // Consumer Eject shows/hides the on-screen keyboard.
                    if (!_board.SendConsumer(0x00B8)) _failed = true;
                    SleepMs(40);
                    _board.SendConsumer(0);
                }
                else
                {
                    var known = true;
                    foreach (var token in rest.Split('+'))
                    {
                        if (!PressToken(token)) { known = false; break; }
                    }
                    SleepMs(KeyMs);
                    _modifiers = 0;
                    Array.Clear(_keys);
                    Keyboard();
                    if (!known) return "err unknown key";
                }
                break;
            case "type":
            {
                var start = NowMs();
                var typed = 0;
                string? why = null;
                for (; typed < rest.Length; typed++)
                {
                    if (_failed) { why = "hid-failed"; break; }
                    if (NowMs() - start > TypeBudgetMs) { why = "budget"; break; }
                    if (!HidData.AsciiKey(rest[typed], out var usage, out var shift))
                    {
                        // HID typing is ASCII-only; Japanese goes via the keyboard extension.
                        why = "non-ascii";
                        break;
                    }
                    _modifiers = shift ? (byte)0x02 : (byte)0;
                    _keys[0] = usage;
                    Keyboard();
                    SleepMs(StepMs);
                    _modifiers = 0;
                    _keys[0] = 0;
                    Keyboard();
                    SleepMs(StepMs);
                }
                if (typed < rest.Length)
                    return $"err typed {typed} of {rest.Length}: {why ?? "hid-failed"}";
                break;
            }
            default:
                return "err unknown command";
        }
        return _failed ? "err Bluetooth HID report failed" : "ok";
    }

    private static sbyte ClampSbyte(long value) => (sbyte)Math.Clamp(value, -127, 127);
}
