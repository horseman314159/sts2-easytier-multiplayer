using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierHudEndpoint(int port, string cliPath, string token, string hostname, ulong steamId, int configuredPeerCount = 0, bool latencyFirst = false, bool recoveryGrace = false)
{
    internal Func<EasyTierHudSnapshot>? ManagedSnapshot { get; init; }
    internal int Port { get; } = port;
    internal string CliPath { get; } = cliPath;
    internal string Token { get; } = token;
    internal string Hostname { get; } = hostname;
    internal ulong SteamId { get; } = steamId;
    internal int ConfiguredPeerCount { get; } = configuredPeerCount;
    internal bool LatencyFirst { get; } = latencyFirst;
    internal bool RecoveryGrace { get; } = recoveryGrace;
}

internal sealed record EasyTierHudPeer(
    uint Id, string Name, ulong SteamId, ulong GameId, string? Token, string? Ip, bool Local, bool Public,
    uint NextHop, int Hops, double? LinkMs, ulong? RxPackets, ulong? TxPackets, ulong? RxBytes, ulong? TxBytes)
{
    internal string? Version { get; init; }
    internal string? Nat { get; init; }
    internal string? Tunnel { get; init; }
    internal double? LinkLoss { get; init; }
    internal string? ManagedDetail { get; init; }
    internal bool ManagedFirstHop { get; init; }
    internal string Received => Traffic(RxPackets, RxBytes);
    internal string Sent => Traffic(TxPackets, TxBytes);
    private static string Traffic(ulong? packets, ulong? bytes) =>
        $"{(packets.HasValue ? packets.Value.ToString("N0", CultureInfo.InvariantCulture) : "—")} 包 / {Size(bytes)}";
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB"];
    private static string Size(ulong? bytes)
    {
        if (!bytes.HasValue) return "—";
        double value = bytes.Value;
        int unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + SizeUnits[unit];
    }
}

internal enum EasyTierHudIssue { None, StartFailed, TimedOut, RpcFailed, OutputInvalid, OutputTooLarge }

internal sealed class EasyTierHudReadException(EasyTierHudIssue overview, EasyTierHudIssue detail)
    : IOException("EasyTier peer snapshot unavailable.")
{
    internal EasyTierHudIssue Overview { get; } = overview;
    internal EasyTierHudIssue Detail { get; } = detail;

    internal string StatusHint
    {
        get
        {
            string Explain(EasyTierHudIssue issue) => issue switch
            {
                EasyTierHudIssue.StartFailed => "读取状态失败",
                EasyTierHudIssue.TimedOut => "本机查询超时",
                EasyTierHudIssue.RpcFailed => "本机查询返回错误",
                EasyTierHudIssue.OutputInvalid => "返回格式异常",
                EasyTierHudIssue.OutputTooLarge => "返回数据超限",
                _ => "原因未分类"
            };
            return Overview == Detail ? Explain(Overview)
                : $"概况：{Explain(Overview)}；详情：{Explain(Detail)}";
        }
    }
}

internal sealed record EasyTierHudSnapshot(IReadOnlyList<EasyTierHudPeer> Peers)
{
    internal EasyTierHudIssue OverviewIssue { get; init; }
    internal EasyTierHudIssue DetailIssue { get; init; }
    internal string Path(EasyTierHudPeer peer)
    {
        if (peer.Local) return "本机";
        if (peer.Hops == 1) return $"本机 → {peer.Name}（直连）";
        if (peer.ManagedFirstHop && peer.NextHop!=0)
            return $"本机 → {Peers.FirstOrDefault(n=>n.Id==peer.NextHop)?.Name??"未知中继"} → … → {peer.Name}（只确认首跳）";
        if (peer.Hops < 1) return "路径未上报";
        string hop = (peer.NextHop == 0 ? null : Peers.FirstOrDefault(n => n.Id == peer.NextHop)?.Name) ?? "未知下一跳";
        return $"本机 → {hop}{(peer.Hops > 2 ? " → …" : "")} → {peer.Name}（{peer.Hops} 跳）";
    }
}

internal static class EasyTierHudReader
{
    private static readonly ConditionalWeakTable<EasyTierHudEndpoint, SnapshotQuery> Queries = new();

    private sealed class SnapshotQuery
    {
        internal Task<EasyTierHudSnapshot>? Job;
    }

    internal static Task<EasyTierHudSnapshot> ReadAsync(EasyTierHudEndpoint endpoint)
    {
        // Runtime has only a managed in-process provider. The legacy parser
        // below is retained for offline compatibility data/tests, never queried.
        if (endpoint.ManagedSnapshot is not { } managed)
            return Task.FromException<EasyTierHudSnapshot>(new EasyTierHudReadException(
                EasyTierHudIssue.RpcFailed, EasyTierHudIssue.RpcFailed));
        var state = Queries.GetValue(endpoint, _ => new SnapshotQuery());
        lock (state)
        {
            if (state.Job is { IsCompleted: false } current)
                return current;
            state.Job = Task.Run(() =>
            {
                try
                {
                    return managed() ?? throw new EasyTierHudReadException(
                        EasyTierHudIssue.OutputInvalid, EasyTierHudIssue.OutputInvalid);
                }
                catch (EasyTierHudReadException) { throw; }
                catch
                {
                    throw new EasyTierHudReadException(EasyTierHudIssue.RpcFailed, EasyTierHudIssue.RpcFailed);
                }
            });
            return state.Job;
        }
    }

    internal static JsonDocument ReadArray(string output)
    {
        // Rust writes UTF-8 JSON to the redirected pipe. Tolerate a BOM, but do not
        // recover arbitrary fragments from malformed output or paste output into logs.
        JsonDocument data = JsonDocument.Parse(output.TrimStart('\uFEFF', ' ', '\t', '\r', '\n'));
        if (data.RootElement.ValueKind == JsonValueKind.Array) return data;
        data.Dispose();
        throw new JsonException("Unexpected EasyTier data shape.");
    }

    internal static EasyTierHudSnapshot Parse(string summaryJson, string detailsJson, EasyTierHudEndpoint? endpoint = null)
    {
        using JsonDocument summary = ReadArray(summaryJson);
        using JsonDocument details = ReadArray(detailsJson);
        return Parse(summary.RootElement, details.RootElement, endpoint);
    }

    private static EasyTierHudSnapshot Parse(JsonElement summary, JsonElement details, EasyTierHudEndpoint? endpoint)
    {
        var peers = new Dictionary<uint, EasyTierHudPeer>();
        foreach (JsonElement row in Rows(summary))
        {
            if (!UInt(Field(row, "id"), out uint id) || id == 0) continue;
            string raw = Text(Field(row, "hostname"));
            string? token = EasyTierHudIdentity.IsToken(raw) ? raw : null;
            string cost = Text(Field(row, "cost"));
            bool local = cost == "Local";
            int hops = local ? 0 : endpoint?.LatencyFirst == true ? -1 : SummaryHops(cost);
            string? ip = Ipv4(Text(Field(row, "ipv4"))) ?? Ipv4(Text(Field(row, "cidr")));
            // The condensed CLI prints zeroes for unavailable values, and relayed
            // "lat_ms" may be a route weight. Only use nonzero direct RTT/loss here;
            // packet counts, byte precision and the next relay require verbose data.
            double? delay = hops == 1 && Positive(Field(row, "lat_ms")) is double ms && ms <= 60_000 ? ms : null;
            string percent = Text(Field(row, "loss_rate"));
            double? loss = delay is not null && percent.EndsWith('%') &&
                double.TryParse(percent.AsSpan(0, percent.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double rate) &&
                rate > 0 && EasyTierHudText.ValidLoss(rate / 100) ? rate / 100 : null;
            peers[id] = new EasyTierHudPeer(id, Friendly(raw, token, id), 0, 0, token, ip, local,
                raw.StartsWith("PublicServer_", StringComparison.Ordinal), hops == 1 ? id : 0, hops,
                delay, null, null, null, null) {
                    Version = Meta(row, "version"), Nat = Meta(row, "nat_type"),
                    Tunnel = hops == 1 ? Meta(row, "tunnel_proto") : null, LinkLoss = loss
                };
        }

        foreach (JsonElement item in Rows(details))
        {
            JsonElement route = Field(item, "route");
            if (!UInt(Field(route, "peer_id"), out uint id) || id == 0) continue;
            string raw = Text(Field(route, "hostname"));
            string? token = EasyTierHudIdentity.IsToken(raw) ? raw : null;
            var overview = peers.GetValueOrDefault(id);
            string? tokenFromSummary = overview?.Token;
            if (raw.Length == 0) token ??= tokenFromSummary;
            bool latencyFirst = endpoint?.LatencyFirst == true;
            JsonElement nextField = Field(route, latencyFirst ? "next_hop_peer_id_latency_first" : "next_hop_peer_id");
            uint next = UInt(nextField, out uint nextId) ? nextId : 0;
            int hops = UInt(Field(route, latencyFirst ? "cost_latency_first" : "cost"), out uint count)
                && count is > 0 and <= int.MaxValue ? (int)count : -1;

            JsonElement vpnAddr = Field(Field(Field(route, "ipv4_addr"), "address"), "addr");
            string? ip = UInt(vpnAddr, out uint packed) && packed != 0
                ? $"{packed >> 24}.{(packed >> 16) & 255}.{(packed >> 8) & 255}.{packed & 255}" : overview?.Ip;
            JsonElement flags = Field(route, "feature_flag");
            bool isPublic = Field(flags, "is_public_server").ValueKind == JsonValueKind.True
                || raw.StartsWith("PublicServer_", StringComparison.Ordinal) || overview?.Public == true;
            ulong? rxP = null, txP = null, rxB = null, txB = null;
            double? delay = null, loss = null;
            string? tunnel = null;
            JsonElement conns = Field(Field(item, "peer"), "conns");
            if (conns.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement conn in conns.EnumerateArray().Take(64))
                {
                    if (Field(conn, "is_closed").ValueKind == JsonValueKind.True) continue;
                    JsonElement stats = Field(conn, "stats");
                    Add(ref rxP, Field(stats, "rx_packets")); Add(ref txP, Field(stats, "tx_packets"));
                    Add(ref rxB, Field(stats, "rx_bytes")); Add(ref txB, Field(stats, "tx_bytes"));
                    JsonElement latency = Field(stats, "latency_us");
                    if (latency.ValueKind == JsonValueKind.Number && latency.TryGetDouble(out double us)
                        && double.IsFinite(us) && us > 0 && (delay is null || us / 1000.0 < delay.Value))
                    {
                        delay = us / 1000.0;
                        loss = null;
                        var rate = Field(conn, "loss_rate");
                        if (rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out double ratio)
                            && EasyTierHudText.ValidLoss(ratio)) loss = ratio;
                        tunnel = Meta(Field(conn, "tunnel"), "tunnel_type");
                    }
                }
            }
            if (overview?.Local == true) continue;
            peers[id] = new EasyTierHudPeer(id, raw.Length == 0 && overview is not null ? overview.Name : Friendly(raw, token, id), 0, 0, token, ip,
                false, isPublic, next, hops, delay, rxP, txP, rxB, txB) {
                    Version = Meta(route, "version") ?? overview?.Version,
                    Nat = overview?.Nat, Tunnel = tunnel, LinkLoss = loss
                };
        }
        if (endpoint is not null && !peers.Values.Any(p => p.Local))
        {
            // Verbose JSON omits the local row. Use only the local identity that
            // the mod already knows; ID 0 is reserved (never assigned to remote rows).
            peers[0] = new EasyTierHudPeer(0, endpoint.Hostname, endpoint.SteamId, 0, endpoint.Token,
                null, true, false, 0, 0, null, null, null, null, null);
        }
        return new EasyTierHudSnapshot(peers.Values.OrderBy(p => p.Local ? 0 : p.Public ? 2 : 1)
            .ThenBy(p => p.Hops).ThenBy(p => p.Id).ToArray());
    }

    private static IEnumerable<JsonElement> Rows(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Take(128) : [];

    private static int SummaryHops(string cost)
    {
        if (cost == "p2p") return 1;
        return cost.StartsWith("relay(", StringComparison.Ordinal) && cost.EndsWith(')') &&
            int.TryParse(cost.AsSpan(6, cost.Length - 7), NumberStyles.None,
                CultureInfo.InvariantCulture, out int n) && n > 1 ? n : -1;
    }

    private static string? Ipv4(string value) =>
        IPAddress.TryParse(value.Split('/')[0], out IPAddress? ip) &&
        ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any) ? ip.ToString() : null;

    private static double? Positive(JsonElement value)
    {
        double number;
        bool ok = value.ValueKind == JsonValueKind.Number ? value.TryGetDouble(out number) :
            double.TryParse(Text(value), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number);
        return ok && double.IsFinite(number) && number > 0 ? number : null;
    }

    private static string Friendly(string name, string? token, uint id)
    {
        if (token is not null) return $"玩家节点 {id}";
        name = EasyTierHudIdentity.Clean(name, 60);
        if (name.StartsWith("PublicServer_", StringComparison.Ordinal)) name = name["PublicServer_".Length..];
        return name.Length != 0 ? name : $"节点 {id}";
    }

    private static string? Meta(JsonElement row, string key)
    {
        string v = EasyTierHudIdentity.Clean(Text(Field(row, key)), 34);
        return v is "" or "-" or "Unknown" or "unknown" ? null : v;
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out JsonElement result) ? result : default;
    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static bool UInt(JsonElement v, out uint n)
    {
        n = 0;
        return v.ValueKind == JsonValueKind.Number ? v.TryGetUInt32(out n)
            : v.ValueKind == JsonValueKind.String && uint.TryParse(v.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out n);
    }
    private static void Add(ref ulong? total, JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetUInt64(out ulong value)) return;
        ulong old = total ?? 0;
        total = ulong.MaxValue - old < value ? ulong.MaxValue : old + value;
    }
}
