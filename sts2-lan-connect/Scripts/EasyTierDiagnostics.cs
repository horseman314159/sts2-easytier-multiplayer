using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;

namespace Sts2LanConnect.Scripts;

// Only classified events and numeric counters reach disk. Never store raw child output,
// Godot messages, room credentials, endpoints, peer identifiers or packet contents.
internal static class EasyTierDiagnostics
{
    internal const string FileName = "sts2-lan-connect-debug.log";
    private static readonly Channel<LogEntry> LogQueue = Channel.CreateBounded<LogEntry>(
        new BoundedChannelOptions(512) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private static readonly Lazy<Task> LogWorker = new(() => Task.Run(WriteLogAsync));
    private sealed record LogEntry(string Path, string Line, TaskCompletionSource? Flush = null);
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private const long FileLimit = 256 * 1024;
    private static string? _path;
    private static int _run;
    private static int _opened;
    private static Attempt? _active;

    internal static void Initialize(string path) => _path = path;

    internal sealed class Attempt(bool host)
    {
        internal int Number { get; } = Interlocked.Increment(ref _run);
        internal bool Host { get; } = host;
        internal Stopwatch Age { get; } = Stopwatch.StartNew();
        internal ConcurrentDictionary<string, int> Counts { get; } = new();
        internal EasyTierHudEndpoint? Endpoint;
        internal int SnapshotRunning;
        internal int SnapshotCount;
        internal long LastSnapshot = -3000;
        internal readonly QualityWindow Quality = new();
        internal long LastQualityRouteSnapshot = -30_000;
        internal int LastRelayCount = -1;
        internal int LastHostHops = -1;
        internal int CombatRound = -1;
        internal LastQualitySample? RecentQuality;
        // Accessed only by the serialized snapshot worker; never log keys/next-hop IDs.
        internal readonly Dictionary<uint, (uint Next, int Hops, string Link)> ObservedRoutes = new();
    }

    internal sealed record LastQualitySample(long At, int Players, int Rtt, int LossBp);

    internal static bool HasConnectedRelay(Attempt? attempt) =>
        attempt is not null && Volatile.Read(ref attempt.LastRelayCount) > 0;

    internal static void Disconnected(Attempt? attempt, string reason, bool selfInitiated)
    {
        if (attempt is null) return;
        var last = Volatile.Read(ref attempt.RecentQuality);
        Note(attempt, $"game.service.disconnected reason={reason} self={selfInitiated} combat_round={Volatile.Read(ref attempt.CombatRound)}"
            + $" last_relays={Volatile.Read(ref attempt.LastRelayCount)} last_host_hops={Volatile.Read(ref attempt.LastHostHops)}"
            + $" sample_age_ms={(last is null ? -1 : attempt.Age.ElapsedMilliseconds - last.At)}"
            + $" sampled_players={last?.Players ?? -1} sampled_max_rtt_ms={last?.Rtt ?? -1} sampled_max_loss_bp={last?.LossBp ?? -1}");
    }

    internal static void CombatPhase(string label, int round)
    {
        if (Volatile.Read(ref _active) is not { } attempt) return;
        // A boundary provides context for later action cancellation/disconnect without including models, IDs or game text.
        if (Interlocked.Exchange(ref attempt.CombatRound, round) != round)
            Note(attempt, $"game.combat.{label} round={round}");
    }

    internal static int CombatCancellationIndex(string message)
    {
        if (!message.StartsWith("GameAction PlayCardAction ", StringComparison.Ordinal)
            || !message.Contains(" finished execution, but was in state Canceled!", StringComparison.Ordinal))
            return -1;
        const string marker = " index: ";
        int at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return -1;
        var rest = message.AsSpan(at + marker.Length);
        int len = rest.IndexOf(' ');
        return len is > 0 and <= 9 && int.TryParse(rest[..len], out int n) && n >= 0 ? n : -1;
    }

    internal static void NativeCombatAction(string message, int frame)
    {
        if (Volatile.Read(ref _active) is not { } attempt) return;
        int sequence = CombatCancellationIndex(message);
        if (sequence >= 0)
            Note(attempt, $"game.combat.action_cancelled type=play_card sequence={sequence} frame={frame} round={Volatile.Read(ref attempt.CombatRound)}");
    }

    internal static Attempt Begin(bool host)
    {
        var attempt = new Attempt(host);
        Note(attempt, "easy.start");
        return attempt;
    }

    internal static void Attach(Attempt a, EasyTierHudEndpoint endpoint)
    {
        a.Endpoint = endpoint;
        Volatile.Write(ref _active, a);
        Note(a, $"easy.config peer_count={endpoint.ConfiguredPeerCount}");
    }

    internal static void End(Attempt a, int exitCode)
    {
        Interlocked.CompareExchange(ref _active, null, a);
        Note(a, $"easy.stop exit={exitCode}");
    }

    internal static void Native(string context, string message)
    {
        string? stage = ClassifyNative(context, message);
        if (stage is null) return;
        Attempt? attempt = Volatile.Read(ref _active);
        Note(attempt, stage);
        if (attempt != null && stage is "game.enet.host_request_received" or
            "game.enet.guest_request_sent" or "game.version.received" or "game.join.failed" or
            "game.enet.host_disconnected")
            Snapshot(attempt);
    }

    internal static void FrameGap(int ms, bool network, bool chat)
    {
        if (Volatile.Read(ref _active) is { } attempt)
            Note(attempt, $"ui.frame_gap ms={ms} network={network} chat={chat}");
    }

    internal static void Boundary(string stage)
    {
        var attempt = Volatile.Read(ref _active);
        Note(attempt, stage);
        if (attempt != null) Snapshot(attempt);
    }

    internal static string? ClassifyNative(string context, string message)
    {
        if (context is not ("ENetClient" or "ENetHost" or "HandshakeManager" or "JoinFlow")) return null;
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);
        return context switch
        {
            "ENetClient" when Has("Sending handshake with net ID") => "game.enet.guest_request_sent",
            "ENetClient" when Has("Timed out waiting for handshake ack") => "game.enet.guest_ack_timeout",
            "ENetClient" when Has("Received non-success code during handshake") || Has("did not match ours") => "game.enet.guest_ack_rejected",
            "ENetClient" when Has("Received disconnection packet") => "game.enet.guest_disconnected",
            "ENetHost" when Has("Received handshake packet") => "game.enet.host_request_received",
            "ENetHost" when Has("Acknowledging handshake") => "game.enet.host_ack_attempt",
            "ENetHost" when Has("Timed out waiting for handshake") => "game.enet.host_request_timeout",
            "ENetHost" when Has("Disconnecting client") => Has("HandshakeTimeout") ? "game.enet.host_handshake_timeout" : "game.enet.host_disconnect_requested",
            "ENetHost" when Has("disconnected, reason") => "game.enet.host_disconnected",
            "HandshakeManager" when Has("Got handshake from sender") => "game.version.received",
            "HandshakeManager" when Has("did not send a readable handshake") => "game.version.unreadable",
            "HandshakeManager" when Has("Mismatch in gameplay-relevant mods") => "game.version.mod_mismatch",
            "HandshakeManager" when Has("Version mismatch") => "game.version.game_mismatch",
            "JoinFlow" when Has("Beginning join") => "game.join.begin",
            "JoinFlow" when Has("CancelledJoin") => "game.join.cancelled",
            "JoinFlow" when Has("Failed to connect to the host") || Has("disconnected from host while joining") => "game.join.failed",
            _ => null
        };
    }

    internal static string? ClassifyCore(string line)
    {
        bool Has(string value) => line.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("get_redirected_url: https://")) return "core.https.discovery";
        if (Has("get txt record")) return "core.txt.answer";
        if (Has("srv_lookup response")) return "core.srv.answer";
        if (Has("resolve txt record failed") || Has("txt_lookup failed") || Has("no valid url found"))
            return "core.txt.failed";
        if (Has("no srv record found") || Has("failed to choose a srv record"))
            return "core.srv.no_candidate";
        if (Has("address already in use") || Has("os error 10048")) return "core.bind.in_use";
        if (Has("permission denied") || Has("os error 10013")) return "core.permission_denied";
        if (Has("connection refused")) return "core.connect.refused";
        if (Has("timed out") || Has("timeout")) return "core.timeout";
        if (Has("network is unreachable") || Has("no route to host")) return "core.route.unreachable";
        if (Has("connect error") || Has("connect failed") || Has("failed to connect")) return "core.connect.failed";
        if (Has("new peer conn") || Has("tunnel connected") || Has("connect success")) return "core.peer.connected";
        if (Has(" WARN ") || Has(" ERROR ") || Has("panicked at")) return "core.warning_or_error";
        return null;
    }

    internal static void CoreLine(Attempt a, string? line)
    {
        if (_path is null || line is null) return;
        try
        {
            if (ClassifyCore(line) is not { } stage) return;
            int count = a.Counts.AddOrUpdate(stage, 1, (_, n) => n + 1);
            if (count <= 3 || count is 10 or 30 or 100)
                Note(a, $"{stage} count={count}");
        }
        catch { /* A diagnostic must never stop output draining or the game. */ }
    }

    // Invoked on the game thread from the HUD's existing heartbeat view, even while
    // collapsed. We do not send a probe or collect peer addresses or IDs.
    internal static void ObserveGameQuality(EasyTierHudEndpoint endpoint, int players, double? rtt, double? loss)
    {
        if (_path is null || Volatile.Read(ref _active) is not { } a || !ReferenceEquals(a.Endpoint, endpoint))
            return;
        var now = a.Age.ElapsedMilliseconds;
        if (players > 0)
        {
            int recentRtt = rtt is double ms && double.IsFinite(ms) && ms > 0 && ms <= 60000
                ? (int)Math.Round(ms) : -1;
            int recentLoss = loss is double fraction && double.IsFinite(fraction) && fraction >= 0 && fraction <= 1
                ? (int)Math.Round(fraction * 10000) : -1;
            if (recentRtt >= 0 || recentLoss >= 0)
                Volatile.Write(ref a.RecentQuality, new LastQualitySample(now, players, recentRtt, recentLoss));
        }
        if (a.Quality.Add(now, players, rtt, loss) is not { } row) return;
        Note(a, $"game.quality players={row.Players} observations={row.Observations} min_rtt_ms={row.MinRtt} max_rtt_ms={row.MaxRtt} max_loss_bp={row.MaxLossBp}");
        if (row.MaxRtt >= 250 && now - a.LastQualityRouteSnapshot >= 30_000)
        {
            a.LastQualityRouteSnapshot = now;
            Snapshot(a);
        }
    }

    internal readonly record struct QualityRecord(int Players, int Observations, int MinRtt, int MaxRtt, int MaxLossBp);

    internal sealed class QualityWindow
    {
        private long _start = -1;
        private int _observations, _min = -1, _max = -1, _loss = -1;

        internal QualityRecord? Add(long now, int players, double? rtt, double? loss)
        {
            if (players <= 0) { Reset(); return null; }
            if (_start < 0) _start = now;
            bool valid = false;
            if (rtt is double ms && double.IsFinite(ms) && ms > 0 && ms <= 60000)
            {
                int sample = (int)Math.Round(ms);
                _min = _min < 0 ? sample : Math.Min(_min, sample);
                _max = Math.Max(_max, sample);
                valid = true;
            }
            if (loss is double fraction && double.IsFinite(fraction) && fraction >= 0 && fraction <= 1)
            {
                _loss = Math.Max(_loss, (int)Math.Round(fraction * 10000));
                valid = true;
            }
            if (valid) _observations++;
            if (now - _start < 10_000) return null;

            QualityRecord? row = _observations > 0 ? new(players, _observations, _min, _max, _loss) : null;
            Reset();
            return row;
        }

        private void Reset()
        {
            _start = -1;
            _observations = 0;
            _min = _max = _loss = -1;
        }
    }

    internal static void RecoveryEvent(EasyTierHudEndpoint endpoint, string safeEvent)
    {
        if (Volatile.Read(ref _active) is { } attempt && ReferenceEquals(attempt.Endpoint, endpoint))
            Note(attempt, "game.recovery." + safeEvent);
    }

    internal static bool RecoverySnapshot(EasyTierHudEndpoint endpoint) =>
        Volatile.Read(ref _active) is { } attempt && ReferenceEquals(attempt.Endpoint, endpoint)
        && QueueSnapshot(attempt, duringRecovery: true);

    // The lobby becomes available as soon as local RPC is up. Early snapshots
    // often show zero relays even when the core joins them just after that.
    internal static void ObserveHostBootstrap(Attempt? a)
    {
        if (_path is null || a is null) return;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(5000).ConfigureAwait(false);
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                Snapshot(a);
            }
        });
    }

    internal static void Snapshot(Attempt a) => QueueSnapshot(a, duringRecovery: false);

    private static bool QueueSnapshot(Attempt a, bool duringRecovery)
    {
        if (_path is null || a.Endpoint is not { } endpoint ||
            (!duringRecovery && Volatile.Read(ref a.SnapshotCount) >= 24) ||
            a.Age.ElapsedMilliseconds - Interlocked.Read(ref a.LastSnapshot) < 1500 ||
            Interlocked.CompareExchange(ref a.SnapshotRunning, 1, 0) != 0) return false;
        Interlocked.Exchange(ref a.LastSnapshot, a.Age.ElapsedMilliseconds);
        if (!duringRecovery) Interlocked.Increment(ref a.SnapshotCount);
        _ = Task.Run(async () =>
        {
            try
            {
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                var snapshot = await EasyTierHudReader.ReadAsync(endpoint).ConfigureAwait(false);
                var links = snapshot.Peers.Where(p => !p.Local && p.Hops == 1).ToArray();
                var target = snapshot.Peers.FirstOrDefault(p => !p.Local && p.Ip == EasyTierRoom.HostIp);
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                foreach (var p in snapshot.Peers.Where(p => !p.Local && !p.Public && (p.Hops > 0 || p.ManagedFirstHop) &&
                    (p.Ip == EasyTierRoom.HostIp || p.Token is not null)))
                {
                    var via = p.Hops == 1 ? p : links.FirstOrDefault(hop => hop.Id == p.NextHop);
                    var route = (Next: p.Hops == 1 ? p.Id : p.NextHop, Hops: p.Hops, Link: Protocol(via?.Tunnel));
                    if (route.Next == 0) continue; // Partial CLI result: don't infer a change.
                    if (a.ObservedRoutes.TryGetValue(p.Id, out var previous) &&
                        (previous.Next != route.Next || previous.Hops != route.Hops ||
                         (previous.Link != "unknown" && route.Link != "unknown" && route.Link != previous.Link)))
                        Note(a, $"easy.route_change_observed target={(p.Ip == EasyTierRoom.HostIp ? "host" : "member")} hops_before={previous.Hops} hops_after={route.Hops} link_before={previous.Link} link_after={route.Link}");
                    if (a.ObservedRoutes.Count < 96 || a.ObservedRoutes.ContainsKey(p.Id))
                        a.ObservedRoutes[p.Id] = route;
                }
                int publicCount = links.Count(p => p.Public);
                Volatile.Write(ref a.LastRelayCount, publicCount);
                Volatile.Write(ref a.LastHostHops, target?.Hops ?? -1);
                string kinds = string.Join(",", links.Select(p => Protocol(p.Tunnel)).Distinct().Order());
                int directPlayers = snapshot.Peers.Count(p => !p.Local && !p.Public && p.Token is not null && p.Hops == 1);
                int relayedPlayers = snapshot.Peers.Count(p => !p.Local && !p.Public && p.Token is not null && (p.Hops > 1 || p.ManagedFirstHop));
                ulong rx = links.Aggregate(0UL, (sum, p) => sum + (p.RxPackets ?? 0));
                ulong tx = links.Aggregate(0UL, (sum, p) => sum + (p.TxPackets ?? 0));
                int rtt = target?.LinkMs is double ms && ms >= 0 && ms <= 60000 ? (int)Math.Round(ms) : -1;
                Note(a, $"easy.snapshot peers={snapshot.Peers.Count} relays={snapshot.Peers.Count(p => p.Public)} direct_links={links.Length} links={kinds} direct_players={directPlayers} relayed_players={relayedPlayers} host_hops={target?.Hops ?? -1} host_link_rtt_ms={rtt} link_rx_packets={rx} link_tx_packets={tx} overview={snapshot.OverviewIssue} detail={snapshot.DetailIssue}");
            }
            catch (EasyTierHudReadException e)
            {
                if (ReferenceEquals(Volatile.Read(ref _active), a))
                    Note(a, $"easy.snapshot.unavailable overview={e.Overview} detail={e.Detail}");
            }
            catch
            {
                if (ReferenceEquals(Volatile.Read(ref _active), a)) Note(a, "easy.snapshot.unavailable");
            }
            finally { Interlocked.Exchange(ref a.SnapshotRunning, 0); }
        });
        return true;
    }

    internal static string Protocol(string? raw)
    {
        if (raw is null || raw.Length > 32) return "unknown";
        if (raw == "P2P UDP") return "p2p_udp";
        if (raw == "P2P UDP/IPv6") return "p2p_udp_ipv6";
        string[] parts = raw.Split('-');
        return parts.All(p => p is "tcp" or "udp" or "ws" or "wss" or "quic" or "wg" or "faketcp" or "txt" or "srv" or "https" or "ring")
            ? raw : "other";
    }

    // Called only with fixed event names, primitive numeric/boolean data, or enum names.
    internal static void Note(Attempt? a, string stage)
    {
        string? file = _path;
        if (file is null) return;
        var where = a is null ? "attempt=- role=game" : $"attempt={a.Number} role={(a.Host ? "host" : "guest")} age_ms={a.Age.ElapsedMilliseconds}";
        _ = LogWorker.Value;
        LogQueue.Writer.TryWrite(new(file, $"{DateTime.UtcNow:O} t_ms={Clock.ElapsedMilliseconds} {where} {stage}"));
    }

    internal static async Task FlushAsync()
    {
        if (_path is not { } path) return;
        _ = LogWorker.Value;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogQueue.Writer.TryWrite(new(path, "", done));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }

    private static void SafeDispose(ref StreamWriter? writer, ref string? openPath)
    {
        StreamWriter? current = writer;
        writer = null;
        openPath = null;
        if (current is null) return;
        try { current.Dispose(); }
        catch { /* Best-effort cleanup: never let a failed flush/close terminate the log worker. */ }
    }

    private static async Task WriteLogAsync()
    {
        var reader = LogQueue.Reader;
        var batch = new List<LogEntry>(32);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (reader.TryRead(out var item))
            {
                batch.Add(item);
                if (batch.Count >= 64) break;
            }

            StreamWriter? writer = null;
            string? openPath = null;
            long writtenBytes = 0;
            try
            {
                foreach (var entry in batch)
                {
                    if (entry.Flush is { } flush)
                    {
                        try { writer?.Flush(); }
                        catch { SafeDispose(ref writer, ref openPath); }
                        finally { flush.TrySetResult(); }
                        continue;
                    }
                    try
                    {
                        string file = entry.Path;
                        bool rotate = writer is not null && string.Equals(openPath, file, StringComparison.Ordinal) && writtenBytes >= FileLimit;
                        if (writer is null || !string.Equals(openPath, file, StringComparison.Ordinal) || rotate)
                        {
                            SafeDispose(ref writer, ref openPath);
                            if (Path.GetDirectoryName(file) is { Length: > 0 } dir)
                                Directory.CreateDirectory(dir);
                            var info = new FileInfo(file);
                            if (info.Exists && info.Length >= FileLimit)
                            {
                                File.Move(file, file + ".1", overwrite: true);
                                writtenBytes = 0;
                            }
                            else
                            {
                                writtenBytes = info.Exists ? info.Length : 0;
                            }
                            writer = File.AppendText(file);
                            openPath = file;
                        }
                        if (Interlocked.Exchange(ref _opened, 1) == 0)
                        {
                            string header = $"{DateTime.UtcNow:O} version={typeof(EasyTierDiagnostics).Assembly.GetName().Version?.ToString(3) ?? "unknown"} diagnostic.begin os={(OperatingSystem.IsWindows() ? "windows" : "linux")} session={Guid.NewGuid():N}";
                            writer.WriteLine(header);
                            writtenBytes += header.Length + 2;
                        }
                        writer.WriteLine(entry.Line);
                        writtenBytes += entry.Line.Length + 2;
                    }
                    catch
                    {
                        /* Diagnostics are best effort. Never block or interrupt native networking. */
                        SafeDispose(ref writer, ref openPath);
                    }
                }
            }
            catch
            {
                /* Never allow any unexpected exception to terminate the background writer loop. */
            }
            finally
            {
                SafeDispose(ref writer, ref openPath);
            }
        }
    }

}
