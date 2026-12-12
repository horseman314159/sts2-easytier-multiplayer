using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using ManagedProof;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using Sts2LanConnect.Scripts;
using static ManagedProof.Wire;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

static TransportSession? CurrentTransport() => (TransportSession?)typeof(EasyTierSession)
    .GetField("_process", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);

static EasyTierSession.Lease? CurrentLease() => (EasyTierSession.Lease?)typeof(EasyTierSession)
    .GetField("_lease", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);

static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string label)
{
    long deadline = Environment.TickCount64 + timeoutMs;
    while (!condition())
    {
        if (Environment.TickCount64 >= deadline)
            throw new TimeoutException(label);
        await Task.Delay(25);
    }
}

// Back up and restore any pre-existing user preferences file so this suite can run standalone cleanly.
string prefsPath = EasyTierPeerCatalog.PreferencesPath();
byte[]? savedPrefs = File.Exists(prefsPath) ? File.ReadAllBytes(prefsPath) : null;
string diagRoot = Path.Combine(Path.GetTempPath(), "sts2-diag-" + Guid.NewGuid().ToString("N"));
string log = Path.Combine(diagRoot, EasyTierDiagnostics.FileName);
Directory.CreateDirectory(diagRoot);

try
{
    // 1. Room creation, encoding, decoding, CheckTag (0.1.x + 0.2.0 managed formats)
    var sampleRoom = EasyTierRoom.Create();
    string checkTag = sampleRoom.CheckTag();
    Check(checkTag.Length == 10 && checkTag.All(Uri.IsHexDigit)
        && EasyTierRoom.Decode(sampleRoom.Encode()).CheckTag() == checkTag,
        "copied room code gives matching, short diagnostic tag");
    Check(checkTag != (sampleRoom with { Secret = EasyTierRoom.Create().Secret }).CheckTag()
        && checkTag != (sampleRoom with { Name = EasyTierRoom.Create().Name }).CheckTag(),
        "check tag separates wrong room name and wrong secret without logging them");
    bool tagRejected = false;
    try { EasyTierRoom.Decode(checkTag); } catch (InvalidOperationException) { tagRejected = true; }
    Check(tagRejected, "diagnostic tag cannot be used to join");
    string fullCode = sampleRoom.Encode();
    Check(fullCode.Length == 86 && fullCode.StartsWith("sts2et1.") &&
        EasyTierRoom.Decode(fullCode) == sampleRoom, "host emits the original 86-character room code");
    string wide = new string(fullCode.Select(c => (char)(c + 0xFEE0)).ToArray());
    var pasteSamples = new[]
    {
        $"房主发来的房间码：`{fullCode}`",
        $"房间码：{fullCode}，收到后再加入。",
        $"「{fullCode.ToUpperInvariant()}」",
        "\uFEFF" + fullCode.Insert(11, "\u200B"),
        fullCode.Insert(44, "\r\n "),
        wide
    };
    foreach (string text in pasteSamples)
        Check(EasyTierRoom.Decode(text) == sampleRoom, "chat formatting still yields exactly the original credentials");
    static bool Rejects(string input, string classification)
    {
        try { EasyTierRoom.Decode(input); return false; }
        catch (InvalidOperationException ex) { return ex.Message.Contains(classification); }
    }
    Check(Rejects("", "没读到") && Rejects(checkTag, "核对号"), "blank and check-only clipboard have distinct feedback");
    Check(Rejects(fullCode[..^1], "没识别到") && Rejects(fullCode + "a", "没识别到")
        && Rejects("X" + fullCode, "没识别到"), "truncated, extended and embedded-in-token inputs cannot join");
    Check(Rejects(fullCode + " " + EasyTierRoom.Create().Encode(), "多个") &&
        Rejects(new string('x', EasyTierRoom.MaxPastedCodeLength + 1) + fullCode, "太长"),
        "multiple credentials and oversized paste rejected");

    // 0.2.0 managed room formats (sts2et2 / sts2et3 / sts2et4 / sts2et5)
    var r2 = sampleRoom with { RelayKey = "0123456789abcdef" };
    Check(r2.Encode().StartsWith("sts2et2.") && EasyTierRoom.Decode(r2.Encode()).RelayKey == "0123456789abcdef"
        && !EasyTierRoom.Decode(r2.Encode()).BondSingle, "sts2et2 single legacy relay room round-trips");
    var r5 = sampleRoom with { RelayKey = "0123456789abcdef", BondSingle = true };
    Check(r5.Encode().StartsWith("sts2et5.") && EasyTierRoom.Decode(r5.Encode()).BondSingle,
        "sts2et5 single bonded relay room round-trips");
    var r3 = sampleRoom with { RelayKey = "0123456789abcdef", BackupKey = "fedcba9876543210" };
    Check(r3.Encode().StartsWith("sts2et3.") && EasyTierRoom.Decode(r3.Encode()).RelayKeys.SequenceEqual(["0123456789abcdef", "fedcba9876543210"]),
        "sts2et3 dual relay room round-trips");
    var r4 = sampleRoom with { RelayKey = "0123456789abcdef", BackupKey = "fedcba9876543210", ExtraKeys = "1111111111111111.2222222222222222" };
    Check(r4.Encode().StartsWith("sts2et4.") && EasyTierRoom.Decode(r4.Encode()).RelayKeys.Length == 4,
        "sts2et4 four-relay pool room round-trips");
    Check(Rejects($"sts2et3.{sampleRoom.Name}.{sampleRoom.Secret}.0123456789abcdef.0123456789abcdef", "重复")
        && Rejects($"sts2et4.{sampleRoom.Name}.{sampleRoom.Secret}.0123456789abcdef.fedcba9876543210.0123456789abcdef", "重复"),
        "duplicate relay keys in managed room codes are rejected");

    // 2. UDP listener check, ENet MTU clamping, route/drain helpers, connect progress
    using (var wrong = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
    {
        wrong.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        ushort port = (ushort)((IPEndPoint)wrong.LocalEndPoint!).Port;
        Check(!EasyTierSession.UdpListenerExists(port), "wrong loopback alias is not a ready EasyTier forwarder");
        using var expected = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        expected.Bind(new IPEndPoint(IPAddress.Loopback, port));
        Check(EasyTierSession.UdpListenerExists(port), "correct loopback detects the existing forwarder");
    }

    var connect = new byte[52];
    connect[0] = 0x8f; connect[1] = 0xff; connect[4] = 0x82; connect[5] = 0xff;
    BinaryPrimitives.WriteUInt32BigEndian(connect.AsSpan(12, 4), 1400);
    var expectedOffer = (byte[])connect.Clone();
    BinaryPrimitives.WriteUInt32BigEndian(expectedOffer.AsSpan(12, 4), 1200);
    Check(EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(expectedOffer),
        "exact native ENet CONNECT lower MTU with no other byte changes");
    BinaryPrimitives.WriteUInt32BigEndian(connect.AsSpan(12, 4), 1000);
    var smallOffer = (byte[])connect.Clone();
    Check(EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(smallOffer),
        "already low native ENet offer is not increased");
    connect[4] = 0x83;
    var otherCommand = (byte[])connect.Clone();
    Check(!EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(otherCommand) &&
          !EasyTierEnetMtu.ClampConnectOffer(connect.AsSpan(0, 51)),
        "unrecognized or truncated packet is not rewritten");

    Check(EasyTierSession.ParseHostRoute("[]") == EasyTierSession.RouteProbe.Missing
        && EasyTierSession.ParseHostRoute("non-json") == EasyTierSession.RouteProbe.OutputInvalid
        && EasyTierSession.ParseHostRoute("""[{"ipv4":"10.0.0.1/24","path_len":2}]""") == EasyTierSession.RouteProbe.Found,
        "route CLI outage, absent host, and present host are distinct");
    Check(EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 8_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(false, false, true, true, 3, 8_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, true, true, true, 3, 8_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, false, 3, 8_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 2, 8_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 7_999),
        "only a Windows guest with a ready local forward and repeated CLI failure tries native ENet directly");
    Check(EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 5_000, quickReload: true)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 4_999, quickReload: true)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 5_000)
        && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 0, 6_000, quickReload: true),
        "only quick reload uses the earlier fallback; confirmed missing routes still wait");
    Check(EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.Missing)
        && EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.OutputInvalid)
        && !EasyTierSession.ShouldExtendGuestRoute(false, false, true, true, true, EasyTierSession.RouteProbe.Missing)
        && !EasyTierSession.ShouldExtendGuestRoute(false, true, false, true, true, EasyTierSession.RouteProbe.Missing)
        && !EasyTierSession.ShouldExtendGuestRoute(true, false, false, true, true, EasyTierSession.RouteProbe.Missing)
        && !EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, false, EasyTierSession.RouteProbe.Missing)
        && !EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.Found),
        "only one normal guest route grace period, never for a ready route, host, failed local start or Quick SL");
    Check(EasyTierSession.ShouldDrainGuestLobbyQuit(false, false, NetError.Quit, true, false)
        && !EasyTierSession.ShouldDrainGuestLobbyQuit(true, false, NetError.Quit, true, false)
        && !EasyTierSession.ShouldDrainGuestLobbyQuit(false, true, NetError.Quit, true, false)
        && !EasyTierSession.ShouldDrainGuestLobbyQuit(false, false, NetError.Timeout, true, false)
        && !EasyTierSession.ShouldDrainGuestLobbyQuit(false, false, NetError.Quit, false, false)
        && !EasyTierSession.ShouldDrainGuestLobbyQuit(false, false, NetError.Quit, true, true),
        "guest lobby quit drain applies only to self-initiated guest Quit outside an active run");

    using (var op = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
    {
        op.ShowRouteRetry(Environment.TickCount64 + 6000);
        Check(op.CanCancel && op.Text(Environment.TickCount64).Contains("秒"), "guest route grace exposes countdown and cancellation");
        op.Cancel();
        Check(op.Token.IsCancellationRequested && !op.IsVisible(Environment.TickCount64), "cancellation stops and hides route progress");
    }
    using (var op = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
    {
        op.MarkNativeEntry();
        op.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoster);
        op.AdvanceGuest(EasyTierConnectProgress.Stage.GuestVersion);
        op.FinishJoin(false);
        Check(op.Current == EasyTierConnectProgress.Stage.GuestRosterFailed && !op.CanCancel,
            "late transport milestones cannot overwrite roster validation or retry the native join");
    }

    // 3. EasyTierDiagnostics: classifiers, QualityWindow, Protocol, managed QueueSnapshot, and negative I/O resilience
    EasyTierDiagnostics.Initialize(log);
    const string sensitive = "SYNTHETIC-PRIVATE-DATA";
    Check(EasyTierDiagnostics.ClassifyCore("get_redirected_url: https://example.invalid/" + sensitive)
        == "core.https.discovery", "HTTPS discovery logged as a category, not a URL");
    Check(EasyTierDiagnostics.ClassifyCore("get txt record: " + sensitive) == "core.txt.answer", "TXT phase classified");
    Check(EasyTierDiagnostics.ClassifyCore("srv_lookup response: " + sensitive) == "core.srv.answer", "SRV phase classified");
    Check(EasyTierDiagnostics.ClassifyNative("ENetHost", "Acknowledging handshake for peer with ID " + sensitive)
        == "game.enet.host_ack_attempt", "native host ACK classified");
    Check(EasyTierDiagnostics.ClassifyNative("UnrelatedMod", "Sending handshake with net ID " + sensitive) is null,
        "unrelated log ignored");
    Check(EasyTierDiagnostics.Protocol("P2P UDP") == "p2p_udp"
        && EasyTierDiagnostics.Protocol("P2P UDP/IPv6") == "p2p_udp_ipv6"
        && EasyTierDiagnostics.Protocol("tcp") == "tcp"
        && EasyTierDiagnostics.Protocol("wss") == "wss"
        && EasyTierDiagnostics.Protocol("tcp-udp") == "tcp-udp"
        && EasyTierDiagnostics.Protocol(null) == "unknown"
        && EasyTierDiagnostics.Protocol("bad proto") == "other",
        "diagnostics Protocol classifies managed P2P UDP/IPv6 and standard relay protocols safely");
    var quality = new EasyTierDiagnostics.QualityWindow();
    Check(quality.Add(0, 1, null, null) is null && quality.Add(500, 1, 51.1, 0) is null,
        "unknown and initial game quality are not reported as latency");
    Check(quality.Add(6000, 1, 915.8, 0.013) is null, "quality window keeps brief delay spikes");
    Check(quality.Add(10000, 1, 99.0, 0) is { Players: 1, Observations: 3, MinRtt: 51, MaxRtt: 916, MaxLossBp: 130 },
        "quality window reports measured extrema and bounded loss without player identity");
    Check(quality.Add(10100, 1, 44, null) is null && quality.Add(10200, 0, null, null) is null
        && quality.Add(20000, 1, 52, null) is null
        && quality.Add(30000, 1, 60, null) is { MinRtt: 52, MaxRtt: 60, MaxLossBp: -1 },
        "disconnected intervals discard old measurements and do not invent packet loss");

    // Managed QueueSnapshot test: ManagedFirstHop relayed player -> P2P UDP direct route change
    {
        string managedDiagLog = Path.Combine(diagRoot, "managed-snapshot.log");
        EasyTierDiagnostics.Initialize(managedDiagLog);
        string memberToken = EasyTierHudIdentity.NewToken();
        var relayPeer = new EasyTierHudPeer(200, "relay.local:11010", 0, 0, null, null, false, true, 200, 1, 14.0, 10, 12, 1000, 1200)
            { Tunnel = "tcp" };
        var localPeer = new EasyTierHudPeer(100, "host", 0, 0, EasyTierHudIdentity.NewToken(), "10.0.0.1", true, false, 0, 0, null, 10, 12, 1000, 1200);
        EasyTierHudSnapshot currentSnap = new([
            localPeer,
            relayPeer,
            new EasyTierHudPeer(300, "10.0.0.64", 0, 0, memberToken, "10.0.0.64", false, false, 200, -1, null, 5, 6, 500, 600)
                { ManagedFirstHop = true }
        ]);
        var snapEp = new EasyTierHudEndpoint(0, "", localPeer.Token!, "host", 0UL, 1, latencyFirst: true, recoveryGrace: true)
            { ManagedSnapshot = () => currentSnap };
        var diagAttempt = EasyTierDiagnostics.Begin(host: true);
        EasyTierDiagnostics.Attach(diagAttempt, snapEp);
        EasyTierDiagnostics.Snapshot(diagAttempt);
        await WaitUntilAsync(() => Volatile.Read(ref diagAttempt.SnapshotRunning) == 0 && EasyTierDiagnostics.HasConnectedRelay(diagAttempt),
            3000, "managed relayed diagnostics snapshot completed");
        currentSnap = new([
            localPeer,
            relayPeer,
            new EasyTierHudPeer(300, "10.0.0.64", 0, 0, memberToken, "10.0.0.64", false, false, 300, 1, 7.5, 15, 16, 1500, 1600)
                { ManagedFirstHop = false, Tunnel = "P2P UDP" }
        ]);
        Interlocked.Exchange(ref diagAttempt.LastSnapshot, -3000);
        EasyTierDiagnostics.Snapshot(diagAttempt);
        await WaitUntilAsync(() => Volatile.Read(ref diagAttempt.SnapshotRunning) == 0 && Volatile.Read(ref diagAttempt.SnapshotCount) >= 2,
            3000, "managed direct diagnostics snapshot completed");
        EasyTierDiagnostics.End(diagAttempt, 0);
        await EasyTierDiagnostics.FlushAsync();
        string snapLogText = File.ReadAllText(managedDiagLog);
        Check(snapLogText.Contains("direct_players=0 relayed_players=1", StringComparison.Ordinal)
            && snapLogText.Contains("direct_players=1 relayed_players=0", StringComparison.Ordinal)
            && snapLogText.Contains("easy.route_change_observed target=member hops_before=-1 hops_after=1 link_before=tcp link_after=p2p_udp", StringComparison.Ordinal)
            && snapLogText.Contains("easy.stop exit=0", StringComparison.Ordinal),
            "managed QueueSnapshot counts ManagedFirstHop relayed players and logs relay-to-P2P route transitions");
    }

    // Negative I/O tests for EasyTierDiagnostics: unwritable directory + /dev/full Flush/Dispose recovery
    {
        string blockerFile = Path.Combine(diagRoot, "not-a-directory");
        File.WriteAllText(blockerFile, "file-not-dir");
        EasyTierDiagnostics.Initialize(Path.Combine(blockerFile, "nested", "debug.log"));
        for (int i = 0; i < 8; i++) EasyTierDiagnostics.Note(null, $"neg.unwritable.file_parent seq={i}");
        await EasyTierDiagnostics.FlushAsync();

        if (!OperatingSystem.IsWindows())
        {
            string roDir = Path.Combine(diagRoot, "readonly-dir");
            Directory.CreateDirectory(roDir);
            File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                EasyTierDiagnostics.Initialize(Path.Combine(roDir, "debug.log"));
                for (int i = 0; i < 8; i++) EasyTierDiagnostics.Note(null, $"neg.unwritable.ro_dir seq={i}");
                await EasyTierDiagnostics.FlushAsync();
            }
            finally
            {
                File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            if (File.Exists("/dev/full"))
            {
                EasyTierDiagnostics.Initialize("/dev/full");
                // Emit enough lines (> 8 KB) to trigger StreamWriter internal buffer Flush(), explicit Flush(), and Dispose() on ENOSPC.
                string pad = new('z', 180);
                for (int i = 0; i < 60; i++) EasyTierDiagnostics.Note(null, $"neg.dev_full seq={i} pad={pad}");
                await EasyTierDiagnostics.FlushAsync();
                EasyTierDiagnostics.Note(null, "neg.dev_full.post_flush");
                await EasyTierDiagnostics.FlushAsync();
            }
        }

        string recoveryLog = Path.Combine(diagRoot, "recovered.log");
        EasyTierDiagnostics.Initialize(recoveryLog);
        EasyTierDiagnostics.Note(null, "diag.recovered.after_io_errors");
        await EasyTierDiagnostics.FlushAsync();
        Check(File.Exists(recoveryLog) && File.ReadAllText(recoveryLog).Contains("diag.recovered.after_io_errors", StringComparison.Ordinal),
            "EasyTierDiagnostics survives unwritable directories and /dev/full Flush/Dispose errors and recovers cleanly");
    }

    // 4. TransportSession negative concurrency stress test + Caller token honoring + Snapshot dedup
    {
        var closedPort = ReserveClosedPort();
        var closedLink = new[] { ("0:0123456789abcdef", new RelayDiscovery.Endpoint(new Uri($"tcp://127.0.0.1:{closedPort}"), false)) };
        int odeCount = 0;

        // 50 cycles: Stop() before Start()
        bool allHasExited = true;
        for (int i = 0; i < 50; i++)
        {
            var session = new TransportSession(sampleRoom, host: true, LoopbackTransport.HostIp, 0, closedLink,
                bond: (i & 1) == 0, redundant: false, latencyFirst: false, _ => { });
            session.Stop();
            allHasExited &= session.HasExited;
            try
            {
                await session.Start(CancellationToken.None);
                throw new InvalidOperationException("Start after Stop must not succeed");
            }
            catch (ObjectDisposedException) { odeCount++; }
            catch (OperationCanceledException) { }
            await session.Completion;
        }
        Check(allHasExited && odeCount == 0, "50 cycles of TransportSession Stop-before-Start set HasExited and produce 0 ObjectDisposedException");

        // 50 cycles: concurrent Start() vs Stop() race
        for (int i = 0; i < 50; i++)
        {
            var session = new TransportSession(sampleRoom, host: true, LoopbackTransport.HostIp, 0, closedLink,
                bond: (i & 1) == 0, redundant: false, latencyFirst: false, _ => { });
            using var go = new ManualResetEventSlim(false);
            var startTask = Task.Run(async () =>
            {
                go.Wait();
                try { await session.Start(CancellationToken.None); }
                catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                catch (Exception) { }
            });
            var stopTask = Task.Run(() =>
            {
                go.Wait();
                try { session.Stop(); }
                catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
            });
            go.Set();
            await Task.WhenAll(startTask, stopTask);
            session.Stop();
            try { await session.Completion; }
            catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
            catch { }
        }
        Check(odeCount == 0, "50 cycles of concurrent TransportSession Start/Stop race produce 0 ObjectDisposedException");

        // Verify Start honors caller CancellationToken (no hardcoded 16s wait)
        using (var blackhole = new LoopbackMockRelay(blackhole: true))
        {
            var bhLink = new[] { ("0:0123456789abcdef", new RelayDiscovery.Endpoint(new Uri(blackhole.Endpoint), false)) };
            var session = new TransportSession(sampleRoom, host: true, LoopbackTransport.HostIp, 0, bhLink,
                bond: true, redundant: false, latencyFirst: false, _ => { });
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool timedOut = false;
            try { await session.Start(cts.Token); }
            catch (OperationCanceledException) { timedOut = true; }
            finally
            {
                session.Stop();
                try { await session.Completion; } catch { }
            }
            sw.Stop();
            Check(timedOut && sw.ElapsedMilliseconds < 2500,
                "TransportSession.Start honors caller CancellationToken promptly");
        }

        // Verify Snapshot defensively deduplicates colliding IDs across Local / Relays / Routes
        using (var relay = new LoopbackMockRelay(relayId: 7777))
        {
            var link = new[] { ("0:0123456789abcdef", new RelayDiscovery.Endpoint(new Uri(relay.Endpoint), false)) };
            var session = new TransportSession(sampleRoom, host: true, LoopbackTransport.HostIp, 0, link,
                bond: false, redundant: false, latencyFirst: false, _ => { });
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await session.Start(cts.Token);
                var peer = session.Peer!;
                var recordsField = typeof(Peer).GetField("records", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var records = (ConcurrentDictionary<uint, Peer.SeenPeer>)recordsField.GetValue(peer)!;
                long now = Environment.TickCount64;
                // Inject colliding route IDs: one matching local peer.Id, one matching relay.Id, and one distinct peer.
                records[0x0a000041u] = new Peer.SeenPeer(peer.Id, 0x0a000041u, "dup-local", 1, 1, 10, 10, now);
                records[0x0a000042u] = new Peer.SeenPeer(peer.RelayId, 0x0a000042u, "dup-relay", 1, 1, 10, 10, now);
                records[0x0a000043u] = new Peer.SeenPeer(99999u, 0x0a000043u, "unique-peer", 2, 3, 20, 30, now);
                var ep = new EasyTierHudEndpoint(0, "", session.Token, "host", 0UL, 1);
                var snap = session.Snapshot(ep);
                var byId = snap.Peers.ToDictionary(p => p.Id); // Must not throw ArgumentException!
                Check(byId.ContainsKey(peer.Id) && byId[peer.Id].Local
                    && byId.ContainsKey(peer.RelayId) && byId[peer.RelayId].Public
                    && byId.ContainsKey(99999u) && !byId[99999u].Local && !byId[99999u].Public
                    && snap.Peers.Count == 3,
                    "TransportSession.Snapshot deduplicates colliding Local/Relay/Route IDs so HUD ToDictionary never throws");
            }
            finally
            {
                session.Stop();
                try { await session.Completion; } catch { }
            }
        }
    }

    // 5. EasyTierSession disabled nodes, error classification, progress transitions, and full managed lifecycle
    EasyTierDiagnostics.Initialize(log);

    // 5a. Disabled nodes reject both host and guest with EasyTierNodesNotConfiguredException
    EasyTierPeerCatalog.SaveCurrent(new([], []));
    foreach (bool host in new[] { true, false })
    {
        bool rejected = false;
        try { await EasyTierSession.StartAsync(EasyTierRoom.Create(), host); }
        catch (EasyTierNodesNotConfiguredException) { rejected = true; }
        Check(rejected && !EasyTierSession.IsRunning, host
            ? "explicitly disabled remote host throws EasyTierNodesNotConfiguredException"
            : "explicitly disabled remote guest throws EasyTierNodesNotConfiguredException");
    }

    // 5b. ClassifyStartupFailure covers timeout vs transport errors without credential leaks
    {
        var r = EasyTierRoom.Create();
        string tag = r.CheckTag();
        var hostTimeout = EasyTierSession.ClassifyStartupFailure(new OperationCanceledException(), host: true, r, false);
        var hostIo = EasyTierSession.ClassifyStartupFailure(new IOException("tcp://secret.relay:11010"), host: true, r, false);
        var guestRouteTimeout = EasyTierSession.ClassifyStartupFailure(new OperationCanceledException(), host: false, r, relayConnected: true);
        var guestRelayTimeout = EasyTierSession.ClassifyStartupFailure(new TimeoutException(), host: false, r, relayConnected: false);
        var guestSock = EasyTierSession.ClassifyStartupFailure(new SocketException((int)SocketError.ConnectionRefused), host: false, r, false);
        var guestWs = EasyTierSession.ClassifyStartupFailure(new WebSocketException("wss://secret.relay/path"), host: false, r, false);
        var all = new[] { hostTimeout, hostIo, guestRouteTimeout, guestRelayTimeout, guestSock, guestWs };
        Check(all.All(ex => ex.Message.Contains(tag, StringComparison.Ordinal)
            && !ex.Message.Contains(r.Name, StringComparison.Ordinal)
            && !ex.Message.Contains(r.Secret, StringComparison.Ordinal)
            && !ex.Message.Contains("secret.relay", StringComparison.Ordinal)),
            "ClassifyStartupFailure embeds CheckTag and never leaks room credentials or relay URLs");
        Check(hostTimeout.Message.Contains("超时", StringComparison.Ordinal)
            && hostIo.Message.Contains("没有连上", StringComparison.Ordinal)
            && guestRouteTimeout.Message.Contains("未找到房主的 EasyTier 路由", StringComparison.Ordinal)
            && guestRelayTimeout.Message.Contains("连接中继节点超时", StringComparison.Ordinal)
            && guestSock.Message.Contains("连接中继节点失败", StringComparison.Ordinal)
            && guestWs.Message.Contains("连接中继节点失败", StringComparison.Ordinal),
            "ClassifyStartupFailure distinguishes host/guest timeout, route wait, and socket/WebSocket/IO failures");
    }

    // 5c. Guest SocketException against closed loopback port translates to actionable Chinese InvalidOperationException
    {
        int closedPort = ReserveClosedPort();
        string closedEndpoint = $"tcp://127.0.0.1:{closedPort}";
        EasyTierPeerCatalog.SaveCurrent(new([closedEndpoint], [closedEndpoint]));
        var guestRoom = EasyTierRoom.Create() with { RelayKey = EasyTierSession.RelayKey(new Uri(closedEndpoint)), BondSingle = false };
        bool translated = false;
        try { await EasyTierSession.StartAsync(guestRoom, host: false); }
        catch (InvalidOperationException ex)
        {
            translated = ex.Message.Contains(guestRoom.CheckTag(), StringComparison.Ordinal)
                && ex.Message.Contains("连接中继节点失败", StringComparison.Ordinal);
        }
        Check(translated && !EasyTierSession.IsRunning,
            "guest SocketException during startup translates to Chinese InvalidOperationException with CheckTag");
    }

    // 5d. Host DisconnectAndStop during startup throws OperationCanceledException (not relay failure) + host timeout throws InvalidOperationException
    using (var blackhole = new LoopbackMockRelay(blackhole: true))
    {
        EasyTierPeerCatalog.SaveCurrent(new([blackhole.Endpoint], [blackhole.Endpoint]));

        var pendingHost = EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        await WaitUntilAsync(() => CurrentTransport() is not null, 3000, "host transport published during startup");
        Check(EasyTierSession.DisconnectAndStop(), "DisconnectAndStop cancels in-flight host startup");
        bool hostCancelled = false;
        try { await pendingHost; }
        catch (OperationCanceledException) { hostCancelled = true; }
        Check(hostCancelled && !EasyTierSession.IsRunning,
            "DisconnectAndStop during host startup throws OperationCanceledException instead of relay failure");

        var timeoutRoom = EasyTierRoom.Create();
        bool hostTimedOut = false;
        try { await EasyTierSession.StartAsync(timeoutRoom, host: true); }
        catch (InvalidOperationException ex)
        {
            hostTimedOut = ex.Message.Contains(timeoutRoom.CheckTag(), StringComparison.Ordinal)
                && ex.Message.Contains("超时", StringComparison.Ordinal);
        }
        Check(hostTimedOut && !EasyTierSession.IsRunning,
            "host startup timeout throws actionable Chinese InvalidOperationException with CheckTag");
    }

    // 5e. Guest progress transitions (GuestLocal -> GuestRelays -> GuestRoute) + cancellation via progress
    using (var relay = new LoopbackMockRelay(relayId: 8801))
    {
        EasyTierPeerCatalog.SaveCurrent(new([relay.Endpoint], [relay.Endpoint], LatencyFirst: true, RecoveryGrace: true));
        var guestRoom = EasyTierRoom.Create() with { RelayKey = EasyTierSession.RelayKey(new Uri(relay.Endpoint)), BondSingle = true };
        using (var progress = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
        {
            var pendingGuest = EasyTierSession.StartAsync(guestRoom, host: false, progress: progress);
            await WaitUntilAsync(() => progress.Current == EasyTierConnectProgress.Stage.GuestRoute,
                4000, "guest progress advances to GuestRoute after relay handshake");
            Check(progress.Current == EasyTierConnectProgress.Stage.GuestRoute,
                "managed guest startup advances progress banner through GuestRelays to GuestRoute");
            progress.Cancel();
            bool cancelledByProgress = false;
            try { await pendingGuest; }
            catch (OperationCanceledException) { cancelledByProgress = true; }
            Check(cancelledByProgress && !EasyTierSession.IsRunning && EasyTierSession.GetHudEndpoint() is null,
                "progress cancellation aborts managed guest startup cleanly");
        }

        // 5f. Full managed host lifecycle, diagnostics Attach/End, LatencyFirst, Quick SL hold/cancel/expiry, stale-lease fencing
        var originalRoom = EasyTierRoom.Create();
        var first = await EasyTierSession.StartAsync(originalRoom, host: true);
        var firstTransport = CurrentTransport()!;
        Check(EasyTierSession.GetHudEndpoint() is { LatencyFirst: true, RecoveryGrace: true },
            "EasyTierSession passes selection.LatencyFirst and RecoveryGrace into live EasyTierHudEndpoint");
        EasyTierDiagnostics.CoreLine(first.Diagnostic!, "get txt record: " + sensitive + originalRoom.Encode());
        EasyTierDiagnostics.Native("ENetHost", "Acknowledging handshake for peer with ID " + sensitive);
        EasyTierDiagnostics.Boundary("game.version.begin");
        EasyTierDiagnostics.CombatPhase("round", 4);
        EasyTierDiagnostics.NativeCombatAction($"GameAction PlayCardAction card: {sensitive} (99999) index: 133 targetid: {sensitive} finished execution, but was in state Canceled!", 120);
        await EasyTierDiagnostics.FlushAsync();
        string recorded = File.ReadAllText(log);
        Check(recorded.Contains("easy.ready", StringComparison.Ordinal)
            && recorded.Contains("easy.config peer_count=1", StringComparison.Ordinal)
            && recorded.Contains("core.txt.answer", StringComparison.Ordinal)
            && recorded.Contains("game.enet.host_ack_attempt", StringComparison.Ordinal)
            && recorded.Contains("game.version.begin", StringComparison.Ordinal),
            "EasyTierDiagnostics Attach/Note/Boundary/Native all record during managed host session");
        Check(recorded.Contains("game.combat.action_cancelled type=play_card sequence=133 frame=120 round=4", StringComparison.Ordinal),
            "combat cancellation records a sequence number and round, not action payload");
        Check(!recorded.Contains(originalRoom.Name, StringComparison.Ordinal)
            && !recorded.Contains(originalRoom.Secret, StringComparison.Ordinal)
            && !recorded.Contains(sensitive, StringComparison.Ordinal),
            "room name, secret and raw input omitted from diagnostics log");

        var firstService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(first, firstService);
        Check(EasyTierSession.GetHudEndpointForService(firstService) is not null, "service attached to live transport");
        Check(!EasyTierSession.CancelGuestRecovery(firstService, EasyTierSession.GetHudEndpoint()!),
            "recovery cancellation never owns the host session");
        bool duplicateRejected = false;
        try { await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true); }
        catch (InvalidOperationException) { duplicateRejected = true; }
        Check(duplicateRejected && !firstTransport.HasExited, "duplicate creation leaves active room intact");
        Check(ReferenceEquals(originalRoom, EasyTierSession.GetRoomForService(firstService, host: true))
            && EasyTierSession.GetRoomForService(firstService, host: false) is null,
            "only the active host service can retrieve its current code");
        var lateCallback = firstService.Handlers;
        firstService.Disconnect(NetError.Quit);
        await firstTransport.Completion;
        await EasyTierDiagnostics.FlushAsync();
        Check(firstTransport.HasExited && !EasyTierSession.IsRunning
            && File.ReadAllText(log).Contains("easy.stop exit=0", StringComparison.Ordinal),
            "native disconnect stops transport and invokes EasyTierDiagnostics.End");
        Check(firstService.Handlers is null && EasyTierSession.GetHudEndpoint() is null,
            "stopping releases callback and HUD endpoint");

        // Second session: EasyTierClientInitializer + stale-lease fencing + watchdog
        var second = await EasyTierSession.StartAsync(originalRoom, host: true);
        var secondTransport = CurrentTransport()!;
        var secondService = new FakeGameService();
        var initializer = new EasyTierClientInitializer(42, second);
        var initResult = await initializer.Connect(secondService, CancellationToken.None);
        Check(initResult is null && !secondService.IsConnected && !secondTransport.HasExited,
            "transport ACK with game validation pending succeeds without stopping managed transport");
        await EasyTierDiagnostics.FlushAsync();
        Check(File.ReadAllText(log).Contains("game.transport.ready", StringComparison.Ordinal),
            "transport-ready phase is logged before version validation");
        Check(!ReferenceEquals(secondTransport, firstTransport)
            && ReferenceEquals(originalRoom, EasyTierSession.GetRoomForService(secondService, host: true))
            && EasyTierSession.GetRoomForService(firstService, host: true) is null,
            "fresh host transport reuses room without allowing old service to control it");
        lateCallback?.Invoke(new(NetError.Quit));
        EasyTierSession.Stop(first);
        EasyTierSession.TickLifecycle();
        Check(!secondTransport.HasExited, "stale callback and old setup cleanup cannot stop new room");
        secondService.IsConnected = true;
        EasyTierSession.TickLifecycle();
        await EasyTierDiagnostics.FlushAsync();
        Check(!secondTransport.HasExited && File.ReadAllText(log).Contains("game.service.version_validated", StringComparison.Ordinal),
            "watchdog observes native version validation before monitoring disconnect");
        secondService.IsConnected = false;
        EasyTierSession.TickLifecycle();
        await secondTransport.Completion;
        Check(secondTransport.HasExited && !EasyTierSession.IsRunning,
            "watchdog stops after missed native disconnect event");

        // Quick SL hold, adopt, stale fence, cancel, expiry
        var held = await EasyTierSession.StartAsync(originalRoom, host: true);
        var heldTransport = CurrentTransport()!;
        var heldService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(held, heldService);
        var heldCallback = heldService.Handlers;
        Check(EasyTierSession.GetRecoveryEndpointForService(heldService) is not null
            && EasyTierSession.GetRecoveryEndpointForService(new FakeGameService()) is null,
            "recovery monitor is limited to the exact EasyTier binding");
        Check(!EasyTierSession.TryArmQuickReload(heldService, EasyTierRoom.Create())
            && EasyTierSession.TryArmQuickReload(heldService, originalRoom)
            && !EasyTierSession.CanStartQuickReload(originalRoom, host: true),
            "only the exact connected game service can arm, and cannot be replaced while live");
        Check(EasyTierSession.GetRecoveryEndpointForService(heldService) is null
            && EasyTierSession.GetHudEndpointForService(heldService) is not null,
            "arming Quick SL suspends recovery grace without affecting the native room");
        heldService.Disconnect(NetError.Quit);
        EasyTierSession.TickLifecycle();
        Check(!heldTransport.HasExited && EasyTierSession.GetHudGameService() is null && heldService.Handlers is null
            && EasyTierSession.CanStartQuickReload(originalRoom, host: true)
            && !EasyTierSession.CanStartQuickReload(originalRoom, host: false)
            && !EasyTierSession.CanStartQuickReload(EasyTierRoom.Create(), host: true),
            "quick Quit detaches only the old game, retaining the transport and exact role");
        var adopted = await EasyTierSession.StartAsync(originalRoom, host: true, quickReload: true);
        var nextService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(adopted, nextService);
        heldCallback?.Invoke(new(NetError.Quit));
        EasyTierSession.Stop(held);
        EasyTierSession.CancelQuickReload(heldService, originalRoom);
        Check(!ReferenceEquals(adopted, held) && ReferenceEquals(CurrentTransport(), heldTransport)
            && !heldTransport.HasExited && ReferenceEquals(EasyTierSession.GetHudGameService(), nextService),
            "same managed transport is reused; stale callback, cancellation and lease cannot stop rebound game");
        Check(EasyTierSession.TryArmQuickReload(nextService, originalRoom), "new binding may arm another reload");
        nextService.Disconnect(NetError.Timeout);
        await heldTransport.Completion;
        Check(heldTransport.HasExited, "network failure never retains a room even after arming");

        var cancelHold = await EasyTierSession.StartAsync(originalRoom, host: true);
        var cancelTransport = CurrentTransport()!;
        var cancelService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(cancelHold, cancelService);
        EasyTierSession.TryArmQuickReload(cancelService, originalRoom);
        EasyTierSession.CancelQuickReload(cancelService, originalRoom);
        Check(!cancelTransport.HasExited && cancelService.IsConnected, "cancelling a pre-Quit handoff leaves live game alone");
        Check(EasyTierSession.GetRecoveryEndpointForService(cancelService) is not null,
            "cancelling a pre-Quit handoff permits recovery grace again");
        EasyTierSession.TryArmQuickReload(cancelService, originalRoom);
        cancelService.Disconnect(NetError.Quit);
        EasyTierSession.CancelQuickReload(cancelService, originalRoom);
        await cancelTransport.Completion;
        Check(cancelTransport.HasExited, "cancelling an unclaimed detached reservation stops transport");

        var expiry = await EasyTierSession.StartAsync(originalRoom, host: true);
        var expiryTransport = CurrentTransport()!;
        var expiryService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(expiry, expiryService);
        EasyTierSession.TryArmQuickReload(expiryService, originalRoom);
        expiryService.Disconnect(NetError.Quit);
        var hold = typeof(EasyTierSession).GetField("_quickHold", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        hold.GetType().GetField("DetachedUntil", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(hold, Environment.TickCount64 - 1);
        EasyTierSession.TickLifecycle();
        await expiryTransport.Completion;
        Check(expiryTransport.HasExited, "expired abandoned handoff stops transport");

        // Manual stop, unexpected transport exit, EnsureCurrent wording, and ENet timeout
        var third = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        var thirdTransport = CurrentTransport()!;
        var thirdService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(third, thirdService);
        Check(EasyTierSession.DisconnectAndStop() && thirdService.Disconnects == 1,
            "manual menu stop disconnects the service once and stops transport");
        await thirdTransport.Completion;
        Check(thirdTransport.HasExited && !EasyTierSession.DisconnectAndStop(),
            "manual stop with no session does nothing");

        var fourth = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        var fourthTransport = CurrentTransport()!;
        var fourthService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(fourth, fourthService);
        fourthTransport.Stop();
        await fourthTransport.Completion;
        bool ensureUpdatedMsg = false;
        try { EasyTierSession.EnsureCurrent(fourth); }
        catch (InvalidOperationException ex) { ensureUpdatedMsg = ex.Message == "EasyTier 联机服务已停止。"; }
        Check(ensureUpdatedMsg, "EnsureCurrent reports updated managed service stopped message");
        EasyTierSession.TickLifecycle();
        Check(!EasyTierSession.IsRunning && fourthService.Disconnects == 1 && fourthService.Handlers is null,
            "unexpected transport exit disconnects native game and clears session");

        var timingOut = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        var timingOutTransport = CurrentTransport()!;
        ENetClientConnectionInitializer.Result = new(NetError.Timeout);
        var timeoutResult = await new EasyTierClientInitializer(42, timingOut).Connect(new FakeGameService(), CancellationToken.None);
        ENetClientConnectionInitializer.Result = null;
        await timingOutTransport.Completion;
        Check(timeoutResult?.GetReason() == NetError.Timeout && timingOutTransport.HasExited,
            "genuine transport timeout stops managed transport");

        // Verify stale async guest cancellation cannot kill a recreated host room
        var pendingCancelGuest = EasyTierSession.StartAsync(guestRoom, host: false);
        await WaitUntilAsync(() => CurrentTransport() is not null, 3000, "guest transport published");
        Check(EasyTierSession.DisconnectAndStop(), "guest startup can be cancelled from menu");
        var replacement = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        bool cancelledCorrectly = false;
        try { await pendingCancelGuest; }
        catch (OperationCanceledException) { cancelledCorrectly = true; }
        Check(cancelledCorrectly && EasyTierSession.IsRunning && ReferenceEquals(CurrentLease(), replacement),
            "cancelled asynchronous guest startup cannot kill recreated room");
        EasyTierSession.Stop(replacement);
        Check(!EasyTierSession.IsRunning, "Stop(lease) cleanly shuts down managed session");

        // Verify saved LatencyFirst=false & RecoveryGrace=false propagate into live EasyTierHudEndpoint
        EasyTierPeerCatalog.SaveCurrent(new([relay.Endpoint], [relay.Endpoint], LatencyFirst: false, RecoveryGrace: false));
        var optedOut = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
        Check(EasyTierSession.GetHudEndpoint() is { LatencyFirst: false, RecoveryGrace: false },
            "saved LatencyFirst=false and RecoveryGrace=false opt-out reach the live session endpoint");
        EasyTierSession.Stop(optedOut);

        // Guest CancelGuestRecovery invariants (stale service fenced, Quick SL hold respected, exact service disconnects & stops)
        var recoveryRoom = EasyTierRoom.Create();
        var recLink = new[] { ("0:" + EasyTierSession.RelayKey(new Uri(relay.Endpoint)), new RelayDiscovery.Endpoint(new Uri(relay.Endpoint), false)) };
        var recTransport = new TransportSession(recoveryRoom, host: true, LoopbackTransport.HostIp, 0, recLink,
            bond: false, redundant: false, latencyFirst: false, _ => { });
        using (var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await recTransport.Start(startCts.Token);
        var recLease = new EasyTierSession.Lease(0, recoveryRoom, host: false) { Diagnostic = EasyTierDiagnostics.Begin(false) };
        var recEndpoint = new EasyTierHudEndpoint(0, "", recTransport.Token, "guest", 0UL, 1, latencyFirst: false, recoveryGrace: true)
            { ManagedSnapshot = () => recTransport.Snapshot(new EasyTierHudEndpoint(0, "", recTransport.Token, "guest", 0UL, 1)) };
        typeof(EasyTierSession).GetField("_process", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, recTransport);
        typeof(EasyTierSession).GetField("_lease", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, recLease);
        typeof(EasyTierSession).GetField("_hudEndpoint", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, recEndpoint);
        var recoveryService = new FakeGameService { IsConnected = true };
        EasyTierSession.AttachGameService(recLease, recoveryService);
        Check(!EasyTierSession.CancelGuestRecovery(new FakeGameService { IsConnected = true }, recEndpoint)
            && !recTransport.HasExited, "cancelling with a stale service cannot close the guest lease");
        Check(EasyTierSession.TryArmQuickReload(recoveryService, recoveryRoom)
            && !EasyTierSession.CancelGuestRecovery(recoveryService, recEndpoint)
            && !recTransport.HasExited, "recovery cancel cannot interrupt an intentional Quick SL hold");
        EasyTierSession.CancelQuickReload(recoveryService, recoveryRoom);
        Check(EasyTierSession.CancelGuestRecovery(recoveryService, recEndpoint)
            && recoveryService.Disconnects == 1,
            "exact guest recovery cancellation uses one native disconnect and stops transport");
        await recTransport.Completion;
        Check(recTransport.HasExited && !EasyTierSession.IsRunning,
            "guest recovery cancellation leaves managed transport stopped");
    }
}
finally
{
    EasyTierSession.Stop();
    await EasyTierDiagnostics.FlushAsync();
    if (savedPrefs is not null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(prefsPath)!);
        File.WriteAllBytes(prefsPath, savedPrefs);
    }
    else if (File.Exists(prefsPath))
    {
        File.Delete(prefsPath);
    }
    if (Directory.Exists(diagRoot))
        Directory.Delete(diagRoot, recursive: true);
}

static int ReserveClosedPort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

sealed class FakeGameService : INetClientGameService
{
    public bool IsConnected { get; set; }
    public int Disconnects { get; private set; }
    public event Action<NetErrorInfo>? Disconnected;
    public Action<NetErrorInfo>? Handlers => Disconnected;
    public void Disconnect(NetError reason, bool now = false)
    {
        ++Disconnects;
        IsConnected = false;
        Disconnected?.Invoke(new(reason, SelfInitiated: true));
    }
}

sealed class LoopbackMockRelay : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly uint _relayId;
    private readonly bool _blackhole;

    public int Port { get; }
    public string Endpoint => $"tcp://127.0.0.1:{Port}";

    public LoopbackMockRelay(uint relayId = 9001, bool blackhole = false)
    {
        _relayId = relayId;
        _blackhole = blackhole;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            if (_blackhole)
            {
                try { await Task.Delay(Timeout.Infinite, _cts.Token); }
                catch { }
                return;
            }
            uint peerId = 0;
            byte[] lenBuf = new byte[4];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(lenBuf, _cts.Token);
                    int len = (int)Le(lenBuf);
                    if (len is < 16 or > 65536) return;
                    byte[] frame = new byte[len];
                    await stream.ReadExactlyAsync(frame, _cts.Token);
                    byte type = frame[8];
                    if (type == 2)
                    {
                        var req = new Pb(frame[16..]);
                        peerId = (uint)req.Num(2);
                        byte[] body = Join(N(1, 0xd1e1a5e1), N(2, _relayId), N(3, 1), S(5, "mock-shared-relay"), B(6, new byte[32]));
                        await WriteFrameAsync(stream, _relayId, 0, 2, body);
                    }
                    else if (type == 4 && peerId != 0)
                    {
                        await WriteFrameAsync(stream, peerId, _relayId, 5, frame[16..]);
                    }
                    else if (type == 8 && peerId != 0)
                    {
                        var rpc = new Pb(frame[16..]);
                        ulong tx = rpc.Num(3);
                        byte[] content = B(1, Join(N(1, 1), N(2, 1)));
                        byte[] reply = Join(N(1, _relayId), N(2, peerId), N(3, tx), B(5, content), N(6, 0), N(7, 1), B(10, Join(N(1, 1), N(2, 1))));
                        await WriteFrameAsync(stream, _relayId, peerId, 9, reply);
                    }
                }
            }
            catch { }
        }
    }

    private async Task WriteFrameAsync(NetworkStream stream, uint from, uint to, byte type, byte[] body)
    {
        byte[] packet = new byte[20 + body.Length];
        Le(packet.AsSpan(0, 4), (uint)(16 + body.Length));
        Le(packet.AsSpan(4, 4), from);
        Le(packet.AsSpan(8, 4), to);
        packet[12] = type;
        packet[13] = 0;
        Le(packet.AsSpan(16, 4), (uint)body.Length);
        body.CopyTo(packet, 20);
        await stream.WriteAsync(packet, _cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}
