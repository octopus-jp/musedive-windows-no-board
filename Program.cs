using System.Runtime.InteropServices;

namespace MuseDivePc;

/// <summary>
/// MuseDivePc: makes this Windows PC pretend to be the ESP32 board MuseDive expects,
/// so no board has to be bought. Publishes AdvLink + BLE HID (mouse/keyboard) and
/// executes the app's commands as HID reports to the paired iPhone.
/// </summary>
internal static class Program
{
    /// <summary>Single source of truth for the release version (keep csproj in sync).</summary>
    public const string Version = "0.1.3";

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint periodMs);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint periodMs);

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var requireEncryption = !args.Contains("--plain");
        var trustEnabled = !args.Contains("--no-trust");
        var speedScale = ParseSpeedArg(args);
        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        // Sub-8 ms report pacing needs a finer Windows timer than the 15.6 ms default.
        timeBeginPeriod(1);
        try
        {
            using var board = new Board(requireEncryption, trustEnabled);
            var commander = new Commander(board, speedScale);
            board.Log += Log;
            commander.Log += Log;
            board.CommandReceived += (line, _) =>
            {
                if (!commander.Enqueue(line)) Log("[cmd] queue full, dropped");
            };

            Log($"MuseDivePc {Version} — Windows PCをMuseDiveのESP32基板代わりにする");
            if (!requireEncryption) Log("[warn] --plain: 暗号化なし（デバッグ用。iOSのHIDは通常つながらない）");
            if (!trustEnabled) Log("[warn] --no-trust: どの端末からのコマンドも受ける");
            Log($"[speed] ポインタ速度 x{commander.SpeedScale:0.0}（レポート間隔 {8.0 / commander.SpeedScale:0.0}ms、1.0で従来通り。コンソール speed <倍率> で変更）");
            if (board.TrustedPhones.Count > 0)
                Log($"[trust] trusted phones: {board.TrustedPhones.Count} (forgetで消せる)");

            await board.StartAsync();
            commander.Start();
            Log("準備完了。広告はHID+AdvLink同時（v0.1.0方式）。iPhone設定>BluetoothでこのPCをペアリングし、AssistiveTouchをオンにして、MuseDiveアプリでボードを探す。");
            Log("コンソールコマンド: status / speed [倍率] / test <command> / adv <both|auto|hid|advlink> / forget / help / quit");

            using var stopped = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stopped.Set();
            };

            // Console loop on a background thread so Ctrl+C still works while blocked.
            var consoleThread = new Thread(() =>
            {
                while (!stopped.IsSet)
                {
                    var line = Console.ReadLine();
                    if (line is null) { stopped.Set(); return; }
                    HandleConsole(line.Trim(), board, commander, stopped);
                }
            })
            { IsBackground = true, Name = "console" };
            consoleThread.Start();

            stopped.Wait();
            Log("終了する");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"[fatal] {ex.Message}");
            return 1;
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private static void HandleConsole(
        string line, Board board, Commander commander, ManualResetEventSlim stopped)
    {
        if (line.Length == 0) return;
        var space = line.IndexOf(' ');
        var verb = space < 0 ? line : line[..space];
        var rest = space < 0 ? "" : line[(space + 1)..];
        switch (verb)
        {
            case "quit":
            case "exit":
                stopped.Set();
                break;
            case "status":
                Log($"[status] {board.DescribeState()} speed=x{commander.SpeedScale:0.0}");
                break;
            case "speed":
                if (rest.Length == 0)
                    Log($"[speed] 現在 x{commander.SpeedScale:0.0}（レポート間隔 {8.0 / commander.SpeedScale:0.0}ms）。変更: speed 1.0 / 1.5 / 2.0（0.5〜3.0）");
                else if (double.TryParse(rest, System.Globalization.NumberStyles.Float,
                             System.Globalization.CultureInfo.InvariantCulture, out var scale)
                         && scale is >= Commander.MinSpeedScale and <= Commander.MaxSpeedScale)
                {
                    commander.SpeedScale = scale;
                    Log($"[speed] x{commander.SpeedScale:0.0} に変更（レポート間隔 {8.0 / commander.SpeedScale:0.0}ms）。タップがずれるようなら speed 1.0 に戻す");
                }
                else Log("使い方: speed <0.5〜3.0>（例: speed 1.5。1.0=従来の基板と同じ間隔）");
                break;
            case "adv":
                if (rest is "auto" or "hid" or "advlink" or "both") board.SetAdvMode(rest);
                else Log("使い方: adv both（同時広告、既定） / adv auto（4秒交代、実験的） / adv hid（設定ペアリング用に固定） / adv advlink（アプリ検索用に固定）");
                break;
            case "forget":
                board.ForgetTrusted();
                Log("iPhone側でも設定>BluetoothでこのPCを「このデバイスの登録を解除」してから再ペアリングすること");
                break;
            case "test":
                if (rest.Length == 0) Log("使い方: test move 100 0 / test click / test type hello / test home");
                else if (!commander.EnqueueLocal(rest)) Log("[test] queue full");
                break;
            case "help":
                PrintHelp();
                break;
            default:
                Log($"不明なコマンド: {verb}（helpで一覧）");
                break;
        }
    }

    private static double ParseSpeedArg(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            string? value = null;
            if (args[i] == "--speed" && i + 1 < args.Length) value = args[i + 1];
            else if (args[i].StartsWith("--speed=", StringComparison.Ordinal)) value = args[i][8..];
            if (value is not null
                && double.TryParse(value, System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.InvariantCulture, out var scale)
                && scale is >= Commander.MinSpeedScale and <= Commander.MaxSpeedScale)
                return scale;
            if (value is not null)
                Log($"[warn] --speed {value} は範囲外（0.5〜3.0）。既定 x{Commander.DefaultSpeedScale:0.0} で起動");
        }
        return Commander.DefaultSpeedScale;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            MuseDivePc — Windows PCをMuseDiveのESP32基板代わりにする

            使い方: MuseDivePc.exe [--plain] [--no-trust] [--speed <倍率>]
              --plain     暗号化を要求しない（デバッグ用）
              --no-trust  最初のiPhoneだけを信頼する仕組みを切る
              --speed     ポインタ速度の倍率 0.5〜3.0（既定1.5、1.0=従来通り）

            実行中コンソール:
              status          接続・購読・hid状態・速度を表示
              speed [倍率]    ポインタ速度を表示／変更（0.5〜3.0、既定1.5）
              test <command>  HIDテスト（例: test move 100 0 / test click / test type hello）
              adv <mode>      広告モード both（既定）/auto/hid/advlink
              forget          信頼したiPhoneを忘れる
              quit            終了
            """);
    }

    private static void Log(string message) =>
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
}
