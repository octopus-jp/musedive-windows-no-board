using System.Collections.Concurrent;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace MuseDivePc;

/// <summary>
/// Publishes the three GATT services an ESP32 running the MuseDive firmware would:
/// AdvLink (app commands), HID over GATT (mouse/keyboard/consumer) and Battery.
/// One Windows process, three GattServiceProviders, one shared advertisement.
/// </summary>
internal sealed class Board : IDisposable
{
    private readonly GattProtectionLevel _protection;
    private readonly bool _trustEnabled;
    private readonly string _trustFile;
    private readonly object _trustLock = new();
    private readonly List<string> _trusted = new();
    private DateTimeOffset _enrollUntil = DateTimeOffset.MinValue;

    private readonly ConcurrentDictionary<string, BluetoothLEDevice> _devices = new();
    private readonly List<GattServiceProvider> _providers = new();
    private GattServiceProvider? _advLinkProvider;
    private GattServiceProvider? _hidProvider;
    private Timer? _advTimer;
    private readonly object _advLock = new();
    // Default "both": the v0.1.0 way, proven on real hardware. The v0.1.1
    // alternating mode ("auto") broke command delivery on the real device
    // (StopAdvertising threw, AdvLink never came up), so it is opt-in only.
    private string _advMode = "both"; // both | auto | hid | advlink
    private bool _advPhaseHid = true;
    private string _advCurrent = "none";
    private string _advLastError = "";
    private GattLocalCharacteristic? _reply;
    private GattLocalCharacteristic? _status;
    private GattLocalCharacteristic? _mouseInput;
    private GattLocalCharacteristic? _keyboardInput;
    private GattLocalCharacteristic? _consumerInput;
    private byte _keyboardLeds;
    private byte _protocolMode = 1; // report protocol
    private Timer? _statusTimer;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    /// <summary>Raised for every command line from a trusted phone: (line, sessionId).</summary>
    public event Action<string, string>? CommandReceived;
    public event Action<string>? Log;

    public Board(bool requireEncryption, bool trustEnabled)
    {
        _protection = requireEncryption
            ? GattProtectionLevel.EncryptionRequired
            : GattProtectionLevel.Plain;
        _trustEnabled = trustEnabled;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseDivePc");
        Directory.CreateDirectory(dir);
        _trustFile = Path.Combine(dir, "trusted-phones.txt");
        LoadTrust();
    }

    private void Say(string message) => Log?.Invoke(message);

    // ---------- trust (mirrors the firmware's enrolment rules, simplified) ----------

    private void LoadTrust()
    {
        try
        {
            if (File.Exists(_trustFile))
                _trusted.AddRange(File.ReadAllLines(_trustFile).Where(l => l.Trim().Length > 0));
        }
        catch (Exception ex) { Say($"[trust] could not read trust file: {ex.Message}"); }
    }

    private void SaveTrust()
    {
        try { File.WriteAllLines(_trustFile, _trusted); }
        catch (Exception ex) { Say($"[trust] could not save trust file: {ex.Message}"); }
    }

    public IReadOnlyList<string> TrustedPhones
    {
        get { lock (_trustLock) return _trusted.ToArray(); }
    }

    public void ForgetTrusted()
    {
        lock (_trustLock) { _trusted.Clear(); SaveTrust(); }
        Say("[trust] forgot every trusted phone; the next phone to connect becomes trusted");
    }

    /// <summary>Opens the enrolment window; returns the seconds opened.</summary>
    public int EnrollOpen(int seconds)
    {
        lock (_trustLock) _enrollUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
        Say($"[trust] enrolment window open for {seconds}s");
        return seconds;
    }

    /// <summary>
    /// True when this session may drive the board. The first phone ever seen enrols
    /// itself (same as the firmware); later phones need an open enrolment window.
    /// </summary>
    private bool IsTrusted(string sessionId, bool enrollIfAllowed)
    {
        if (!_trustEnabled) return true;
        lock (_trustLock)
        {
            if (_trusted.Contains(sessionId)) return true;
            var windowOpen = DateTimeOffset.UtcNow < _enrollUntil;
            if (enrollIfAllowed && (_trusted.Count == 0 || windowOpen))
            {
                _trusted.Add(sessionId);
                while (_trusted.Count > 4) _trusted.RemoveAt(0);
                _enrollUntil = DateTimeOffset.MinValue;
                SaveTrust();
                Say($"[trust] enrolled phone {Short(sessionId)} ({_trusted.Count} trusted)");
                return true;
            }
            return false;
        }
    }

    private static string Short(string sessionId) =>
        sessionId.Length <= 24 ? sessionId : "..." + sessionId[^24..];

    // ---------- startup ----------

    public async Task StartAsync()
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync()
            ?? throw new InvalidOperationException(
                "Bluetoothアダプタが見つからない。Bluetoothがオンか確認して。");
        Say($"[ble] adapter LE={adapter.IsLowEnergySupported} Peripheral={adapter.IsPeripheralRoleSupported}");
        if (!adapter.IsPeripheralRoleSupported)
            throw new NotSupportedException(
                "このBluetoothアダプタはLEペリフェラルロール非対応。PCを基板代わりにできない。" +
                "（Peripheral=False。別のBluetoothドングルが必要）");
        try
        {
            var radio = await adapter.GetRadioAsync();
            Say($"[ble] radio state={radio.State}");
            if (radio.State != RadioState.On)
                Say("[ble] 警告: Bluetoothがオンになっていない");
        }
        catch (Exception ex) { Say($"[ble] radio check failed: {ex.Message}"); }

        var advLink = await CreateProviderAsync("AdvLink", HidData.AdvLinkService);
        await BuildAdvLinkAsync(advLink.Service);
        var hid = await CreateProviderAsync("HID 0x1812", HidData.HidService);
        await BuildHidAsync(hid.Service);
        var battery = await CreateProviderAsync("Battery 0x180F", HidData.BatteryService);
        await BuildBatteryAsync(battery.Service);
        _advLinkProvider = advLink;
        _hidProvider = hid;

        // Windows owns ONE shared 31-byte advertisement for every advertising provider
        // and silently omits what does not fit. Measured on BleHid, Windows puts flags,
        // 0x180A, the advertised service UUIDs and the PC name in it. AdvLink (128-bit,
        // 18 bytes with header) + HID (0x1812) + 0x180A + flags + name overflows 31
        // bytes, so something gets dropped -- in the first real-device test the PC
        // never appeared in iOS Settings > Bluetooth at all. The ESP32 firmware fits
        // both UUIDs only because it controls every byte and puts the name in the scan
        // response; WinRT gives no such control.
        //
        // v0.1.1 tried alternating (4 s HID only / 4 s AdvLink only) to dodge the
        // overflow, but on the real device that broke everything: Windows aborts a
        // provider's advertising on its own (e.g. when a connection lands), the
        // next StopAdvertising then throws, and because the old code ran both
        // providers in one try block, AdvLink never started -- HID connected but
        // app commands got no answer. v0.1.0's simultaneous advertising worked
        // end to end on the same hardware, so "both" is the default again and
        // alternating is opt-in via the console (`adv auto`).
        //
        // The 4 s timer stays as a watchdog in every mode: if Windows aborts a
        // provider's advertising, ApplyAdvertising restarts it, so the board
        // stays findable across disconnects. Battery is never advertised.
        foreach (var (name, provider) in new[] { ("AdvLink", advLink), ("HID", hid) })
        {
            provider.AdvertisementStatusChanged += (sender, args) =>
                Say($"[adv] {name} status={args.Status} error={args.Error}");
        }
        CheckAdvertisingPolicy();
        Say($"[ble] advertising as \"{Environment.MachineName}\" (PC name), HID+AdvLink同時広告（v0.1.0方式）");
        Say("[ble] 交代広告を試す場合のみコンソールで adv auto");
        ApplyAdvertising();
        _advTimer = new Timer(_ => ApplyAdvertising(), null, 4000, 4000);

        // The firmware pushes the status JSON once a second; the app also polls it.
        _statusTimer = new Timer(_ => PushStatus(), null, 1000, 1000);
    }

    /// <summary>Console/diagnostic override: auto | hid | advlink | both.</summary>
    public void SetAdvMode(string mode)
    {
        lock (_advLock) _advMode = mode;
        Say($"[adv] mode -> {mode}");
        ApplyAdvertising(force: true);
    }

    public string AdvState
    {
        get { lock (_advLock) return $"advMode={_advMode} advertising={_advCurrent}"; }
    }

    private bool AnyLiveConnection() =>
        LiveSubscribers(_reply) + LiveSubscribers(_status) + LiveSubscribers(_mouseInput) +
        LiveSubscribers(_keyboardInput) + LiveSubscribers(_consumerInput) > 0 ||
        _devices.Values.Any(d => d.ConnectionStatus == BluetoothConnectionStatus.Connected);

    private void ApplyAdvertising(bool force = false)
    {
        if (_advLinkProvider is null || _hidProvider is null) return;
        string want;
        lock (_advLock)
        {
            want = _advMode switch
            {
                "hid" => "hid",
                "advlink" => "advlink",
                "auto" => AnyLiveConnection() ? "advlink" : (_advPhaseHid ? "hid" : "advlink"),
                _ => "both",
            };
            if (_advMode == "auto" && !AnyLiveConnection()) _advPhaseHid = !_advPhaseHid;
        }
        var wantHid = want is "hid" or "both";
        var wantAdvLink = want is "advlink" or "both";

        // Start what is wanted before stopping what is not, and handle each
        // provider independently: Windows aborts advertising by itself (on
        // connect, on radio changes), and StopAdvertising on a provider that is
        // not advertising throws. The old single-try version let that exception
        // skip the other provider's StartAdvertising, and had already recorded
        // the target state, so it never retried -- HID up, AdvLink dead, app
        // commands unanswered. Here the actual AdvertisementStatus is the
        // source of truth and the 4 s watchdog retries until reality matches.
        var changed = false;
        if (wantHid) changed |= SetAdvertising("HID", _hidProvider, true);
        if (wantAdvLink) changed |= SetAdvertising("AdvLink", _advLinkProvider, true);
        if (!wantHid) changed |= SetAdvertising("HID", _hidProvider, false);
        if (!wantAdvLink) changed |= SetAdvertising("AdvLink", _advLinkProvider, false);

        lock (_advLock)
        {
            if (force || changed || _advCurrent != want)
                Say($"[adv] now advertising: {want}" +
                    (want == "hid" ? " (iPhone設定>Bluetoothで探すフェーズ)" :
                     want == "advlink" ? " (MuseDiveアプリで探すフェーズ)" :
                     " (HID+AdvLink同時、v0.1.0方式)"));
            _advCurrent = want;
        }
    }

    /// <summary>Drive one provider toward the wanted advertising state.
    /// Returns true if a start/stop was issued. Never throws.</summary>
    private bool SetAdvertising(string name, GattServiceProvider provider, bool on)
    {
        try
        {
            var status = provider.AdvertisementStatus;
            if (on && status != GattServiceProviderAdvertisementStatus.Started)
            {
                provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
                {
                    IsConnectable = true,
                    IsDiscoverable = true,
                });
                return true;
            }
            if (!on && status == GattServiceProviderAdvertisementStatus.Started)
            {
                provider.StopAdvertising();
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            // Log each distinct failure once; the watchdog retries every 4 s
            // and would otherwise spam the console.
            var message = $"[adv] {name} {(on ? "start" : "stop")} failed " +
                          $"(status={provider.AdvertisementStatus}): {ex.Message}";
            lock (_advLock)
            {
                if (_advLastError != message) { _advLastError = message; Say(message); }
            }
            return false;
        }
    }

    private void CheckAdvertisingPolicy()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Policies\Microsoft\Bluetooth");
            var value = key?.GetValue("AllowAdvertising");
            if (value is int allowed && allowed == 0)
                Say("[adv] 警告: ポリシー AllowAdvertising=0 で広告が禁止されている。このPCでは見えない");
        }
        catch { /* policy key absent is the normal case */ }
    }

    private async Task<GattServiceProvider> CreateProviderAsync(string name, Guid uuid)
    {
        var result = await GattServiceProvider.CreateAsync(uuid);
        Say($"[ble] {name} service: {result.Error}");
        if (result.Error != BluetoothError.Success)
            throw new InvalidOperationException($"{name}サービスを作れない: {result.Error}");
        _providers.Add(result.ServiceProvider);
        return result.ServiceProvider;
    }

    private async Task<GattLocalCharacteristic> CreateCharAsync(
        string name, GattLocalService service, Guid uuid,
        GattCharacteristicProperties properties,
        GattProtectionLevel? readProtection = null,
        GattProtectionLevel? writeProtection = null)
    {
        var parameters = new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = properties,
            ReadProtectionLevel = readProtection ?? _protection,
            WriteProtectionLevel = writeProtection ?? _protection,
            UserDescription = name,
        };
        var result = await service.CreateCharacteristicAsync(uuid, parameters);
        Say($"[ble]   {name}: {result.Error}");
        if (result.Error != BluetoothError.Success)
            throw new InvalidOperationException($"{name}特性を作れない: {result.Error}");
        return result.Characteristic;
    }

    private async Task AddReportReferenceAsync(
        GattLocalCharacteristic characteristic, byte reportId, byte reportType, string name)
    {
        var parameters = new GattLocalDescriptorParameters
        {
            ReadProtectionLevel = GattProtectionLevel.Plain,
            StaticValue = Buffer(new[] { reportId, reportType }),
        };
        var result = await characteristic.CreateDescriptorAsync(HidData.ReportReference, parameters);
        Say($"[ble]   {name} report-reference: {result.Error}");
        if (result.Error != BluetoothError.Success)
            throw new InvalidOperationException($"{name}のReport Referenceを作れない: {result.Error}");
    }

    // ---------- AdvLink service ----------

    private async Task BuildAdvLinkAsync(GattLocalService service)
    {
        var command = await CreateCharAsync("AdvLink command", service, HidData.AdvLinkCommand,
            GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse);
        command.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var sessionId = args.Session.DeviceId.Id;
            var line = Encoding.UTF8.GetString(Bytes(request.Value)).TrimEnd('\r', '\n');
            if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
            if (line.Length == 0) return;
            if (!IsTrusted(sessionId, enrollIfAllowed: true))
            {
                Say($"[cmd] ignored command from untrusted phone {Short(sessionId)}");
                return;
            }
            Say($"[cmd] {line}");
            CommandReceived?.Invoke(line, sessionId);
        };

        // Reply/status stay Plain so the app can subscribe before pairing, exactly like
        // the firmware (its CCCDs are unencrypted). The command write is the boundary.
        _reply = await CreateCharAsync("AdvLink reply", service, HidData.AdvLinkReply,
            GattCharacteristicProperties.Notify,
            readProtection: GattProtectionLevel.Plain, writeProtection: GattProtectionLevel.Plain);
        WatchSubscribers(_reply, "reply");

        _status = await CreateCharAsync("AdvLink status", service, HidData.AdvLinkStatus,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
            readProtection: GattProtectionLevel.Plain, writeProtection: GattProtectionLevel.Plain);
        _status.ReadRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var trusted = IsTrusted(args.Session.DeviceId.Id, enrollIfAllowed: true);
            request.RespondWithValue(Buffer(Encoding.UTF8.GetBytes(
                trusted ? StatusJson() : "{}")));
        };
        WatchSubscribers(_status, "status");

        // Reading this encrypted characteristic is what makes iOS start pairing
        // (see AdvLink.swift in the MuseDive app).
        var net = await CreateCharAsync("AdvLink net", service, HidData.AdvLinkNet,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Write);
        net.ReadRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var trusted = IsTrusted(args.Session.DeviceId.Id, enrollIfAllowed: true);
            Say($"[ble] net read by {Short(args.Session.DeviceId.Id)} trusted={trusted}");
            request.RespondWithValue(Buffer(Encoding.UTF8.GetBytes(
                trusted ? "{\"mode\":\"muse\"}" : "{}")));
        };
        net.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
        };
    }

    // ---------- HID service ----------

    private async Task BuildHidAsync(GattLocalService service)
    {
        var info = await CreateCharAsync("HID information", service, HidData.HidInformation,
            GattCharacteristicProperties.Read, readProtection: GattProtectionLevel.Plain);
        info.ReadRequested += (_, args) => RespondRead(args, HidData.HidInformationValue);

        var map = await CreateCharAsync("Report map", service, HidData.ReportMap,
            GattCharacteristicProperties.Read);
        map.ReadRequested += (_, args) => RespondRead(args, HidData.ReportMapValue);

        var control = await CreateCharAsync("HID control point", service, HidData.HidControlPoint,
            GattCharacteristicProperties.WriteWithoutResponse);
        control.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var value = Bytes(request.Value);
            Say($"[hid] control point <- {(value.Length > 0 ? value[0].ToString("X2") : "empty")}");
        };

        var protocol = await CreateCharAsync("Protocol mode", service, HidData.ProtocolMode,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.WriteWithoutResponse);
        protocol.ReadRequested += (_, args) => RespondRead(args, new[] { _protocolMode });
        protocol.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var value = Bytes(request.Value);
            if (value.Length > 0) _protocolMode = value[0];
            Say($"[hid] protocol mode -> {(_protocolMode == 0 ? "boot" : "report")}");
        };

        _mouseInput = await CreateInputReportAsync(service, "Mouse input",
            HidData.MouseReportId, () => new byte[5]);
        _keyboardInput = await CreateInputReportAsync(service, "Keyboard input",
            HidData.KeyboardReportId, () => new byte[8]);
        _consumerInput = await CreateInputReportAsync(service, "Consumer input",
            HidData.ConsumerReportId, () => new byte[2]);

        var leds = await CreateCharAsync("Keyboard LED output", service, HidData.Report,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Write |
            GattCharacteristicProperties.WriteWithoutResponse);
        leds.ReadRequested += (_, args) => RespondRead(args, new[] { _keyboardLeds });
        leds.WriteRequested += async (_, args) =>
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            var value = Bytes(request.Value);
            if (value.Length > 0) _keyboardLeds = value[0];
            if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
        };
        await AddReportReferenceAsync(leds, HidData.KeyboardReportId,
            HidData.ReportTypeOutput, "Keyboard LED output");
    }

    private async Task<GattLocalCharacteristic> CreateInputReportAsync(
        GattLocalService service, string name, byte reportId, Func<byte[]> emptyReport)
    {
        var characteristic = await CreateCharAsync(name, service, HidData.Report,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify);
        characteristic.ReadRequested += (_, args) => RespondRead(args, emptyReport());
        WatchSubscribers(characteristic, name);
        await AddReportReferenceAsync(characteristic, reportId, HidData.ReportTypeInput, name);
        return characteristic;
    }

    private async Task BuildBatteryAsync(GattLocalService service)
    {
        var level = await CreateCharAsync("Battery level", service, HidData.BatteryLevel,
            GattCharacteristicProperties.Read | GattCharacteristicProperties.Notify,
            readProtection: GattProtectionLevel.Plain);
        level.ReadRequested += (_, args) => RespondRead(args, new byte[] { 100 });
    }

    private void RespondRead(GattReadRequestedEventArgs args, byte[] value)
    {
        // Fire-and-forget with deferral, same pattern as other WinRT GATT servers.
        _ = RespondReadAsync(args, value);
    }

    private async Task RespondReadAsync(GattReadRequestedEventArgs args, byte[] value)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var request = await args.GetRequestAsync();
            request.RespondWithValue(Buffer(value));
        }
        catch (Exception ex) { Say($"[ble] read respond failed: {ex.Message}"); }
    }

    // ---------- subscribers / liveness ----------

    private void WatchSubscribers(GattLocalCharacteristic characteristic, string name)
    {
        characteristic.SubscribedClientsChanged += (sender, _) =>
        {
            Say($"[subs] {name}: {sender.SubscribedClients.Count} subscriber(s)");
            foreach (var client in sender.SubscribedClients)
                _ = TrackDeviceAsync(client.Session.DeviceId.Id);
            PushStatus();
        };
    }

    private async Task TrackDeviceAsync(string sessionId)
    {
        if (_devices.ContainsKey(sessionId)) return;
        try
        {
            var device = await BluetoothLEDevice.FromIdAsync(sessionId);
            if (device is null) return;
            if (_devices.TryAdd(sessionId, device))
            {
                device.ConnectionStatusChanged += (sender, _) =>
                    Say($"[link] {Short(sessionId)} -> {sender.ConnectionStatus}");
                Say($"[link] tracking {Short(sessionId)} name=\"{device.Name}\" status={device.ConnectionStatus}");
            }
        }
        catch (Exception ex) { Say($"[link] track failed: {ex.Message}"); }
    }

    // WinRT keeps a bonded host's CCCD entry after the ACL drops, so a subscriber only
    // counts while its device is not known to be disconnected.
    private bool IsLive(string sessionId) =>
        !_devices.TryGetValue(sessionId, out var device) ||
        device.ConnectionStatus == BluetoothConnectionStatus.Connected;

    private int LiveSubscribers(GattLocalCharacteristic? characteristic) =>
        characteristic?.SubscribedClients.Count(c => IsLive(c.Session.DeviceId.Id)) ?? 0;

    /// <summary>True when iOS's HID host is subscribed to the mouse report (firmware's "hid":"ok").</summary>
    public bool HidReady =>
        _mouseInput is not null &&
        _mouseInput.SubscribedClients.Any(c =>
            IsLive(c.Session.DeviceId.Id) && IsTrusted(c.Session.DeviceId.Id, enrollIfAllowed: false));

    public string StatusJson()
    {
        var up = (long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds;
        var mtu = 23;
        foreach (var characteristic in new[] { _reply, _status, _mouseInput })
        {
            if (characteristic is null) continue;
            foreach (var client in characteristic.SubscribedClients)
                mtu = Math.Max(mtu, (int)client.Session.MaxPduSize - 3);
        }
        return "{\"fw\":\"" + Program.Version + "-pc\",\"proto\":2,\"board\":\"windows-pc\",\"up\":" + up +
               ",\"hid\":\"" + (HidReady ? "ok" : "off") +
               "\",\"muse\":\"app\",\"job\":\"\",\"ble\":{\"mtu\":" + mtu + "}}";
    }

    private void PushStatus()
    {
        if (_status is null || LiveSubscribers(_status) == 0) return;
        _ = NotifyAsync(_status, Encoding.UTF8.GetBytes(StatusJson()), trustedOnly: true);
    }

    public string DescribeState() =>
        $"{AdvState} hid={(HidReady ? "ok" : "off")} mouseSubs={LiveSubscribers(_mouseInput)} " +
        $"keyboardSubs={LiveSubscribers(_keyboardInput)} consumerSubs={LiveSubscribers(_consumerInput)} " +
        $"replySubs={LiveSubscribers(_reply)} statusSubs={LiveSubscribers(_status)} " +
        $"trusted={TrustedPhones.Count} status={StatusJson()}";

    // ---------- sending ----------

    private async Task<bool> NotifyAsync(
        GattLocalCharacteristic? characteristic, byte[] data, bool trustedOnly = false)
    {
        if (characteristic is null) return false;
        var clients = characteristic.SubscribedClients
            .Where(c => IsLive(c.Session.DeviceId.Id))
            .Where(c => !trustedOnly || IsTrusted(c.Session.DeviceId.Id, enrollIfAllowed: false))
            .ToList();
        if (clients.Count == 0) return false;
        try
        {
            if (!trustedOnly)
            {
                var results = await characteristic.NotifyValueAsync(Buffer(data));
                return results.Any(r => r.Status == GattCommunicationStatus.Success);
            }
            var ok = false;
            foreach (var client in clients)
            {
                var result = await characteristic.NotifyValueAsync(Buffer(data), client);
                ok |= result.Status == GattCommunicationStatus.Success;
            }
            return ok;
        }
        catch (Exception ex)
        {
            Say($"[ble] notify failed: {ex.Message}");
            return false;
        }
    }

    // HID reports go to trusted subscribers only, same boundary as command
    // replies: a second subscribed-but-untrusted device must not receive input.
    private bool NotifySync(GattLocalCharacteristic? characteristic, byte[] data) =>
        NotifyAsync(characteristic, data, trustedOnly: true).GetAwaiter().GetResult();

    public bool SendReply(string line) =>
        NotifyAsync(_reply, Encoding.UTF8.GetBytes(line), trustedOnly: true)
            .GetAwaiter().GetResult();

    public bool SendMouse(byte buttons, sbyte dx, sbyte dy, sbyte wheel, sbyte pan) =>
        NotifySync(_mouseInput, new[] { buttons, (byte)dx, (byte)dy, (byte)wheel, (byte)pan });

    public bool SendKeyboard(byte modifiers, byte[] keys)
    {
        var report = new byte[8];
        report[0] = modifiers;
        Array.Copy(keys, 0, report, 2, Math.Min(6, keys.Length));
        return NotifySync(_keyboardInput, report);
    }

    public bool SendConsumer(ushort usage) =>
        NotifySync(_consumerInput, new[] { (byte)usage, (byte)(usage >> 8) });

    // ---------- helpers ----------

    private static IBuffer Buffer(byte[] data) => CryptographicBuffer.CreateFromByteArray(data);

    private static byte[] Bytes(IBuffer buffer)
    {
        CryptographicBuffer.CopyToByteArray(buffer, out var data);
        return data;
    }

    public void Dispose()
    {
        _advTimer?.Dispose();
        _statusTimer?.Dispose();
        foreach (var provider in _providers)
        {
            try { provider.StopAdvertising(); } catch { /* already stopped */ }
        }
        foreach (var device in _devices.Values) device.Dispose();
    }
}
