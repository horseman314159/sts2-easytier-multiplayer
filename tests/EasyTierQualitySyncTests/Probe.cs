using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;

public partial class Probe : Node
{
    private const BindingFlags F = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static string Env(string key) => System.Environment.GetEnvironmentVariable(key)!;
    private static object? Invoke(Type type, object? obj, string name, params object?[] args) => type.GetMethods(F)
        .Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(obj, args);
    private static object? Call(object obj, string name, params object?[] args) => Invoke(obj.GetType(), obj, name, args);
    private static V Field<V>(object obj, string f) => (V)obj.GetType().GetField(f, F)!.GetValue(obj)!;
    private static void Set(object obj, string f, object? value) => obj.GetType().GetField(f, F)!.SetValue(obj, value);
    private static void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException(label);
        GD.Print("PASS ", label);
    }

    private static IEnumerable<Node> Desc(Node node)
    {
        foreach (Node child in node.GetChildren(true))
        {
            yield return child;
            foreach (Node descendant in Desc(child)) yield return descendant;
        }
    }

    private static NetHostGameService StartHost()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        socket.Close();
        var host = new NetHostGameService(default);
        Check(host.StartENetHost(port, 8) is null && host.IsConnected, "stock game host started in isolated local network");
        return host;
    }

    private static ConnectionStats Peer(NetHostGameService host, ulong id, bool ready)
    {
        Field<List<NetClientData>>(host, "_connectedPeers").Add(new() { peerId = id, readyForBroadcasting = ready });
        var stats = new ConnectionStats(id);
        Field<IList>(Field<object>(host, "_qualityTracker"), "_stats").Add(stats);
        return stats;
    }

    private static void Heartbeat(ConnectionStats stats, long time, float rtt, float loss)
    {
        var t = stats.GetType();
        t.GetProperty("LastReceivedTime", F)!.SetValue(stats, (ulong)time);
        t.GetProperty("PingMsec", F)!.SetValue(stats, rtt);
        t.GetProperty("PacketLoss", F)!.SetValue(stats, loss);
    }

    public override async void _Ready()
    {
        Type? session = null;
        NetHostGameService? h1 = null, h2 = null;
        object? transport = null;
        try
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_GAME_PCK"), false), "real game resources loaded");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_MOD_PCK"), false), "mod resources loaded");
            var ctx = AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            ctx.Resolving += (c, n) =>
            {
                var dll = Path.Combine(Env("QUALITY_GAME"), n.Name + ".dll");
                return File.Exists(dll) ? c.LoadFromAssemblyPath(dll) : null;
            };
            var mod = ctx.LoadFromAssemblyPath(Env("QUALITY_MOD"));
            Type T(string n) => mod.GetType("Sts2LanConnect.Scripts." + n, true)!;
            object New(string n, params object?[] a) => a.Length == 0 ? Activator.CreateInstance(T(n), true)!
                : Activator.CreateInstance(T(n), F, null, a, null)!;
            object? Static(string t, string m, params object?[] a) => Invoke(T(t), null, m, a);
            bool fixedVersion = mod.GetType("Sts2LanConnect.Scripts.EasyTierGameQuality") != null;
            session = T("EasyTierSession");
            h1 = StartHost();
            const ulong id = 401;
            const long now = 10_000;
            var a = Peer(h1, id, true);
            var b = Peer(h1, 402, true);
            Heartbeat(a, now, 31, .025f);
            Heartbeat(b, now, 65, .050f);
            Heartbeat(Peer(h1, 403, false), now, 350, .5f);
            var room = Static("EasyTierRoom", "Create")!;
            var transportCtor = T("TransportSession").GetConstructors(F).Single();
            var emptyLinks = Array.CreateInstance(transportCtor.GetParameters()[4].ParameterType.GetElementType()!, 0);
            transport = transportCtor.Invoke([room, true, 0u, (ushort)0, emptyLinks, false, false, false, new Action<string>(_ => { }), true]);
            var endpoint = New("EasyTierHudEndpoint", 14000, "", "s2hud-" + new string('a', 20), "fixture", 0UL, 4, false, true);
            session.GetField("_process", F)!.SetValue(null, transport);
            session.GetField("_hudEndpoint", F)!.SetValue(null, endpoint);
            session.GetField("_hudService", F)!.SetValue(null, h1);
            string token = "s2hud-" + new string('b', 20);
            Static("EasyTierHudRoster", "Observe", endpoint, token, "peer A", "", id, null);
            void Refresh(NetHostGameService service, long at)
            {
                if (fixedVersion) Static("EasyTierGameQuality", "Refresh", endpoint, service, at);
            }

            var list = new VBoxContainer(); AddChild(list);
            var row = new Control { CustomMinimumSize = new Vector2(266, 60) }; list.AddChild(row);
            Refresh(h1, now);
            void Left() => Static("EasyTierRosterQuality", "Refresh", row, id, true);
            string Badge() => Desc(row).OfType<Label>().Single().Text;
            Left();
            var hud = (CanvasLayer)New("EasyTierNetworkHud"); AddChild(hud); hud.SetProcess(false);
            Field<Control>(hud, "_root").Show();
            Set(hud, "_source", endpoint); Set(hud, "_untilState", 100d); Set(hud, "_open", true);
            var peers = Array.CreateInstance(T("EasyTierHudPeer"), 3);
            peers.SetValue(New("EasyTierHudPeer", 1U, "host", 0UL, 0UL, null, "10.126.0.1", true, false, 0U, 0, null, null, null, null, null), 0);
            peers.SetValue(New("EasyTierHudPeer", 2U, token, 0UL, 0UL, token, "10.126.0.2", false, false, 3U, 2, 5d, null, null, null, null), 1);
            peers.SetValue(New("EasyTierHudPeer", 3U, "relay fixture", 0UL, 0UL, null, null, false, true, 1U, 1, 44d, 20UL, null, null, null), 2);
            Set(hud, "_snapshot", New("EasyTierHudSnapshot", peers));
            Call(hud, "SetView", 1);
            Check((bool)Call(Field<object>(hud, "_poll"), "TryTake", true, false)!, "F9 CLI refresh already spent; fixture starts no CLI");
            void Draw() => Call(hud, "Render");
            bool Panel(string s) => Desc(Field<Control>(hud, "_body")).OfType<Label>().Any(x => x.Text.Contains(s));
            string Dock() => Field<Button>(hud, "_toggle").Text;
            Draw();
            Check(Badge().Contains("31.0 ms") && Panel("31.0 ms"), "left roster and F9 share initial peer sample");
            Heartbeat(a, now + 3999, 81, .075f);
            Heartbeat(b, now + 3999, 39, .020f);
            Refresh(h1, now + 3999); Left(); Draw();
            if (!fixedVersion)
            {
                Check(Badge().Contains("31.0 ms") && Panel("81.0 ms"), "BASELINE REPRO: same peer shows 31 ms left and 81 ms in F9");
                GetTree().Quit(0);
                return;
            }

            Check(Badge().Contains("31.0 ms") && Panel("31.0 ms") && !Panel("81.0 ms"),
                "at 3999 ms a forced F9 repaint still uses the exact roster sample");
            Refresh(h1, now + 4000); Left(); hud._Process(0);
            Check(Badge() == "81.0 ms / 7.5%" && Panel("81.0 ms  ·  丢包 7.5%") && Dock().Contains("最高 81.0 ms"),
                "four-second sample repaints left, F9 details and maximum without CLI");
            Check(Panel("44.0 ms") && Panel("直连链路") && Panel("游戏心跳"), "relay metrics are not relabeled as game heartbeats");
            Call(hud, "SetView", 0); Draw();
            Check(Desc(Field<Control>(hud, "_graph")).OfType<Label>().Any(l => l.Text.Contains("81.0 ms") && l.Text.Contains("游戏")),
                "topology player card uses the same heartbeat");
            Call(hud, "SetView", 2); Draw();
            Check(Panel("81.0 ms") && Panel("39.0 ms") && !Panel("350"), "compact shows all ready native peers including a missing CLI peer");
            Call(hud, "SetView", 1); Draw();
            Refresh(h1, now + 8000); Left(); hud._Process(0);
            Check(Badge() == "— ms / —%" && !Panel("81.0 ms") && !Panel("5.0 ms") && Dock().Contains("最高 —"),
                "expired heartbeat is unknown in both surfaces, with no 5 ms EasyTier substitution");
            Set(hud, "_stale", true); Draw();
            Check(Panel("上次直连链路") && Panel("44.0 ms"), "retained transport sample is marked previous");
            h2 = StartHost();
            Heartbeat(Peer(h2, id, true), now + 8001, 127, .001f);
            session.GetField("_hudService", F)!.SetValue(null, h2);
            Refresh(h2, now + 8001); Left(); hud._Process(0);
            Check(Badge() == "127 ms / 0.1%" && Panel("127 ms") && !Panel("81.0 ms"),
                "same EasyTier process with replacement native host refreshes immediately, with matching RTT precision");

            var run = New("EasyTierRunRosterQuality");
            var runText = new Label();
            ((Node)run).AddChild(runText);
            Set(run, "_label", runText);
            var frame = T("EasyTierGameQuality").GetProperty("Current", F)!.GetValue(null)!;
            Call(run, "ApplyQuality", Call(frame, "For", id));
            Check(runText.Text == Badge(), "native in-run HP badge renderer receives the same value");
            ((Node)run).Free();
            Static("EasyTierGameQuality", "Refresh", null, null, now + 8002);
            Left(); hud._Process(0);
            Check(!Desc(row).OfType<PanelContainer>().Single().Visible && !Dock().Contains("127 ms"),
                "session cleared: old lobby quality hidden and old maximum removed");
            GetTree().Quit(0);
        }
        catch (Exception e) { GD.PushError(e.ToString()); GetTree().Quit(1); }
        finally
        {
            foreach (string field in new[] { "_process", "_hudService", "_hudEndpoint" })
                session?.GetField(field, F)?.SetValue(null, null);
            transport?.GetType().GetMethod("Stop", F)?.Invoke(transport, null);
            h1?.Disconnect(NetError.Quit, true);
            h2?.Disconnect(NetError.Quit, true);
        }
    }
}
