using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ManagedProof;
using static ManagedProof.Wire;

int checks = 0;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"FAIL: {message}");
    checks++;
}

async Task WaitUntil(Func<bool> predicate, string what, int timeoutMs = 8000)
{
    var sw = Stopwatch.StartNew();
    while (!predicate())
    {
        if (sw.ElapsedMilliseconds >= timeoutMs)
            throw new TimeoutException($"Timed out waiting for: {what}");
        await Task.Delay(15);
    }
}

static int ReserveUnusedLoopbackUdpPort()
{
    using var tmp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    return ((IPEndPoint)tmp.Client.LocalEndPoint!).Port;
}

static byte[] BuildStunAttr(ushort type, ReadOnlySpan<byte> value)
{
    int padded = (value.Length + 3) & ~3;
    byte[] attr = new byte[4 + padded];
    BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(0, 2), type);
    BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(2, 2), (ushort)value.Length);
    value.CopyTo(attr.AsSpan(4));
    return attr;
}

static byte[] BuildXorMappedAttr(IPEndPoint ep, ReadOnlySpan<byte> txId)
{
    const uint cookie = 0x2112a442;
    byte[] ipBytes = ep.Address.GetAddressBytes();
    bool v6 = ipBytes.Length == 16;
    byte[] val = new byte[4 + ipBytes.Length];
    val[0] = 0;
    val[1] = v6 ? (byte)2 : (byte)1;
    BinaryPrimitives.WriteUInt16BigEndian(val.AsSpan(2, 2), (ushort)(ep.Port ^ (int)(cookie >> 16)));
    Span<byte> mask = stackalloc byte[16];
    BinaryPrimitives.WriteUInt32BigEndian(mask, cookie);
    txId.CopyTo(mask[4..]);
    for (int i = 0; i < ipBytes.Length; i++)
        val[4 + i] = (byte)(ipBytes[i] ^ mask[i]);
    return BuildStunAttr(0x0020, val);
}

static byte[] BuildMappedAddrAttr(ushort type, IPEndPoint ep)
{
    byte[] ipBytes = ep.Address.GetAddressBytes();
    byte[] val = new byte[4 + ipBytes.Length];
    val[0] = 0;
    val[1] = ipBytes.Length == 16 ? (byte)2 : (byte)1;
    BinaryPrimitives.WriteUInt16BigEndian(val.AsSpan(2, 2), (ushort)ep.Port);
    ipBytes.CopyTo(val, 4);
    return BuildStunAttr(type, val);
}

static byte[] BuildStunResponse(ReadOnlySpan<byte> txId, params byte[][] attrs)
{
    int bodyLen = attrs.Sum(a => a.Length);
    byte[] packet = new byte[20 + bodyLen];
    packet[0] = 0x01;
    packet[1] = 0x01;
    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)bodyLen);
    BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), 0x2112a442);
    txId.CopyTo(packet.AsSpan(8, 12));
    int pos = 20;
    foreach (var a in attrs)
    {
        a.CopyTo(packet, pos);
        pos += a.Length;
    }
    return packet;
}

static byte[] BuildDnsTxtResponse(ushort id, string qname, params byte[][] txtSegments)
{
    using var ms = new MemoryStream();
    void W16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
    void W32(uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
    void WName(string name)
    {
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
    }
    W16(id);
    ms.Write([0x81, 0x80]); // QR=1, RD=1, RA=1, RCODE=0
    W16(1); // QDCOUNT
    W16(1); // ANCOUNT
    W16(0); // NSCOUNT
    W16(0); // ARCOUNT
    WName(qname);
    W16(16); // TXT
    W16(1);  // IN
    // Answer RR using compression pointer to offset 12
    ms.Write([0xc0, 0x0c]);
    W16(16); // TXT
    W16(1);  // IN
    W32(60); // TTL
    int rdLen = txtSegments.Sum(s => 1 + s.Length);
    W16((ushort)rdLen);
    foreach (var seg in txtSegments)
    {
        ms.WriteByte((byte)seg.Length);
        ms.Write(seg);
    }
    return ms.ToArray();
}

// ============================================================================
// 1. ManagedStun.Decode & Discover (positive + negative / fault-injection)
// ============================================================================
Console.WriteLine("== 1. ManagedStun Decode & Discover ==");
{
    ManagedStun.FixtureServer = null;
    ManagedStun.FixtureAlternate = null;
    ManagedStun.FixtureV6 = null;

    byte[] txId = RandomNumberGenerator.GetBytes(12);
    var pubV4 = new IPEndPoint(IPAddress.Parse("1.2.3.4"), 45678);
    var pubV6 = new IPEndPoint(IPAddress.Parse("2606:4700::1234"), 51234);
    var otherV4 = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 3479);

    // Positive: pure 0x0020 IPv4 & IPv6
    Assert(Equals(ManagedStun.Decode(BuildStunResponse(txId, BuildXorMappedAttr(pubV4, txId)), txId), pubV4),
        "STUN Decode accepts clean IPv4 XOR-MAPPED-ADDRESS");
    Assert(Equals(ManagedStun.Decode(BuildStunResponse(txId, BuildXorMappedAttr(pubV6, txId)), txId), pubV6),
        "STUN Decode accepts clean IPv6 XOR-MAPPED-ADDRESS");

    // Positive: standard RFC 3489/5389/5780/8489 attributes alongside 0x0020 (before and after)
    byte[] rfcRich = BuildStunResponse(txId,
        BuildMappedAddrAttr(0x0001, pubV4),          // MAPPED-ADDRESS
        BuildMappedAddrAttr(0x0004, otherV4),        // SOURCE-ADDRESS
        BuildMappedAddrAttr(0x0005, otherV4),        // CHANGED-ADDRESS
        BuildMappedAddrAttr(0x000B, otherV4),        // OTHER-ADDRESS
        BuildXorMappedAttr(pubV4, txId),             // XOR-MAPPED-ADDRESS
        BuildStunAttr(0x0008, new byte[20]),         // MESSAGE-INTEGRITY
        BuildStunAttr(0x001C, new byte[32]),         // MESSAGE-INTEGRITY-SHA256
        BuildStunAttr(0x0026, new byte[6]),          // PADDING (unaligned -> padded to 8)
        BuildStunAttr(0x0027, [0x0d, 0x96]),         // RESPONSE-PORT (padded to 4)
        BuildStunAttr(0x8022, Encoding.UTF8.GetBytes("coturn-4.6")), // SOFTWARE
        BuildStunAttr(0x8028, new byte[4]));         // FINGERPRINT
    Assert(Equals(ManagedStun.Decode(rfcRich, txId), pubV4),
        "STUN Decode accepts standard RFC 3489/5389/5780/8489 attributes alongside 0x0020");

    // Negative: only 0x0001 without 0x0020
    Assert(ManagedStun.Decode(BuildStunResponse(txId, BuildMappedAddrAttr(0x0001, pubV4)), txId) is null,
        "STUN Decode rejects response missing 0x0020 XOR-MAPPED-ADDRESS");

    // Negative: unknown comprehension-required attribute (< 0x8000)
    Assert(ManagedStun.Decode(BuildStunResponse(txId,
        BuildXorMappedAttr(pubV4, txId), BuildStunAttr(0x0099, new byte[4])), txId) is null,
        "STUN Decode rejects unknown comprehension-required attribute");
    Assert(ManagedStun.Decode(BuildStunResponse(txId,
        BuildXorMappedAttr(pubV4, txId), BuildStunAttr(0x0009, new byte[8])), txId) is null,
        "STUN Decode rejects ERROR-CODE attribute in success response");

    // Negative: duplicate 0x0020
    Assert(ManagedStun.Decode(BuildStunResponse(txId,
        BuildXorMappedAttr(pubV4, txId), BuildXorMappedAttr(pubV4, txId)), txId) is null,
        "STUN Decode rejects duplicate 0x0020");

    // Negative: wrong txid, wrong cookie, wrong type, truncated, length mismatch, oversize
    byte[] wrongTx = (byte[])txId.Clone();
    wrongTx[0] ^= 0xff;
    byte[] validPacket = BuildStunResponse(txId, BuildXorMappedAttr(pubV4, txId));
    Assert(ManagedStun.Decode(validPacket, wrongTx) is null, "STUN Decode rejects wrong txid");

    byte[] badCookie = (byte[])validPacket.Clone();
    badCookie[4] ^= 1;
    Assert(ManagedStun.Decode(badCookie, txId) is null, "STUN Decode rejects wrong magic cookie");

    byte[] badType = (byte[])validPacket.Clone();
    badType[1] = 0x11;
    Assert(ManagedStun.Decode(badType, txId) is null, "STUN Decode rejects non-Binding-Success type");

    Assert(ManagedStun.Decode(validPacket.AsSpan(0, 19), txId) is null, "STUN Decode rejects < 20B packet");
    Assert(ManagedStun.Decode(validPacket.AsSpan(0, validPacket.Length - 4), txId) is null, "STUN Decode rejects truncated packet");

    byte[] badAttrLen = (byte[])validPacket.Clone();
    BinaryPrimitives.WriteUInt16BigEndian(badAttrLen.AsSpan(22, 2), 99);
    Assert(ManagedStun.Decode(badAttrLen, txId) is null, "STUN Decode rejects out-of-bounds attribute length");

    // Negative: loopback rejected when FixtureServer is null
    Assert(!ManagedStun.ValidCandidate(new IPEndPoint(IPAddress.Loopback, 40000)),
        "ValidCandidate rejects loopback when FixtureServer is null");
    Assert(!ManagedStun.ValidCandidate(new IPEndPoint(IPAddress.Parse("1.2.3.4"), 80)),
        "ValidCandidate rejects privileged port < 1024");
    Assert(!ManagedStun.ValidCandidate(new IPEndPoint(IPAddress.Parse("fe80::1"), 40000)),
        "ValidCandidate rejects link-local IPv6");
    Assert(!ManagedStun.ValidCandidate(new IPEndPoint(IPAddress.Parse("2002:0102:0304::1"), 40000)),
        "ValidCandidate rejects 6to4 IPv6");
    Assert(!ManagedStun.ValidCandidate(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 40000)),
        "ValidCandidate rejects documentation IPv6");
    Assert(ManagedStun.Decode(BuildStunResponse(txId,
        BuildXorMappedAttr(new IPEndPoint(IPAddress.Loopback, 40000), txId)), txId) is null,
        "STUN Decode rejects loopback candidate when FixtureServer is null");
    Assert(ManagedStun.Decode(BuildStunResponse(txId,
        BuildXorMappedAttr(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 40000), txId)), txId) is null,
        "STUN Decode rejects RFC1918 private candidate");

    // Live UDP Discover test 1: RFC attributes + bogus packets first + unreachable IPv6 server does NOT fault or discard IPv4!
    using var mockStun1 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var stun1Ep = (IPEndPoint)mockStun1.Client.LocalEndPoint!;
    int deadPort = ReserveUnusedLoopbackUdpPort();
    using var stunServerCts = new CancellationTokenSource();
    var stunServerTask = Task.Run(async () =>
    {
        try
        {
            while (!stunServerCts.IsCancellationRequested)
            {
                var req = await mockStun1.ReceiveAsync(stunServerCts.Token);
                if (req.Buffer.Length < 20) continue;
                byte[] id = req.Buffer[8..20];
                // Inject 1 wrong-txid packet + 1 truncated garbage packet before valid RFC-rich reply
                byte[] badId = (byte[])id.Clone();
                badId[0] ^= 0xAA;
                await mockStun1.SendAsync(BuildStunResponse(badId, BuildXorMappedAttr(req.RemoteEndPoint, badId)), req.RemoteEndPoint, stunServerCts.Token);
                await mockStun1.SendAsync(new byte[] { 1, 2, 3 }, req.RemoteEndPoint, stunServerCts.Token);
                var mapped = new IPEndPoint(IPAddress.Loopback, req.RemoteEndPoint.Port);
                byte[] reply = BuildStunResponse(id,
                    BuildMappedAddrAttr(0x0001, mapped),
                    BuildMappedAddrAttr(0x0004, stun1Ep),
                    BuildMappedAddrAttr(0x0005, stun1Ep),
                    BuildMappedAddrAttr(0x000B, stun1Ep),
                    BuildXorMappedAttr(mapped, id),
                    BuildStunAttr(0x8022, Encoding.UTF8.GetBytes("test-stun")));
                await mockStun1.SendAsync(reply, req.RemoteEndPoint, stunServerCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    });

    try
    {
        // Scenario A: first succeeds, alternate is dead (ICMP Port Unreachable), v6 is unreachable global unicast IPv6
        ManagedStun.FixtureServer = stun1Ep;
        ManagedStun.FixtureAlternate = new IPEndPoint(IPAddress.Loopback, deadPort);
        ManagedStun.FixtureV6 = new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 3478);

        using var clientUdp = ManagedStun.Bind();
        var resA = await ManagedStun.Discover(clientUdp, CancellationToken.None);
        int localPort = ((IPEndPoint)clientUdp.Client.LocalEndPoint!).Port;
        Assert(resA.Candidate is not null && resA.Candidate.Port == localPort && IPAddress.Loopback.Equals(resA.Candidate.Address),
            $"STUN Discover preserves IPv4 mapping despite unreachable IPv6 and dead alternate (got {resA.Candidate})");
        Assert(resA.Rejected >= 2, $"STUN Discover counted rejected invalid datagrams before valid reply (rejected={resA.Rejected})");
        Assert(resA.V6 is null, "Unreachable IPv6 cleanly yields V6=null without faulting");

        // Scenario B: FIRST STUN server is dead (ICMP Port Unreachable), SECOND STUN server succeeds!
        ManagedStun.FixtureServer = new IPEndPoint(IPAddress.Loopback, deadPort);
        ManagedStun.FixtureAlternate = stun1Ep;
        ManagedStun.FixtureV6 = new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 3478);

        using var clientUdp2 = ManagedStun.Bind();
        var resB = await ManagedStun.Discover(clientUdp2, CancellationToken.None);
        int localPort2 = ((IPEndPoint)clientUdp2.Client.LocalEndPoint!).Port;
        Assert(resB.Candidate is not null && resB.Candidate.Port == localPort2,
            $"STUN Discover fails over to second server when first fails (got {resB.Candidate})");
        Assert(resB.Hint == "仅一个地址发现点有结果", $"STUN Discover hint reflects single-server failover (got '{resB.Hint}')");
    }
    finally
    {
        stunServerCts.Cancel();
        mockStun1.Dispose();
        await stunServerTask;
        ManagedStun.FixtureServer = null;
        ManagedStun.FixtureAlternate = null;
        ManagedStun.FixtureV6 = null;
    }
}

// ============================================================================
// 2. ManagedDirectPath high-RTT sliding window & BondTransport probe window + priority queue + LaneChoice
// ============================================================================
Console.WriteLine("== 2. ManagedDirectPath, ProbeWindow, PriorityDatagramQueue & LaneChoice ==");
{
    ManagedStun.FixtureServer = new IPEndPoint(IPAddress.Loopback, 3478);
    try
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] epoch = RandomNumberGenerator.GetBytes(32);
        var hostEp = new IPEndPoint(IPAddress.Loopback, 41001);
        var guestEp = new IPEndPoint(IPAddress.Loopback, 41002);
        using var hostPath = new ManagedDirectPath([guestEp], key, epoch, host: true);
        using var guestPath = new ManagedDirectPath([hostEp], key, epoch, host: false);

        // 350ms RTT check: Probe 0 at t=-500, Probe 0b at t=-250, Echo(0) arrives at t=-150 (350ms RTT)
        byte[] p0 = hostPath.Probe(0)!;
        byte[] p0b = hostPath.Probe(250)!;
        var (e0, _) = guestPath.Receive(p0, hostEp, 175);
        Assert(e0 is not null, "Guest echoes p0 for 350ms RTT test");
        hostPath.Receive(e0!, guestEp, 350);
        Assert(hostPath.Ready(350) && hostPath.Rtt(350) == 350 && hostPath.Rejected == 0,
            $"ManagedDirectPath survives 350ms delayed Echo (rtt={hostPath.Rtt(350)})");

        // Send probes at t=1000, t=1250, t=1500 before any Echo returns (simulating 600ms RTT!)
        byte[]? p1 = hostPath.Probe(1000);
        byte[]? p2 = hostPath.Probe(1250);
        byte[]? p3 = hostPath.Probe(1500);
        Assert(p1 is not null && p2 is not null && p3 is not null && p0b is not null, "ManagedDirectPath emits 3 probes at 250ms intervals");
        Assert(hostPath.NextProbeDelayMs(1550) == 200, "NextProbeDelayMs computes exact bounded delay");
        Assert(hostPath.NextProbeDelayMs(1800) == 0, "NextProbeDelayMs clamps overdue probe to 0");

        // Guest echoes p1 at t=1300, echo arrives back at host at t=1600 (600ms RTT, AFTER p2 & p3 were issued!)
        var (e1, _) = guestPath.Receive(p1!, hostEp, 1300);
        Assert(e1 is not null, "Guest echoes p1");
        var (r1, _) = hostPath.Receive(e1!, guestEp, 1600);
        Assert(r1 is null, "Echo does not produce another reply");
        Assert(hostPath.Ready(1600), "ManagedDirectPath survives 600ms delayed Echo");
        Assert(hostPath.Rtt(1600) == 600, $"ManagedDirectPath measures exact 600ms RTT (got {hostPath.Rtt(1600)})");
        Assert(hostPath.Rejected == 0, "No false rejections on 600ms delayed Echo");

        // Echo for p2 arrives at t=1850 (600ms RTT) -> still matches!
        var (e2, _) = guestPath.Receive(p2!, hostEp, 1550);
        Assert(e2 is not null, "Guest echoes p2");
        hostPath.Receive(e2!, guestEp, 1850);
        Assert(hostPath.Ready(1850) && hostPath.Rtt(1850) == 600 && hostPath.Rejected == 0,
            "ManagedDirectPath keeps matching sliding-window probes at 600ms RTT");

        // Replaying e2 is rejected!
        int beforeRej = hostPath.Rejected;
        hostPath.Receive(e2!, guestEp, 1860);
        Assert(hostPath.Rejected == beforeRej + 1, "Replayed Echo is rejected");

        // Expired probe (sent at t=1500, arrives at t=2700 -> age 1200 > 1100 HealthyMs) is rejected!
        var (e3, _) = guestPath.Receive(p3!, hostEp, 2100);
        beforeRej = hostPath.Rejected;
        hostPath.Receive(e3!, guestEp, 2700);
        Assert(hostPath.Rejected == beforeRej + 1, "Expired Echo (>1100ms) is rejected");

        // Out-of-order: send p4 at t=2750, p5 at t=3000; echo p5 arrives at t=3100 (100ms RTT), then stale echo p4 arrives at t=3150 -> rejected so RTT stays 100ms!
        byte[] p4 = hostPath.Probe(2750)!;
        byte[] p5 = hostPath.Probe(3000)!;
        var (e4, _) = guestPath.Receive(p4, hostEp, 2850);
        var (e5, _) = guestPath.Receive(p5, hostEp, 3050);
        hostPath.Receive(e5!, guestEp, 3100);
        Assert(hostPath.Rtt(3100) == 100, "Newer Echo sets 100ms RTT");
        beforeRej = hostPath.Rejected;
        hostPath.Receive(e4!, guestEp, 3150);
        Assert(hostPath.Rejected == beforeRej + 1 && hostPath.Rtt(3150) == 100,
            "Stale older Echo arriving after newer Echo is rejected and does not regress RTT");

        // Idempotent Dispose & post-dispose safety
        hostPath.Dispose();
        hostPath.Dispose();
        Assert(!hostPath.Ready(3150) && hostPath.Probe(3500) is null && hostPath.Game([1, 2, 3], 3150) is null,
            "ManagedDirectPath is safe and returns false/null after Dispose");
    }
    finally
    {
        ManagedStun.FixtureServer = null;
    }

    // BondTransport.ProbeWindow & HostProbeWindow high-RTT tests (600ms–1200ms)
    var pw = new BondTransport.ProbeWindow();
    pw.Record(101, 0);
    pw.Record(102, 500);
    pw.Record(103, 1000);
    Assert(pw.TryMatch(101, 1200, 1800, out long pwRtt1) && pwRtt1 == 1200,
        $"ProbeWindow matches 1200ms delayed challenge after 2 newer probes (rtt={pwRtt1})");
    Assert(!pw.TryMatch(101, 1210, 1800, out _), "ProbeWindow rejects replay of consumed challenge");
    Assert(pw.TryMatch(102, 1300, 1800, out long pwRtt2) && pwRtt2 == 800,
        $"ProbeWindow matches subsequent 800ms challenge (rtt={pwRtt2})");
    Assert(!pw.TryMatch(103, 3000, 1800, out _), "ProbeWindow rejects expired challenge (>1800ms)");

    var hpw = new BondTransport.HostProbeWindow();
    hpw.Record(201, 0);
    hpw.Record(202, 500);
    hpw.Record(203, 1000);
    Assert(hpw.TryMatchRtt(201, 750, 1800, out long hRtt1) && hRtt1 == 750,
        $"HostProbeWindow matches 750ms Type-4 RTT ack (rtt={hRtt1})");
    Assert(!hpw.TryMatchRtt(201, 760, 1800, out _), "HostProbeWindow rejects duplicate Type-4 RTT ack");
    Assert(hpw.TryMatchEcho(201, 800, 1800), "HostProbeWindow still allows Type-1/2 echo confirm for 201");
    Assert(!hpw.TryMatchEcho(201, 810, 1800), "HostProbeWindow rejects duplicate Type-1/2 echo confirm");
    Assert(hpw.TryMatchRtt(202, 1150, 1800, out long hRtt2) && hRtt2 == 650,
        $"HostProbeWindow matches subsequent 650ms Type-4 ack (rtt={hRtt2})");

    // BondTransport.PriorityDatagramQueue: probe priority under 100% full 64-packet game burst!
    var pq = new BondTransport.PriorityDatagramQueue();
    for (int i = 0; i < 64; i++)
        Assert(pq.TryEnqueueData((1, 44001, 33771, [(byte)i])), $"Data queue accepts packet {i}");
    Assert(!pq.TryEnqueueData((1, 44001, 33771, [99])), "65th data packet dropped when 64-slot queue is full");

    // Enqueue 3 probes while DataQueue is completely full!
    pq.EnqueueProbe((1, 44001, 33772, [0xAA, 1]));
    pq.EnqueueProbe((1, 44001, 33772, [0xAA, 2]));
    pq.EnqueueProbe((1, 44001, 33772, [0xAA, 3]));

    // Next 3 dequeued items MUST be the 3 probes BEFORE any of the 64 game frames!
    for (byte p = 1; p <= 3; p++)
    {
        var item = await pq.ReadNextAsync(CancellationToken.None);
        Assert(item.To == 33772 && item.Bytes[0] == 0xAA && item.Bytes[1] == p,
            $"PriorityDatagramQueue dequeued probe #{p} ahead of full 64-packet game burst");
    }
    var firstData = await pq.ReadNextAsync(CancellationToken.None);
    Assert(firstData.To == 33771 && firstData.Bytes[0] == 0,
        "PriorityDatagramQueue resumes game data in FIFO order after probes");

    // BondTransport.LaneChoice: unmeasured lane must not block switching to measured lane
    var lc1 = new BondTransport.LaneChoice();
    Assert(lc1.Pick([-1, 25, -2, -2], 0) == 1, "LaneChoice initially prefers measured lane over unmeasured lane");

    var lc2 = new BondTransport.LaneChoice();
    Assert(lc2.Pick([-1, -1, -2, -2], 0) == 0, "LaneChoice picks lane 0 when both unmeasured");
    Assert(lc2.Pick([-1, 25, -2, -2], 500) == 0, "LaneChoice respects 1600ms hysteresis before switching");
    Assert(lc2.Pick([-1, 25, -2, -2], 1600) == 1, "LaneChoice switches from unmeasured lane 0 to measured lane 1 after 1600ms");
    Assert(lc2.Pick([15, 25, -2, -2], 3500) == 1, "LaneChoice keeps lane 1 when diff (10ms) < 18ms");
    Assert(lc2.Pick([5, 25, -2, -2], 3500) == 0, "LaneChoice switches to lane 0 when diff (20ms) >= 18ms");
    Assert(lc2.Pick([5, 25, -2, -2], 3600) == 0, "LaneChoice holds new lane within hysteresis");
    Assert(lc2.Pick([-1, 25, -2, -2], 5300) == 1, "LaneChoice leaves stale/unmeasured lane 0 for measured lane 1");
    Assert(lc2.Pick([-2, -2, -2, -2], 6000) == -1, "LaneChoice returns -1 when no viable lane");
}

// ============================================================================
// 3. ManagedDirectLane: ICMP resilience, event-driven delivery, timeout socket cleanup & 50-cycle stress
// ============================================================================
Console.WriteLine("== 3. ManagedDirectLane Resilience, Timeout Cleanup & 50-Cycle Stress ==");
{
    ManagedStun.FixtureServer = new IPEndPoint(IPAddress.Loopback, 3478);
    try
    {
        // 3A. Two live peers with a dead candidate port first -> survives ICMP Port Unreachable and exchanges data
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] salt = RandomNumberGenerator.GetBytes(32);
        using var pairCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var udpA = ManagedStun.Bind();
        var udpB = ManagedStun.Bind();
        var epA = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)udpA.Client.LocalEndPoint!).Port);
        var epB = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)udpB.Client.LocalEndPoint!).Port);
        var deadCandidate = new IPEndPoint(IPAddress.Loopback, ReserveUnusedLoopbackUdpPort());

        var rxA = new ConcurrentQueue<byte[]>();
        var rxB = new ConcurrentQueue<byte[]>();
        await using var laneA = new ManagedDirectLane([deadCandidate, epB], key, salt, host: true,
            (frame, _) => { rxA.Enqueue(frame); return Task.FromResult(true); }, pairCts.Token, udpA);
        await using var laneB = new ManagedDirectLane([deadCandidate, epA], key, salt, host: false,
            (frame, _) => { rxB.Enqueue(frame); return Task.FromResult(true); }, pairCts.Token, udpB);

        await WaitUntil(() => laneA.Ready && laneB.Ready, "ManagedDirectLane pair ready despite dead candidate #0", 5000);
        Assert(laneA.Ready && laneB.Ready, "ManagedDirectLane establishes P2P despite ICMP error on dead candidate");

        byte[] msgAB = Encoding.UTF8.GetBytes("hello-from-host-direct");
        byte[] msgBA = Encoding.UTF8.GetBytes("hello-from-guest-direct");
        Assert(laneA.TrySend(msgAB), "Host ManagedDirectLane TrySend succeeds");
        Assert(laneB.TrySend(msgBA), "Guest ManagedDirectLane TrySend succeeds");
        await WaitUntil(() => !rxB.IsEmpty && !rxA.IsEmpty && laneA.Tx >= 1 && laneA.Rx >= 1 && laneB.Tx >= 1 && laneB.Rx >= 1,
            "Bidirectional ManagedDirectLane delivery", 3000);
        Assert(rxB.TryDequeue(out var gotB) && gotB.SequenceEqual(msgAB), "Guest received exact direct frame");
        Assert(rxA.TryDequeue(out var gotA) && gotA.SequenceEqual(msgBA), "Host received exact direct frame");
        Assert(laneA.Tx >= 1 && laneA.Rx >= 1 && laneB.Tx >= 1 && laneB.Rx >= 1, "ManagedDirectLane counters incremented");

        // 3B. Probe timeout MUST dispose adopted UDP socket, crypto & CTS even before DisposeAsync is called!
        var orphanUdp = ManagedStun.Bind();
        var unverifiedLane = new ManagedDirectLane(
            [new IPEndPoint(IPAddress.Loopback, ReserveUnusedLoopbackUdpPort())],
            RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), host: true,
            (_, _) => Task.FromResult(true), CancellationToken.None, orphanUdp, unverifiedTimeoutMs: 120);

        await WaitUntil(() => unverifiedLane.Finished, "Unverified ManagedDirectLane finishes on probe timeout", 3000);
        Assert(!unverifiedLane.Ready && unverifiedLane.Finished, "Timed-out ManagedDirectLane reports Finished=true, Ready=false");
        Assert(!unverifiedLane.TrySend([1, 2, 3]), "TrySend returns false after timeout without throwing");
        bool socketDisposedOnTimeout = false;
        try { await orphanUdp.SendAsync(new byte[] { 1 }, new IPEndPoint(IPAddress.Loopback, 9)); }
        catch (ObjectDisposedException) { socketDisposedOnTimeout = true; }
        Assert(socketDisposedOnTimeout, "Adopted UdpClient is disposed immediately on probe timeout (0 socket leak)");

        // Concurrent repeated DisposeAsync after timeout -> 0 ObjectDisposedException
        await Task.WhenAll(unverifiedLane.DisposeAsync().AsTask(), unverifiedLane.DisposeAsync().AsTask());
        Assert(true, "Concurrent repeated DisposeAsync after timeout succeeds with 0 exceptions");

        // 3C. 50-cycle concurrent TrySend + DisposeAsync + timeout stress
        int odeCount = 0;
        int leakedSockets = 0;
        for (int cycle = 0; cycle < 50; cycle++)
        {
            using var cycleCts = new CancellationTokenSource();
            var sUdp = ManagedStun.Bind();
            var targetEp = new IPEndPoint(IPAddress.Loopback, ReserveUnusedLoopbackUdpPort());
            int timeoutMs = (cycle % 2 == 0) ? 60 : 500;
            var stressLane = new ManagedDirectLane(
                [targetEp], RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32),
                host: (cycle % 2 == 0), (_, _) => Task.FromResult(true), cycleCts.Token, sUdp, unverifiedTimeoutMs: timeoutMs);

            var sendTask = Task.Run(() =>
            {
                byte[] payload = new byte[64];
                for (int j = 0; j < 200; j++)
                {
                    try { stressLane.TrySend(payload); _ = stressLane.Ready; _ = stressLane.Rtt; _ = stressLane.UsesIPv6; }
                    catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                }
            });

            if (cycle % 3 == 0)
            {
                // Race DisposeAsync with parent cancel and concurrent DisposeAsync
                var d1 = Task.Run(async () => { try { await stressLane.DisposeAsync(); } catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); } });
                var d2 = Task.Run(async () => { try { await stressLane.DisposeAsync(); } catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); } });
                cycleCts.Cancel();
                await Task.WhenAll(sendTask, d1, d2);
            }
            else if (cycle % 3 == 1)
            {
                // Let timeout race with concurrent DisposeAsync
                await Task.Delay(timeoutMs - 10);
                var d1 = Task.Run(async () => { try { await stressLane.DisposeAsync(); } catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); } });
                var d2 = Task.Run(async () => { try { await stressLane.DisposeAsync(); } catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); } });
                await Task.WhenAll(sendTask, d1, d2);
            }
            else
            {
                // Wait for natural timeout, then dispose twice
                await WaitUntil(() => stressLane.Finished, $"stress cycle {cycle} timeout", 3000);
                await sendTask;
                try
                {
                    await Task.WhenAll(stressLane.DisposeAsync().AsTask(), stressLane.DisposeAsync().AsTask());
                }
                catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
            }

            bool disposed = false;
            try { await sUdp.SendAsync(new byte[] { 1 }, targetEp); }
            catch (ObjectDisposedException) { disposed = true; }
            if (!disposed) leakedSockets++;
        }
        Assert(odeCount == 0, $"50-cycle ManagedDirectLane stress had 0 ObjectDisposedException (got {odeCount})");
        Assert(leakedSockets == 0, $"50-cycle ManagedDirectLane stress had 0 leaked sockets (got {leakedSockets})");
    }
    finally
    {
        ManagedStun.FixtureServer = null;
    }
}

// ============================================================================
// 4. RelayDiscovery: site-local IPv6 DNS filter & UTF-8 IDN TXT decoding + UdpRelay interleaving
// ============================================================================
Console.WriteLine("== 4. RelayDiscovery DNS Filtering, UTF-8 TXT & UdpRelay Interleaving ==");
{
    var rawDns = new[]
    {
        IPAddress.Parse("fec0:0:0:ffff::1"),
        IPAddress.Parse("fec0:0:0:ffff::2"),
        IPAddress.Parse("fec0:0:0:ffff::3"),
        IPAddress.Any,
        IPAddress.IPv6Any,
        IPAddress.Parse("2001:4860:4860::8888"),
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8"),
        IPAddress.Parse("1.1.1.1"), // duplicate
    };
    var selectedDns = RelayDiscovery.SelectDnsServers(rawDns);
    Assert(selectedDns.Length == 3, $"SelectDnsServers returns 3 valid servers (got {selectedDns.Length})");
    Assert(selectedDns.All(ip => !ip.IsIPv6SiteLocal), "SelectDnsServers filters all fec0:0:0:ffff::* site-local placeholders");
    Assert(selectedDns[0].Equals(IPAddress.Parse("1.1.1.1")), $"SelectDnsServers prioritizes IPv4 first (got {selectedDns[0]})");
    Assert(selectedDns[1].Equals(IPAddress.Parse("2001:4860:4860::8888")), $"SelectDnsServers interleaves global IPv6 second (got {selectedDns[1]})");
    Assert(selectedDns[2].Equals(IPAddress.Parse("8.8.8.8")), $"SelectDnsServers includes second IPv4 third (got {selectedDns[2]})");

    // Host NIC discovery never throws and never returns site-local IPv6 placeholders
    var hostDns = RelayDiscovery.DiscoverDnsServers();
    Assert(hostDns.All(ip => !ip.IsIPv6SiteLocal), "DiscoverDnsServers returns no site-local IPv6 placeholders");

    // UTF-8 IDN TXT decoding (single segment AND split mid-UTF-8 character across 2 segments!)
    string idnRecord = "wss://et.南梁.com:11011";
    byte[] utf8Bytes = Encoding.UTF8.GetBytes(idnRecord);
    byte[] singleSegResp = BuildDnsTxtResponse(0x1234, "txt.example.com", utf8Bytes);
    var parsedSingle = RelayDiscovery.ReadAnswers(singleSegResp, 0x1234, "txt.example.com", 16);
    Assert(parsedSingle.Length == 1 && parsedSingle[0] == idnRecord,
        $"ReadAnswers decodes UTF-8 IDN TXT accurately (got '{parsedSingle.FirstOrDefault()}')");

    // Split right in the middle of the 3-byte UTF-8 sequence for '南' (offset 10 -> splits E5 | 8D 97)
    int splitAt = Encoding.UTF8.GetByteCount("wss://et.") + 1;
    byte[] seg1 = utf8Bytes[..splitAt];
    byte[] seg2 = utf8Bytes[splitAt..];
    byte[] splitSegResp = BuildDnsTxtResponse(0x5678, "txt.example.com", seg1, seg2);
    var parsedSplit = RelayDiscovery.ReadAnswers(splitSegResp, 0x5678, "txt.example.com", 16);
    Assert(parsedSplit.Length == 1 && parsedSplit[0] == idnRecord,
        $"ReadAnswers decodes multi-segment UTF-8 TXT without splitting multibyte chars (got '{parsedSplit.FirstOrDefault()}')");

    // Live loopback UDP QueryServer test returning UTF-8 IDN TXT
    using var mockDns = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var dnsEp = (IPEndPoint)mockDns.Client.LocalEndPoint!;
    using var dnsCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var dnsTask = Task.Run(async () =>
    {
        var req = await mockDns.ReceiveAsync(dnsCts.Token);
        ushort qid = BinaryPrimitives.ReadUInt16BigEndian(req.Buffer.AsSpan(0, 2));
        byte[] resp = BuildDnsTxtResponse(qid, "relay.example.com", utf8Bytes);
        await mockDns.SendAsync(resp, req.RemoteEndPoint, dnsCts.Token);
    });
    var queried = await RelayDiscovery.QueryServer(dnsEp, "relay.example.com", 16, dnsCts.Token);
    await dnsTask;
    Assert(queried.Length == 1 && queried[0] == idnRecord, "Live QueryServer returns UTF-8 IDN TXT record");

    // UdpRelay.SelectCandidates: 4 AAAA before 2 A -> interleaves IPv4 & IPv6!
    var dnsAddrs = new[]
    {
        IPAddress.Parse("2606:4700::1"),
        IPAddress.Parse("2606:4700::2"),
        IPAddress.Parse("2606:4700::3"),
        IPAddress.Parse("2606:4700::4"),
        IPAddress.Parse("1.2.3.4"),
        IPAddress.Parse("5.6.7.8"),
    };
    var interleaved = UdpRelay.SelectCandidates(dnsAddrs, discovered: false, max: 4);
    Assert(interleaved.Length == 4, "UdpRelay.SelectCandidates returns 4 candidates");
    Assert(interleaved[0].Equals(IPAddress.Parse("1.2.3.4")) &&
           interleaved[1].Equals(IPAddress.Parse("2606:4700::1")) &&
           interleaved[2].Equals(IPAddress.Parse("5.6.7.8")) &&
           interleaved[3].Equals(IPAddress.Parse("2606:4700::2")),
        $"UdpRelay.SelectCandidates interleaves IPv4/IPv6 instead of taking 4 AAAA (got {string.Join(", ", interleaved.Select(x => x.ToString()))})");

    var discoveredOnly = UdpRelay.SelectCandidates(
        [IPAddress.Parse("2606:4700::1"), IPAddress.Parse("192.168.1.5"), IPAddress.Parse("1.2.3.4")],
        discovered: true, max: 4);
    Assert(discoveredOnly.Length == 1 && discoveredOnly[0].Equals(IPAddress.Parse("1.2.3.4")),
        "UdpRelay.SelectCandidates enforces PublicV4 when discovered=true");
}

// ============================================================================
// 5. Peer: route refresh/expiry, anti-flapping, uint32 overflow -> InvalidDataException, Run reconnect
// ============================================================================
Console.WriteLine("== 5. Peer OSPF Expiry, Anti-Flapping, Overflow Validation & Run Reconnect ==");
{
    long fakeNow = 10_000;
    var hostIdentity = new Peer.PeerIdentity(0x0a000001);
    using var hostPeer = new Peer("test-room", "test-secret", hostIdentity, "host-tok", null) { Clock = () => fakeNow };

    // 5A. Route refresh & expiry + identity.Lease freeing departed guest IP
    uint guestIp = 0x0a000040;
    hostPeer.ApplyRouteAnnouncement(guestIp, 5001, "guest-1", fakeNow);
    Assert(hostPeer.Route(guestIp, out uint routed) && routed == 5001, "Route added at t=10s");

    // Refresh at t=40s (30s later) -> Last updated to 40s
    fakeNow = 40_000;
    hostPeer.ApplyRouteAnnouncement(guestIp, 5001, "guest-1", fakeNow);

    // At t=70s (60s after initial, 30s after refresh) -> STILL alive because Last was refreshed!
    fakeNow = 70_000;
    Assert(hostPeer.Route(guestIp, out routed) && routed == 5001,
        "Refreshed OSPF route stays valid past initial 45s window");

    // At t=86s (46s after last refresh) -> EXPIRED!
    fakeNow = 86_000;
    Assert(!hostPeer.Route(guestIp, out _), "Stale OSPF route expires after 45s without refresh");
    // Departed guest's stale OSPF IP is now free for identity.Lease!
    uint leased = hostIdentity.Lease(6002, addr => hostPeer.Route(addr, out _));
    Assert(leased == guestIp, $"identity.Lease reclaims expired OSPF IP 10.0.0.64 (got 0x{leased:x8})");

    // 5B. Anti-flapping on same-code resume (dead H1 vs live H2 at 10.0.0.1)
    long guestNow = 100_000;
    var guestIdentity = new Peer.PeerIdentity(0x0a000040);
    using var guestPeer = new Peer("resume-room", "resume-secret", guestIdentity, "guest-tok", null) { Clock = () => guestNow };
    uint hostAddr = 0x0a000001;
    uint deadH1 = 1001;
    uint liveH2 = 2002;
    uint unannouncedSpoof = 9999;

    // Helper to build a genuine room-encrypted type-1 UDP frame from `fromPeer` (src=hostAddr -> dst=guestIp)
    byte[] BuildEncryptedDataFrame(uint fromPeer, uint toPeer, uint srcIp, uint dstIp, ushort sp, ushort dp, byte[] udpPayload)
    {
        byte[] body = IpUdp(srcIp, dstIp, sp, dp, udpPayload);
        byte[] frame = new byte[16 + body.Length + 28];
        Le(frame, fromPeer);
        Le(frame.AsSpan(4), toPeer);
        frame[8] = 1; // data
        frame[9] = 1; // encrypted
        frame[10] = 1;
        Le(frame.AsSpan(12), (uint)body.Length);
        using var cipher = new AesGcm(Derive(UTF("resume-secret"), 2), 16);
        RandomNumberGenerator.Fill(frame.AsSpan(16 + body.Length + 16, 12));
        cipher.Encrypt(frame.AsSpan(16 + body.Length + 16, 12), body,
            frame.AsSpan(16, body.Length), frame.AsSpan(16 + body.Length, 16));
        return frame;
    }

    // Reverse-order worst case: SyncRouteInfo announces live H2 FIRST, then dead H1 SECOND (so unverified route starts on dead H1!)
    guestPeer.ApplyRouteAnnouncement(hostAddr, liveH2, "live-host", guestNow);
    guestPeer.ApplyRouteAnnouncement(hostAddr, deadH1, "dead-host", guestNow);
    Assert(guestPeer.Route(hostAddr, out uint initialHost) && initialHost == deadH1,
        "Unverified initial route landed on dead H1 before traffic");

    // Live H2 sends an authenticated encrypted game packet -> promotes H2 over unverified dead H1!
    guestNow = 100_200;
    byte[] liveFrame = BuildEncryptedDataFrame(liveH2, guestPeer.Id, hostAddr, 0x0a000040, 33771, 44001, [1, 2, 3, 4]);
    await guestPeer.Handle(liveFrame, CancellationToken.None);
    Assert(guestPeer.Route(hostAddr, out uint activeHost) && activeHost == liveH2,
        $"Live authenticated H2 promoted over unverified dead H1 (got {activeHost})");
    Assert(guestPeer.Rx == 1, "Live H2 packet counted in Rx");
    var rec1 = guestPeer.Routes.Single(r => r.Ip == hostAddr);
    Assert(rec1.Id == liveH2 && rec1.Rx == 1 && rec1.Name == "live-host",
        $"Record preserved H2 identity, nickname and Rx=1 (got id={rec1.Id}, rx={rec1.Rx}, name={rec1.Name})");

    // Subsequent SyncRouteInfo still advertises dead H1 -> MUST NOT overwrite live H2 or reset records!
    guestNow = 101_000;
    guestPeer.ApplyRouteAnnouncement(hostAddr, deadH1, "dead-host", guestNow);
    Assert(guestPeer.Route(hostAddr, out activeHost) && activeHost == liveH2,
        "Stale dead H1 OSPF gossip does NOT flap 10.0.0.1 away from actively verified H2");
    var rec2 = guestPeer.Routes.Single(r => r.Ip == hostAddr);
    Assert(rec2.Id == liveH2 && rec2.Rx == 1 && rec2.Name == "live-host",
        "Stale dead H1 OSPF gossip does NOT reset records[10.0.0.1]");

    // Negative security check: unannounced peer claiming 10.0.0.1 is rejected even with valid room key
    bool spoofRejected = false;
    try { await guestPeer.Handle(BuildEncryptedDataFrame(unannouncedSpoof, guestPeer.Id, hostAddr, 0x0a000040, 33771, 44001, [9]), CancellationToken.None); }
    catch (InvalidDataException) { spoofRejected = true; }
    Assert(spoofRejected, "Unannounced peer claiming 10.0.0.1 is rejected with InvalidDataException");

    // Negative security check: even announced dead H1 cannot hijack actively verified H2
    bool staleHijackRejected = false;
    try { await guestPeer.Handle(BuildEncryptedDataFrame(deadH1, guestPeer.Id, hostAddr, 0x0a000040, 33771, 44001, [9]), CancellationToken.None); }
    catch (InvalidDataException) { staleHijackRejected = true; }
    Assert(staleHijackRejected, "Announced stale peer cannot hijack actively verified peer");

    // 5C. Handshake answer.Num(2) > uint.MaxValue throws InvalidDataException (NOT OverflowException!)
    var overflowServer = new TcpListener(IPAddress.Loopback, 0);
    overflowServer.Start();
    int overflowPort = ((IPEndPoint)overflowServer.LocalEndpoint).Port;
    var overflowAccept = Task.Run(async () =>
    {
        using var client = await overflowServer.AcceptTcpClientAsync();
        using var ns = client.GetStream();
        byte[] lenBuf = new byte[4];
        await ns.ReadExactlyAsync(lenBuf);
        byte[] req = new byte[Le(lenBuf)];
        await ns.ReadExactlyAsync(req);

        // Send handshake type=2 with answer.Num(2) = (ulong)uint.MaxValue + 5!
        byte[] body = Join(N(1, 0xd1e1a5e1), N(2, (ulong)uint.MaxValue + 5UL), N(3, 1), S(5, "other"), B(6, new byte[32]));
        byte[] resp = new byte[20 + body.Length];
        Le(resp, (uint)(16 + body.Length));
        Le(resp.AsSpan(4), 5);
        Le(resp.AsSpan(8), Le(req));
        resp[12] = 2; resp[13] = 0; resp[14] = 1;
        Le(resp.AsSpan(16), (uint)body.Length);
        body.CopyTo(resp, 20);
        await ns.WriteAsync(resp);
    });
    using (var peerOverflow = new Peer("ovf-room", "ovf-secret", 0x0a000001, "tok", null))
    {
        Exception? caught = null;
        try { await peerOverflow.Connect(new Uri($"tcp://127.0.0.1:{overflowPort}"), CancellationToken.None); }
        catch (Exception ex) { caught = ex; }
        Assert(caught is InvalidDataException,
            $"answer.Num(2) > uint.MaxValue throws InvalidDataException (got {caught?.GetType().Name ?? "none"})");
    }
    await overflowAccept;
    overflowServer.Stop();

    // 5D. Peer.Run catches InvalidDataException and reconnects cleanly
    await using var corruptOnceRelay = new MockEasyTierTcpRelay(corruptFirstPostHandshakeFrame: true);
    using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var reconnPeer = new Peer("reconn-room", "reconn-secret", 0x0a000001, "reconn-tok", null);
    await reconnPeer.Connect(corruptOnceRelay.Uri, reconnectCts.Token);
    reconnPeer.EnableReconnect();
    var runTask = reconnPeer.Run(corruptOnceRelay.Uri, reconnectCts.Token);
    await WaitUntil(() => reconnPeer.Reconnects >= 1 && reconnPeer.LinkReady,
        "Peer.Run reconnects after InvalidDataException frame corruption", 7000);
    Assert(reconnPeer.Reconnects >= 1 && reconnPeer.LinkReady,
        $"Peer.Run survived InvalidDataException and reconnected (reconnects={reconnPeer.Reconnects})");
    reconnectCts.Cancel();
    try { await runTask; } catch (OperationCanceledException) { }
}

// ============================================================================
// 6. LoopbackTransport & BondTransport: survive ConnectionRefused/Reset + 650ms RTT + burst
// ============================================================================
Console.WriteLine("== 6. LoopbackTransport & BondTransport Fault Injection (ConnectionRefused, 650ms RTT, Burst) ==");
{
    // 6A. LoopbackTransport survives host & guest loopback ConnectionRefused without terminating
    await using var relay = new MockEasyTierTcpRelay();
    using var ltCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    int hostGamePort = ReserveUnusedLoopbackUdpPort(); // CLOSED initially -> triggers real ConnectionRefused!
    int guestLocalPort = ReserveUnusedLoopbackUdpPort();
    int allowedGuestPort = ReserveUnusedLoopbackUdpPort(); // CLOSED initially!

    var hostStarted = new TaskCompletionSource<Peer>(TaskCreationOptions.RunContinuationsAsynchronously);
    var guestStarted = new TaskCompletionSource<Peer>(TaskCreationOptions.RunContinuationsAsynchronously);

    var hostTask = LoopbackTransport.RunAsync("lt-room", "lt-secret", LoopbackTransport.HostIp, hostGamePort,
        relay.Uri, null, p => hostStarted.TrySetResult(p), ltCts.Token, verifyRoute: true, nodeToken: "lt-host");
    await hostStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));

    var guestTask = LoopbackTransport.RunAsync("lt-room", "lt-secret", 0, guestLocalPort,
        relay.Uri, null, p => guestStarted.TrySetResult(p), ltCts.Token,
        allowedSource: () => Volatile.Read(ref allowedGuestPort), verifyRoute: true, nodeToken: "lt-guest");
    await guestStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));

    // Open guest client socket, send packets while hostGamePort is CLOSED (triggers real ICMP ConnectionRefused on host's connected socket!)
    using var guestApp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    Volatile.Write(ref allowedGuestPort, ((IPEndPoint)guestApp.Client.LocalEndPoint!).Port);
    for (int i = 0; i < 6; i++)
    {
        await guestApp.SendAsync(Encoding.UTF8.GetBytes($"pre-bind-{i}"), new IPEndPoint(IPAddress.Loopback, guestLocalPort));
        await Task.Delay(30);
    }
    Assert(!hostTask.IsCompleted && !guestTask.IsCompleted,
        "LoopbackTransport host & guest survive repeated ConnectionRefused when host game port is closed");

    // Now bind host game socket -> verify bidirectional game traffic still flows cleanly!
    using var hostApp = new UdpClient(new IPEndPoint(IPAddress.Loopback, hostGamePort));
    byte[] pingMsg = Encoding.UTF8.GetBytes("post-quick-reload-ping");
    byte[] pongMsg = Encoding.UTF8.GetBytes("post-quick-reload-pong");
    await guestApp.SendAsync(pingMsg, new IPEndPoint(IPAddress.Loopback, guestLocalPort));
    var gotOnHost = await hostApp.ReceiveAsync(ltCts.Token);
    Assert(gotOnHost.Buffer.SequenceEqual(pingMsg), "Host LoopbackTransport delivers packet after surviving ConnectionRefused");

    // Briefly set guest allowed port to a closed port, send from host (guest send to closed port), then restore and deliver!
    int savedGuestPort = Volatile.Read(ref allowedGuestPort);
    Volatile.Write(ref allowedGuestPort, ReserveUnusedLoopbackUdpPort());
    await hostApp.SendAsync(Encoding.UTF8.GetBytes("dropped-while-guest-closed"), gotOnHost.RemoteEndPoint);
    await Task.Delay(80);
    Assert(!guestTask.IsCompleted, "Guest LoopbackTransport survives sending to closed local port");

    Volatile.Write(ref allowedGuestPort, savedGuestPort);
    await hostApp.SendAsync(pongMsg, gotOnHost.RemoteEndPoint);
    var gotOnGuest = await guestApp.ReceiveAsync(ltCts.Token);
    Assert(gotOnGuest.Buffer.SequenceEqual(pongMsg), "Guest LoopbackTransport delivers reply after transient local port close");

    ltCts.Cancel();
    try { await Task.WhenAll(hostTask, guestTask); } catch (OperationCanceledException) { }

    // 6B. BondTransport survives ConnectionRefused AND survives 650ms RTT + 80-packet burst without blackholing!
    await using var slowRelay = new MockEasyTierTcpRelay(oneWayDelayMs: 325); // 650ms RTT (> 500ms old single-slot overwrite!)
    using var bondCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    int bondHostGamePort = ReserveUnusedLoopbackUdpPort(); // CLOSED initially -> triggers ConnectionRefused!
    int bondGuestLocalPort = ReserveUnusedLoopbackUdpPort();
    using var bondGuestApp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    int bondGuestAppPort = ((IPEndPoint)bondGuestApp.Client.LocalEndPoint!).Port;

    var epSpec = new[] { ("0-slow", new RelayDiscovery.Endpoint(slowRelay.Uri, false)) };
    var hostBond = new BondTransport(true, bondHostGamePort, "bond-room", "bond-secret", "bond-host", epSpec, () => 0, _ => { }, latencyFirst: true);
    var guestBond = new BondTransport(false, bondGuestLocalPort, "bond-room", "bond-secret", "bond-guest", epSpec, () => Volatile.Read(ref bondGuestAppPort), _ => { }, latencyFirst: true);

    var hostBondTask = hostBond.Run(sendRedundant: false, bondCts.Token);
    var guestBondTask = guestBond.Run(sendRedundant: false, bondCts.Token);

    await hostBond.Ready.WaitAsync(TimeSpan.FromSeconds(10));
    await guestBond.Ready.WaitAsync(TimeSpan.FromSeconds(12));
    Assert(guestBond.ReadyPaths == 1 && hostBond.ReadyPaths == 1,
        $"BondTransport reaches ReadyPaths=1 over 650ms RTT relay (host={hostBond.ReadyPaths}, guest={guestBond.ReadyPaths})");

    // Blast 80-packet burst while host ENet port is CLOSED -> tests BOTH ConnectionRefused resilience AND probe priority under full data queue!
    for (int i = 0; i < 80; i++)
    {
        byte[] burst = new byte[120];
        BinaryPrimitives.WriteInt32LittleEndian(burst, i);
        await bondGuestApp.SendAsync(burst, new IPEndPoint(IPAddress.Loopback, bondGuestLocalPort));
    }

    // Hold for 2.2s (> FreshMs = 1800ms) across multiple 500ms probe intervals at 650ms RTT!
    await Task.Delay(2200);
    Assert(!hostBondTask.IsCompleted && !guestBondTask.IsCompleted,
        "BondTransport survives ConnectionRefused burst without terminating");
    Assert(guestBond.ReadyPaths == 1 && hostBond.ReadyPaths == 1,
        $"BondTransport stays ReadyPaths=1 past FreshMs under 650ms RTT + 80-packet burst (host={hostBond.ReadyPaths}, guest={guestBond.ReadyPaths})");

    // Bind host ENet socket now and verify bidirectional delivery over the 650ms-RTT BondTransport!
    using var bondHostApp = new UdpClient(new IPEndPoint(IPAddress.Loopback, bondHostGamePort));
    byte[] bondPing = Encoding.UTF8.GetBytes("bond-alive-after-burst");
    byte[] bondPong = Encoding.UTF8.GetBytes("bond-host-reply-ok");
    await bondGuestApp.SendAsync(bondPing, new IPEndPoint(IPAddress.Loopback, bondGuestLocalPort));
    UdpReceiveResult hostGot;
    while (true)
    {
        hostGot = await bondHostApp.ReceiveAsync(bondCts.Token);
        if (hostGot.Buffer.SequenceEqual(bondPing)) break;
    }
    Assert(hostGot.Buffer.SequenceEqual(bondPing), "Host BondTransport delivered game frame after burst and ConnectionRefused");
    await bondHostApp.SendAsync(bondPong, hostGot.RemoteEndPoint);
    var guestGot = await bondGuestApp.ReceiveAsync(bondCts.Token);
    Assert(guestGot.Buffer.SequenceEqual(bondPong), "Guest BondTransport delivered host reply over 650ms RTT");

    // Verify BondTransport.Run finally synchronizes _direct teardown and disposes active ManagedDirectLane sockets
    ManagedStun.FixtureServer = new IPEndPoint(IPAddress.Loopback, 3478);
    var attachedDirectUdp = ManagedStun.Bind();
    try
    {
        var dummyTarget = new IPEndPoint(IPAddress.Loopback, ReserveUnusedLoopbackUdpPort());
        guestBond.StartManagedDirect(LoopbackTransport.HostIp, [dummyTarget],
            RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), attachedDirectUdp);

        bondCts.Cancel();
        try { await Task.WhenAll(hostBondTask, guestBondTask); } catch (OperationCanceledException) { }

        bool directDisposed = false;
        try { await attachedDirectUdp.SendAsync(new byte[] { 1 }, dummyTarget); }
        catch (ObjectDisposedException) { directDisposed = true; }
        Assert(directDisposed, "BondTransport.Run finally disposes active ManagedDirectLane socket");

        using var lateUdp = ManagedStun.Bind();
        bool rejectedAfterStop = false;
        try
        {
            guestBond.StartManagedDirect(LoopbackTransport.HostIp, [dummyTarget],
                RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), lateUdp);
        }
        catch (InvalidOperationException) { rejectedAfterStop = true; }
        Assert(rejectedAfterStop, "StartManagedDirect rejected after BondTransport.Run teardown");
    }
    finally
    {
        ManagedStun.FixtureServer = null;
        attachedDirectUdp.Dispose();
    }
}

// ============================================================================
// 7. Reflection Invariants Check (ManagedNatFixture contracts)
// ============================================================================
Console.WriteLine("== 7. Reflection Invariants ==");
{
    const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    Assert(typeof(ManagedStun).GetProperty("FixtureServer", F) is not null, "ManagedStun.FixtureServer preserved");
    Assert(typeof(ManagedStun).GetProperty("FixtureAlternate", F) is not null, "ManagedStun.FixtureAlternate preserved");
    Assert(typeof(ManagedStun).GetProperty("FixtureV6", F) is not null, "ManagedStun.FixtureV6 preserved");

    Assert(typeof(BondTransport).GetMethod("IsDirectReady", F) is not null, "BondTransport.IsDirectReady preserved");
    Assert(typeof(BondTransport).GetMethod("DirectStatus", F) is not null, "BondTransport.DirectStatus preserved");
    Assert(typeof(BondTransport).GetMethod("Observe", F) is not null, "BondTransport.Observe preserved");
    Assert(typeof(BondTransport).GetProperty("LabDirectReady", F) is not null, "BondTransport.LabDirectReady preserved");
    Assert(typeof(BondTransport).GetProperty("LabDirectTx", F) is not null, "BondTransport.LabDirectTx preserved");
    Assert(typeof(BondTransport).GetProperty("LabDirectRx", F) is not null, "BondTransport.LabDirectRx preserved");
    Assert(typeof(BondTransport).GetProperty("LabRelayFallback", F) is not null, "BondTransport.LabRelayFallback preserved");

    Assert(typeof(Peer).GetProperty("Id", F) is not null, "Peer.Id preserved");
    Assert(typeof(Peer).GetProperty("VirtualIp", F) is not null, "Peer.VirtualIp preserved");
    Assert(typeof(Peer).GetProperty("Reconnects", F) is not null, "Peer.Reconnects preserved");
}

Console.WriteLine($"ALL PASSED: {checks}/{checks} ManagedTransport checks");

// ============================================================================
// In-process loopback TCP Mock EasyTier Relay for fault-injection testing
// ============================================================================
sealed class MockEasyTierTcpRelay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly uint _relayId = 900_001;
    private readonly int _oneWayDelayMs;
    private int _corruptOnce;
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<uint, ClientConn> _clients = new();

    private sealed class ClientConn(uint peerId, TcpClient tcp, NetworkStream stream, byte[] selfInfo)
    {
        public readonly uint PeerId = peerId;
        public readonly TcpClient Tcp = tcp;
        public readonly NetworkStream Stream = stream;
        public readonly SemaphoreSlim WriteGate = new(1);
        public byte[] SelfInfo = selfInfo;
    }

    public Uri Uri { get; }

    public MockEasyTierTcpRelay(int oneWayDelayMs = 0, bool corruptFirstPostHandshakeFrame = false)
    {
        _oneWayDelayMs = oneWayDelayMs;
        _corruptOnce = corruptFirstPostHandshakeFrame ? 1 : 0;
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Uri = new Uri($"tcp://127.0.0.1:{port}");
        _acceptLoop = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                tcp.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(tcp));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private static async Task WriteFrameAsync(ClientConn conn, byte[] frame, CancellationToken ct)
    {
        await conn.WriteGate.WaitAsync(ct);
        try { await conn.Stream.WriteAsync(frame, ct); }
        finally { conn.WriteGate.Release(); }
    }

    private static byte[] MakeFrame(uint from, uint to, byte type, byte flags, byte[] body)
    {
        byte[] packet = new byte[20 + body.Length];
        Le(packet, (uint)(16 + body.Length));
        Le(packet.AsSpan(4), from);
        Le(packet.AsSpan(8), to);
        packet[12] = type;
        packet[13] = flags;
        packet[14] = 1;
        Le(packet.AsSpan(16), (uint)body.Length);
        body.CopyTo(packet, 20);
        return packet;
    }

    private async Task HandleClientAsync(TcpClient tcp)
    {
        uint peerId = 0;
        ClientConn? conn = null;
        try
        {
            using (tcp)
            await using (var ns = tcp.GetStream())
            {
                var ct = _cts.Token;
                byte[] prefix = new byte[4];
                await ns.ReadExactlyAsync(prefix, ct);
                uint len = Le(prefix);
                byte[] hs = new byte[len];
                await ns.ReadExactlyAsync(hs, ct);
                if (hs[8] != 2) return;
                var req = new Pb(hs[16..]);
                peerId = (uint)req.Num(2);
                string roomName = req.Str(5);
                byte[] respBody = Join(N(1, 0xd1e1a5e1), N(2, _relayId), N(3, 1), S(5, "mock-shared-relay"), B(6, new byte[32]));
                conn = new ClientConn(peerId, tcp, ns, []);
                _clients[peerId] = conn;
                await WriteFrameAsync(conn, MakeFrame(_relayId, peerId, 2, 0, respBody), ct);

                if (Interlocked.Exchange(ref _corruptOnce, 0) == 1)
                {
                    // Send illegal TCP tunnel frame length -> Peer.Receive throws InvalidDataException!
                    byte[] badLen = new byte[4];
                    Le(badLen, 0xFFFF_FFFF);
                    await conn.WriteGate.WaitAsync(ct);
                    try { await ns.WriteAsync(badLen, ct); }
                    finally { conn.WriteGate.Release(); }
                    return;
                }

                while (!ct.IsCancellationRequested)
                {
                    await ns.ReadExactlyAsync(prefix, ct);
                    uint flen = Le(prefix);
                    byte[] f = new byte[flen];
                    await ns.ReadExactlyAsync(f, ct);
                    uint from = Le(f), to = Le(f.AsSpan(4));
                    byte type = f[8], flags = f[9];
                    uint bodyLen = Le(f.AsSpan(12));
                    if (type == 4 && to == _relayId)
                    {
                        byte[] pong = MakeFrame(from, _relayId, 5, 0, f[16..(int)(16 + bodyLen)]);
                        await WriteFrameAsync(conn, pong, ct);
                    }
                    else if (type == 8 && to == _relayId && (flags & 1) == 0)
                    {
                        var rpc = new Pb(f[16..(int)(16 + bodyLen)]);
                        ulong tx = rpc.Num(3);
                        var wrapper = new Pb(rpc.Bytes(5));
                        var syncReq = new Pb(wrapper.Bytes(2));
                        byte[] selfEntry = new Pb(syncReq.Bytes(4)).Repeated(1).FirstOrDefault() ?? [];
                        if (selfEntry.Length > 0) conn.SelfInfo = selfEntry;

                        // Reply RPC type=9 confirming sync
                        byte[] replyContent = B(1, Join(N(1, 1), N(2, 1)));
                        byte[] rpcReply = Join(N(1, _relayId), N(2, peerId), N(3, tx), B(5, replyContent), N(6, 0), N(7, 1), B(10, Join(N(1, 1), N(2, 1))));
                        await WriteFrameAsync(conn, MakeFrame(_relayId, peerId, 9, 0, rpcReply), ct);

                        // Broadcast all known peers' SelfInfo to this peer via OspfRouteRpc
                        var peersInfos = _clients.Values.Where(c => c.PeerId != peerId && c.SelfInfo.Length > 0).Select(c => B(1, c.SelfInfo)).ToArray();
                        if (peersInfos.Length > 0)
                        {
                            byte[] ospfReq = Join(N(1, _relayId), N(2, 1), N(3, 1), B(4, Join(peersInfos)));
                            byte[] desc = Join(S(1, roomName), S(2, "OspfRouteRpc"), S(3, "OspfRouteRpc"), N(4, 1));
                            byte[] pushRpc = Join(N(1, _relayId), N(2, peerId), N(3, Random64()), B(4, desc), B(5, Join(B(2, ospfReq), N(3, 3000))), N(6, 1), N(7, 1), B(10, Join(N(1, 1), N(2, 1))));
                            await WriteFrameAsync(conn, MakeFrame(_relayId, peerId, 8, 0, pushRpc), ct);
                        }
                    }
                    else if (to != _relayId && _clients.TryGetValue(to, out var target))
                    {
                        byte[] raw = new byte[4 + f.Length];
                        Le(raw, (uint)f.Length);
                        f.CopyTo(raw, 4);
                        if (_oneWayDelayMs > 0 && type == 1)
                        {
                            // Preserve per-link FIFO order with realistic propagation delay without blocking relay reads
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(_oneWayDelayMs, ct);
                                    await WriteFrameAsync(target, raw, ct);
                                }
                                catch { }
                            });
                        }
                        else
                        {
                            await WriteFrameAsync(target, raw, ct);
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (peerId != 0 && conn is not null)
                _clients.TryRemove(new KeyValuePair<uint, ClientConn>(peerId, conn));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        foreach (var c in _clients.Values)
            try { c.Tcp.Close(); } catch { }
        try { await _acceptLoop; } catch { }
        _cts.Dispose();
    }
}
