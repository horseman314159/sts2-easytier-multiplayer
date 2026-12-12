using Godot;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using System.Reflection;
using System.Runtime.Loader;

public partial class Probe : Node, IStartRunLobbyListener, ILoadRunLobbyListener
{
    const BindingFlags F = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    ulong GuestId=>ulong.MaxValue-11-(ulong)GuestIndex;
    int GuestIndex=>int.TryParse(Env("FIX_INDEX"),out var i)?i:0;
    NetHostGameService? _host;
    NetClientGameService? _client;
    bool _joining;
    Type _session=null!;
    string _sync=null!;
    object _room=null!;
    static string Env(string k)=>System.Environment.GetEnvironmentVariable(k)!;
    private static void Check(bool ok,string what)
    { if(!ok)throw new InvalidOperationException(what); GD.Print("PASS ",what); }
    object? Static(string m, params object?[] args)=>_session.GetMethods(F).Single(x=>x.Name==m&&x.GetParameters().Length==args.Length).Invoke(null,args);
    object? Get(object x,string name)=>x.GetType().GetProperty(name,F)!.GetValue(x);
    void Signal(string n)=>File.WriteAllText(Path.Combine(_sync,n),"ok");
    bool Seen(string n)=>File.Exists(Path.Combine(_sync,n));
    async Task Wait(Func<bool> ok,string name,int ms=12000)
    {
        long end=System.Environment.TickCount64+ms;
        while(!ok()) {
            if(System.Environment.TickCount64>=end)throw new TimeoutException(name);
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        }
    }
    async Task<object> Lease(bool host,bool quick=false)
    {
        var task=(Task)Static("StartAsync",_room,host,quick,null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    NetHostGameService Start(object lease)
    {
        var h=new NetHostGameService(PeerVersionInfo.LocalDefault());
        var error=h.StartENetHost(33771,6);
        Check(error is null && h.IsConnected,"native game ENet host bound");
        Static("AttachGameService",lease,h);
        _host=h; return h;
    }
    SerializableRun Checkpoint()=>new()
    {
        StartTime=117, SerializableRng=new(){Seed="ABC123",Rngs=[]},
        SerializableOdds=new(), SerializableSharedRelicGrabBag=new(){RelicIdLists=[]},
        ExtraFields=new(), EventsSeen=[], PlatformType=PlatformType.None,
        Players=new ulong[]{1,GuestId}.Select(peer=>new SerializablePlayer{
            NetId=peer,CharacterId=ModelDb.GetId<Ironclad>(),CurrentHp=21,MaxHp=40,
            Rng=new(){Rngs=[]},Odds=new(),RelicGrabBag=new(){RelicIdLists=[]},
            ExtraFields=new(),UnlockState=new SerializableUnlockState{UnlockedEpochs=[],EncountersSeen=[]}
        }).ToList()
    };
    Type Chat => _session.Assembly.GetType("Sts2LanConnect.Scripts.LanChatSync",true)!;
    void BindChat(INetGameService service) => Chat.GetMethod("ObserveService",F)!.Invoke(null,[service]);
    bool HasChat(string text,ulong id) =>
        ((System.Collections.IEnumerable)Chat.GetMethod("GetEntriesSnapshot",F)!.Invoke(null,null)!)
          .Cast<object>().Any(x=>(string)Get(x,"Text")! == text && (ulong)Get(x,"SenderNetId")! == id);
    void SendChat(string text) => Check((bool)Chat.GetMethod("TrySendLocalMessage",F)!
        .Invoke(null,new object?[]{text,null})!,"native reliable chat accepted locally");
    object CurrentTransport()=>_session.GetField("_process",F)!.GetValue(null)!;
    async Task CheckRecovered(INetGameService service,string sent,string expected,ulong sender)
    {
        var original=CurrentTransport(); var peer=Get(original,"Peer")!;
        uint id=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        BindChat(service);
        await Wait(()=>Seen("link-restored"),"fault injection service restored",20000);
        await Wait(()=>(long)Get(peer,"Reconnects")!>0,"original endpoint reconnected",16000);
        Check(service.IsConnected&&ReferenceEquals(CurrentTransport(),original)&&
              (uint)Get(peer,"Id")! ==id && (uint)Get(peer,"VirtualIp")! ==ip,
              "retained native ENet service, peer identifier and IPv4 through link outage");
        // Submit once after both managed handshakes; native ENet owns any retransmission.
        Signal(sent+"-ready");
        await Wait(()=>Seen(expected+"-ready"),"both relay links reopened");
        SendChat(sent);
        await Wait(()=>HasChat(expected,sender),"reliable game payload from opposite peer after reconnect",12000);
        Check(service.IsConnected,"native service still connected after bidirectional reliable delivery");
        Signal(sent+"-delivered");
        await Wait(()=>Seen(expected+"-delivered"),"other direction also delivered");
    }

    async Task CheckManagedDirect(INetGameService service,bool isHost,ulong other)
    {
        string role=isHost?"host":"guest", opposite=isHost?"guest":"host";
        object hud=Static("GetHudEndpoint")!;
        var token=(string)Get(hud,"Token")!;
        File.WriteAllText(Path.Combine(_sync,"auto-token-"+role),token);
        await Wait(()=>Seen("auto-token-"+opposite),"other token");
        var remoteToken=File.ReadAllText(Path.Combine(_sync,"auto-token-"+opposite));
        var roster=_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierHudRoster",true)!;
        Check((bool)roster.GetMethod("Observe",F)!.Invoke(null,[hud,remoteToken,"fixture peer","",other,null])!,"current room token bound to admitted peer");
        var transport=CurrentTransport();var bond=Get(transport,"Bond")!;
        uint remote=isHost?0x0a000040u:0x0a000001u;
        bool Ready() => (bool)bond.GetType().GetMethod("IsDirectReady",F)!.Invoke(bond,[remote])!;
        BindChat(service);
        if(Env("FIX_MAPPING")=="offline" || Env("FIX_CONSENT")=="guest")
        {
            await Task.Delay(3500);
            Check(!Ready(),"direct not activated when discovery or bilateral preference unavailable");
            Signal("auto-relay-ready-"+role);
            await Wait(()=>Seen("auto-relay-ready-"+opposite),"other relay ready");
            SendChat("auto-relay-"+role);
            await Wait(()=>HasChat("auto-relay-"+opposite,other),"relay path preserved");
            return;
        }
        await Wait(Ready,"default integrated direct path",15000);
        Check(true,"default integrated direct path is ready");
        Signal("auto-pair-up-"+role);
        await Wait(()=>Seen("auto-pair-up-"+opposite),"other direct ready");
        SendChat("auto-direct-"+role);
        await Wait(()=>HasChat("auto-direct-"+opposite,other),"live game chat over direct");
        var stats=(string?)bond.GetType().GetMethod("DirectStatus",F)!.Invoke(bond,[remote]);
        Check(stats is not null && !stats.Contains("收 0 包") && !stats.Contains("发 0 包"),
            "live game chat and nonzero direct counters with no explicit setting");

        var snapshot=((Delegate)Get(hud,"ManagedSnapshot")!).DynamicInvoke()!;
        var peers=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
        bool ipv6=Env("FIX_MAPPING")=="ipv6";
        var label=ipv6?"P2P UDP/IPv6":"P2P UDP";
        var direct=peers.Single(x=>(string?)Get(x,"Tunnel")==label);
        Check(((string?)Get(direct,"ManagedDetail"))?.Contains("通告 ")==true,"F9 reports observed relay route announcement time");
        string expectedHint=Env("FIX_MAPPING") switch
        {
            "alternate"=>"映射随目的地变化",
            "stun-failover"=>"仅一个地址发现点有结果",
            "ipv6"=>"IPv6 可探测",
            _=>"两个发现点的映射一致"
        };
        Check((int)Get(direct,"Hops")! ==1 && Get(direct,"LinkMs") is double && ((string)Get(direct,"Nat")!).Contains(expectedHint),
            "F9 shows confirmed P2P hop, measured RTT and conservative mapping status");
        if(Env("FIX_ONE_NODE")=="1")
            Check((bool)Get(_room,"BondSingle")!,"single node new room code decoded on both peers");
        Signal("auto-"+role+"-ready");
        await Wait(()=>Seen("auto-cut"),"fixture turned direct path off");
        await Wait(()=>!Ready(),"direct downgraded to relay",4500);
        SendChat("auto-fallback-"+role);
        await Wait(()=>HasChat("auto-fallback-"+opposite,other),"live chat continued after fallback");
        Check(ReferenceEquals(CurrentTransport(),transport),"relay fallback retained active game transport");
        snapshot=((Delegate)Get(hud,"ManagedSnapshot")!).DynamicInvoke()!;
        peers=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
        Check(!peers.Any(x=>(string?)Get(x,"Tunnel")==label) &&
            peers.Any(x=>(bool)Get(x,"ManagedFirstHop")! && (uint)Get(x,"NextHop")! !=0),
            "F9 switches to verified first relay hop without inventing public tail");
    }

    async Task CheckDirect(INetGameService service,bool isHost,ulong other)
    {
        string own=isHost?"host":"guest", them=isHost?"guest":"host";
        var transport=CurrentTransport();
        var bond=Get(transport,"Bond")!;
        var peer=Get(transport,"Peer")!;
        uint id=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        uint remote=isHost?0x0a000040U:0x0a000001U;
        int local=int.Parse(Env(isHost?"FIX_DIRECT_HOST":"FIX_DIRECT_GUEST"));
        int offered=int.Parse(Env(isHost?"FIX_DIRECT_GUEST_FACE":"FIX_DIRECT_HOST_FACE"));
        int stunPort=int.Parse(Env("FIX_STUN_PORT"));
        string consent=Env("FIX_CONSENT")??"both";
        bool enable=consent=="both" || consent==own;
        var type=_session.Assembly.GetType("ManagedProof.DirectRendezvousLab",true)!;
        using var negotiation=(IDisposable)Activator.CreateInstance(type,F,null,
            [service,bond,other,remote,local,stunPort,enable],null)!;
        void Tick()=>type.GetMethod("Tick",F)!.Invoke(negotiation,null);
        bool Ready()=>(bool)Get(bond,"LabDirectReady")!;
        long Tx()=>(long)Get(bond,"LabDirectTx")!;
        long Rx()=>(long)Get(bond,"LabDirectRx")!;
        long Fallback()=>(long)Get(bond,"LabRelayFallback")!;
        void Same(string label)=>Check(service.IsConnected&&ReferenceEquals(CurrentTransport(),transport)
           && (uint)Get(Get(transport,"Peer")!,"Id")! ==id && (uint)Get(Get(transport,"Peer")!,"VirtualIp")! ==ip,label);
        if (isHost && enable)
        {
            var frameType=_session.Assembly.GetType("ManagedProof.DirectControlLab",true)!;
            var frame=Activator.CreateInstance(frameType,F,null,[],null)!;
            frameType.GetField("Kind",F)!.SetValue(frame,(byte)1);
            frameType.GetField("Guest",F)!.SetValue(frame,System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            type.GetMethod("Handle",F)!.Invoke(negotiation,[frame,other-100UL]);
            Check((int)Get(negotiation,"Sent")! ==0 && (int)Get(negotiation,"Rejected")! ==1,
                "a different sender cannot solicit consent or a candidate");
        }
        BindChat(service);
        Signal(own+"-rendezvous-handler");
        await Wait(()=>Seen(them+"-rendezvous-handler"),"both handlers armed");
        type.GetMethod("Begin",F)!.Invoke(negotiation,null);
        if(consent!="both")
        {
            await Task.Delay(1400);
            Check(!(bool)Get(negotiation,"Negotiated")! && (int)Get(negotiation,"CandidatesSent")! ==0
                && !Ready() && Tx()==0 && Rx()==0,"one-sided opt-in sends no candidate and opens no direct route");
            SendChat(own+"-relay-only");
            await Wait(()=>HasChat(them+"-relay-only",other),"relay chat without direct opt-in");
            Check(true,"relay continues when either party declines direct");
            Signal(own+"-decline-confirmed");
            await Wait(()=>Seen(them+"-decline-confirmed"),"both confirmed relay-only");
            return;
        }
        if(Env("FIX_MAPPING")=="offline")
        {
            if(!isHost)
                await Wait(()=>{Tick();return (bool)Get(negotiation,"MappingFailed")!;},"bounded discovery timeout",6000);
            else await Wait(()=>Seen("guest-mapping-failed"),"guest discovery times out");
            Check((int)Get(negotiation,"CandidatesSent")! ==0 && !Ready(),"mapping timeout advertises nothing and keeps relay");
            Signal(own+"-mapping-failed");
            await Wait(()=>Seen(them+"-mapping-failed"),"both failed safely");
            SendChat(own+"-relay-after-timeout");
            await Wait(()=>HasChat(them+"-relay-after-timeout",other),"relay game chat after discovery timeout");
            Signal(own+"-mapping-timeout-chat");
            await Wait(()=>Seen(them+"-mapping-timeout-chat"),"both received relay payload");
            return;
        }
        await Wait(()=>{Tick();return (bool)Get(negotiation,"Negotiated")!;},"room-scoped bilateral key confirmation");
        Check((int)Get(negotiation,"CandidatesSent")! ==1,"only a confirmed live peer receives one loopback candidate");
        if(Env("FIX_MAPPING")=="mismatch")
        {
            await Task.Delay(1500);
            Check(!Ready() && Tx()==0 && Rx()==0,"destination-dependent mapping mismatch never promotes direct");
            SendChat(own+"-relay-after-mismatch");
            await Wait(()=>HasChat(them+"-relay-after-mismatch",other),"relay chat after mapping mismatch");
            Signal(own+"-mismatch-chat");
            await Wait(()=>Seen(them+"-mismatch-chat"),"both received relay directly after failed mapping");
            return;
        }
        Check((int)Get(negotiation,"MappedPort")! ==offered && offered!=local,
            "owned discovery supplies the mapped port rather than the bound socket port");
        if(Env("FIX_MAPPING")=="invalid-first")
            Check((int)Get(negotiation,"MappingRejected")! >=2,"wrong transaction and unexpected source rejected before valid result");
        await Wait(Ready,"authenticated direct lane using original bound discovery socket");
        Signal(own+"-direct-ready");
        await Wait(()=>Seen(them+"-direct-ready"),"both direct lanes established");
        long tx=Tx(),rx=Rx();
        SendChat(own+"-direct-verified");
        await Wait(()=>HasChat(them+"-direct-verified",other) && Tx()>tx && Rx()>rx,
            "explicit reliable game chat carried via the real authenticated UDP direct lane");
        Check(true,"native chat and direct Tx/Rx observed in both directions");
        Signal(own+"-direct-msg");
        await Wait(()=>Seen("direct-cut"),"direct fault injected");
        var timer=System.Diagnostics.Stopwatch.StartNew();
        await Wait(()=>!Ready(),"direct expired and should now use a public-relay channel",6000);
        GD.Print("PASS direct lane moved to relay after ",timer.ElapsedMilliseconds," ms observed");
        Same("native ENet and virtual IPv4 retained when direct fails");
        Signal(own+"-direct-fallback");
        await Wait(()=>Seen(them+"-direct-fallback"),"both ends demoted to relay");
        long fall=Fallback();
        SendChat(own+"-fallback-verified");
        await Wait(()=>HasChat(them+"-fallback-verified",other) && Fallback()>fall,
            "reliable native chat via the unchanged EasyTier relay");
        Check(true,"native chat and fallback Tx observed after direct cut");
        Signal(own+"-direct-fallback-msg");
        await Wait(()=>Seen("direct-restored")&&Ready(),"direct path readiness restored");
        Signal(own+"-direct-restored");
        await Wait(()=>Seen(them+"-direct-restored"),"remote direct path restored");
        tx=Tx();rx=Rx();
        SendChat(own+"-direct-recovered");
        await Wait(()=>HasChat(them+"-direct-recovered",other)&&Tx()>tx&&Rx()>rx,"recovered direct native chat");
        Same("same ENet session after returning to direct");
        Signal(own+"-direct-done");
        await Wait(()=>Seen(them+"-direct-done"),"both confirmed direct restoration");
        if(isHost)type.GetMethod("Revoke",F)!.Invoke(negotiation,null);
        await Wait(()=>!Ready() && !(bool)Get(negotiation,"Negotiated")!,"either party can withdraw direct consent");
        Signal(own+"-revoked");
        await Wait(()=>Seen(them+"-revoked"),"both stopped the direct lane");
        SendChat(own+"-revoked-relay");
        await Wait(()=>HasChat(them+"-revoked-relay",other),"native chat on relay after consent withdrawal");
        Same("withdrawing opt-in returns to relay without restarting ENet");
        Signal(own+"-revoke-chat");
        await Wait(()=>Seen(them+"-revoke-chat"),"both confirmed relay after revocation");
    }

    async Task CheckBond(INetGameService service,bool isHost,ulong other)
    {
        var transport=CurrentTransport();
        object bond=Get(transport,"Bond")!;
        var peer=Get(transport,"Peer")!;
        uint ident=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        string myself=isHost?"host":"guest", theirs=isHost?"guest":"host";
        int lane=Env("FIX_BOND")=="backup-only"?1:0;
        bool one=lane!=0 || Env("FIX_BOND")=="primary-only";
        await Wait(()=>(int)Get(bond,"ReadyPaths")! == (one?1:Env("FIX_BOND")=="four"?4:2),"expected verified bidirectional bonded paths");
        if(Env("FIX_BOND")=="latency")
        {
            await Wait(()=>(int)Get(bond,"ActivePath")! ==1,"actual end-to-end slower primary avoided",12000);
            var ipToInspect=isHost?(uint)0x0a000040:(uint)0x0a000001;
            var pathSamples=((Array)bond.GetType().GetMethod("Observe",F)!.Invoke(bond,[ipToInspect])!).Cast<object>().ToArray();
            long rtt0=(long)Get(pathSamples.Single(x=>(int)Get(x,"Lane")! ==0),"Rtt")!;
            long rtt1=(long)Get(pathSamples.Single(x=>(int)Get(x,"Lane")! ==1),"Rtt")!;
            Check(rtt0-rtt1>=18,"selected backup measured at least 18 ms faster end to end");
            GD.Print("PASS RTT primary ",rtt0," ms, backup ",rtt1," ms");
            var snapshot=((Delegate)Get(Static("GetHudEndpoint")!,"ManagedSnapshot")!).DynamicInvoke()!;
            var rows=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
            Check(rows.Any(x=>Get(x,"ManagedDetail") is string d && d.Contains("选用") && d.Contains("就绪") &&
                (bool)Get(x,"ManagedFirstHop")!), "F9 reads per-player lanes from managed memory");
            return;
        }
        Check((int)Get(bond,"ActivePath")! == lane,"preferred available lane selected");
        Check((string?)Get(_room,"BackupKey") is {Length:16},"room carries primary and backup fingerprints");
        BindChat(service);
        Signal(myself+"-bond-up");
        await Wait(()=>Seen(theirs+"-bond-up"),"remote ready");
        string marker=myself+"-bond-chat";
        SendChat(marker);
        await Wait(()=>HasChat(theirs+"-bond-chat",other),"bidirectional traffic with both relays online");
        long count=(long)Get(bond,"RedundantPackets")!;
        Check(Env("FIX_DUP")=="1" && !one ? count>0 : count==0,"traffic duplication respects option and both-path proof");
        int Copies() => ((System.Collections.IEnumerable)Chat.GetMethod("GetEntriesSnapshot",F)!.Invoke(null,null)!)
            .Cast<object>().Count(x=>(string)Get(x,"Text")! == theirs+"-bond-chat" && (ulong)Get(x,"SenderNetId")! == other);
        await Task.Delay(600);
        Check(Copies()==1,"exactly one native message delivered for one logical send");
        if(Env("FIX_DUP")=="1" && !one)
        {
            await Wait(()=>(long)Get(bond,"DuplicatesBeforeEnet")!>0,"actual repeated overlay packets rejected before ENet");
            Check(true,"duplicates rejected at the managed UDP handoff before ENet");
            Signal(myself+"-singlecopy");
            await Wait(()=>Seen(theirs+"-singlecopy"),"both sides counted exactly one copy before identical resend");
            SendChat(marker);
            await Wait(()=>Copies()==2,"two legitimate identical messages not collapsed");
            await Task.Delay(300);
            Check(Copies()==2,"two legitimate identical messages delivered separately");
        }
        if(Env("FIX_BOND")=="primary-only") return;
        Signal(myself+"-bond-precut");
        await Wait(()=>Seen("bond-cut"),"relay injection complete");
        await Wait(()=>(int)Get(bond,"ActivePath")! ==(Env("FIX_BOND")=="four"?2:1),"backup is active");
        Check(ReferenceEquals(CurrentTransport(),transport)&&service.IsConnected &&
            (uint)Get(Get(transport,"Peer")!,"VirtualIp")! ==ip &&
            (uint)Get(Get(transport,"Peer")!,"Id")! ==ident,
            "same transport, native ENet service, peer id and IPv4 retained");
        Signal(myself+"-switched");
        await Wait(()=>Seen(theirs+"-switched"),"both ends switched");
        SendChat(myself+"-backup-chat");
        await Wait(()=>HasChat(theirs+"-backup-chat",other),"bidirectional reliable game delivery over backup alone");
        Check(true,"received game message over backup alone");
        Signal(myself+"-backup-good");
        await Wait(()=>Seen(theirs+"-backup-good"),"both backup messages arrived");
    }

    Type Resume=>_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierResumeLobby",true)!;
    Type Rooms=>_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms",true)!;
    private const string ColdVaultFile = "remembered-rooms-managed-vault-v1.txt";
    private const string ColdVaultPassphrase = "fixture-vault-passphrase-020";
    async Task Cold(Assembly mod)
    {
        bool host=Env("FIX_ROLE")=="host";
        Rooms.GetMethod("ChangePersistence",F)!.Invoke(null,[true,ColdVaultPassphrase]);
        var stored=Rooms.GetProperty("Current",F)!.GetValue(null)!;
        if(host)
        {
            var run=Checkpoint();
            var match=Resume.GetMethod("ForCheckpoint",F)!;
            _room=match.Invoke(null,[run,2]) ?? throw new Exception("restarted host did not recover its matched checkpoint room");
            Check(match.Invoke(null,[run,3]) is null,"unrelated save profile cannot adopt the room");
            var lease=await Lease(true);
            var h=Start(lease);
            var lobby=new LoadRunLobby(h,this,run);
            lobby.AddLocalHostPlayer();
            Check((string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)! ==
                File.ReadAllText(Path.Combine(_sync,"host-code")),"exact same code after cold restart with primary disabled");
            Signal("cold-open");
            await Wait(()=>Seen("cold-client-joined") && lobby.PlayerCount==2,"cold restored load lobby");
            Check(lobby.PlayerIds.Order().SequenceEqual(new ulong[]{1,GuestId}),"cold restart preserves original save roster");
            Signal("cold-complete");
            await Wait(()=>Seen("cold-prune"),"cold guest verified storage removal");
            Static("DisconnectAndStop",lease);
        }
        else
        {
            _room=((Array)Get(stored,"Guests")!).GetValue(0) ?? throw new Exception("restarted guest forgotten room code");
            var storedText=(string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!;
            Check(storedText==File.ReadAllText(Path.Combine(_sync,"host-code")),"cold guest has previous code without new invite");
            await Wait(()=>Seen("cold-open"),"cold host advertised remembered room");
            var lease=await Lease(false);
            var resumed=await Join(mod,lease);
            var message=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLoadJoinResponseMessage>(resumed);
            Check(message.HasValue && _client!.NetId==GuestId,"guest received native load response with prior seat after restart");
            Signal("cold-client-joined");
            await Wait(()=>Seen("cold-complete"),"cold host sees same original seat");
            Rooms.GetMethod("ChangePersistence",F)!.Invoke(null,[false,""]);
            Check(!ModStorage.For("sts2_lan_connect").Exists(ColdVaultFile),
                "turning off persistence deletes saved room code");
            Signal("cold-prune");
            Static("DisconnectAndStop",lease);
        }
    }

    private int _otherSeatsControlFrames;
    private void ObserveDirectControl<T>(T message,ulong sender) => _otherSeatsControlFrames++;
    async Task Observer(Assembly mod)
    {
        await Wait(()=>Seen("joined"),"primary guest already used the first virtual IPv4",24000);
        _room=_room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        var lease=await Lease(false);
        await Join(mod,lease);
        Check(_client!.IsConnected && _client.NetId==GuestId,"independent observer is a legitimate joined seat");
        var msg=mod.GetType("ManagedProof.DirectControlLab",true)!;
        var method=_client.GetType().GetMethods(F).Single(x=>x.Name=="RegisterMessageHandler" && x.IsGenericMethodDefinition).MakeGenericMethod(msg);
        var callback=typeof(Probe).GetMethod("ObserveDirectControl",F)!.MakeGenericMethod(msg)
            .CreateDelegate(method.GetParameters()[0].ParameterType,this);
        method.Invoke(_client,[callback]);
        Signal("observer-ready");
        await Wait(()=>Seen("observer-finish"),"host/primary exchange completes without observer receiving its messages",36000);
        Check(_otherSeatsControlFrames==0,"a third joined seat receives no consent, candidate or key confirmation frames");
        _client.Disconnect(NetError.Quit,true);
        Signal("observer-left");
    }

    async Task Host()
    {
        var lease=await Lease(true);
        var transport=_session.GetField("_process",F)!.GetValue(null);
        var h=Start(lease);
        var lobby=new StartRunLobby(GameMode.Standard,false,h,this,6);
        Check(lobby.AddLocalHostPlayer(new UnlockState([],[],0,0),0,0).HasValue,"native start lobby host added");
        File.WriteAllText(Path.Combine(_sync,"host-code"),(string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!);
        Signal("open");
        await Wait(()=>lobby.Players.Count==2 && Seen("joined"),"native guest lobby join",26000);
        Check(h.ConnectedPeers.Any(x=>x.peerId==GuestId),"host roster includes original 64-bit guest ID");
        await CheckHud();
        if (Env("FIX_OBSERVER")=="1")
            await Wait(()=>Seen("observer-ready")&&lobby.Players.Count==3,"third native seat monitoring messages");
        if (Env("FIX_BOND")=="managed-direct") await CheckManagedDirect(h,true,GuestId);
        else if (Env("FIX_BOND")=="direct") await CheckDirect(h,true,GuestId);
        else if (Env("FIX_BOND") is not null) await CheckBond(h,true,GuestId);
        if (Env("FIX_FAULT") is not null) await CheckRecovered(h,"host-postfault","guest-postfault",GuestId);
        if (Env("FIX_OBSERVER")=="1")
        {
            Signal("observer-finish");
            await Wait(()=>Seen("observer-left")&&lobby.Players.Count==2,"observer releases seat",20000);
        }
        Signal("leave");
        await Wait(()=>lobby.Players.Count==1 && Seen("left"),"guest releases prep-lobby seat");
        Check(!h.ConnectedPeers.Any(x=>x.peerId==GuestId),"native host cleared departing guest");
        Signal("rejoin");
        await Wait(()=>lobby.Players.Count==2 && Seen("rejoined"),"guest same seat rejoin");
        Check(h.ConnectedPeers.Any(x=>x.peerId==GuestId),"same native guest ID can rejoin");
        Check((bool)Static("TryArmQuickReload",h,_room)!,"host arms transport reuse");
        Signal("arm");
        await Wait(()=>Seen("armed"),"guest quick hold armed");
        h.Disconnect(NetError.Quit,false);
        var fresh=await Lease(true,true);
        Check(!ReferenceEquals(lease,fresh)&&ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),
              "host quick reload issues new lease without restarting transport");
        Static("Stop",lease);
        Check(ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),"stale host lease cannot stop resumed transport");
        h=Start(fresh);
        var run=Checkpoint();
        if(Env("FIX_COLD")=="1")
        {
            Rooms.GetMethod("ChangePersistence",F)!.Invoke(null,[true,ColdVaultPassphrase]);
            Resume.GetMethod("RememberHostedRoom",F)!.Invoke(null,[_room,run,2]);
            Check(ModStorage.For("sts2_lan_connect").Exists(ColdVaultFile),
                "host checkpoint room persisted with explicit opt-in");
        }
        var loaded=new LoadRunLobby(h,this,run);
        loaded.AddLocalHostPlayer();
        Signal("resume");
        await Wait(()=>Seen("resumed") && loaded.PlayerCount==2,"load-lobby roster received");
        Check(loaded.PlayerIds.Order().SequenceEqual(new ulong[]{1,GuestId}),"loaded native lobby preserves checkpoint IDs");
        Signal("done");
        await Wait(()=>Seen("guest-done"),"guest teardown");
        Static("DisconnectAndStop",new object?[]{fresh});
        Check(!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!,"host stops transport");
    }

    async Task<JoinResult> Join(Assembly mod,object lease)
    {
        var init=(IClientConnectionInitializer)Activator.CreateInstance(
            mod.GetType("Sts2LanConnect.Scripts.EasyTierClientInitializer",true)!, F,null,[GuestId,lease],null)!;
        var client=new NetClientGameService(PeerVersionInfo.LocalDefault());
        _client=client;
        _joining=true;
        try { return await new JoinFlow(client,init).Begin(GetTree()); }
        finally { _joining=false; }
    }

    private async Task CheckHud()
    {
        var metadata=Static("GetHudEndpoint")!;
        var provider=Get(metadata,"ManagedSnapshot") as Delegate;
        Check(provider is not null,"F9 native provider does not need CLI");
        await Wait(()=>{
            var snapshot=provider!.DynamicInvoke()!;
            var rows=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
            var relay=rows.FirstOrDefault(x=>(bool)Get(x,"Public")!);
            if(relay is null)return false;
            return Get(relay,"LinkMs") is double rtt && rtt>=0 &&
                Get(relay,"RxPackets") is ulong rx && rx>0 && Get(relay,"TxPackets") is ulong tx && tx>0 &&
                rows.Any(x=>!(bool)Get(x,"Local")! && !(bool)Get(x,"Public")! && Get(x,"Ip") is string);
        },"F9 observed relay and routable peer");
        Check(true,"F9 snapshot reports sampled RTT, counters and visible peer; no CLI");
        if(Env("FIX_REQUIRE_PATHS")=="2")
        {
            var bond=Get(CurrentTransport(),"Bond")!;
            await Wait(()=>(int)Get(bond,"ReadyPaths")! ==2,"both public paths bidirectional",12000);
            Check(true,"separate public relays both prove bidirectional reachability");
        }
    }

    async Task ManyHost()
    {
        var lease=await Lease(true);
        var h=Start(lease);
        var lobby=new StartRunLobby(GameMode.Standard,false,h,this,6);
        Check(lobby.AddLocalHostPlayer(new UnlockState([],[],0,0),0,0).HasValue,"native six-player lobby host added");
        File.WriteAllText(Path.Combine(_sync,"host-code"),(string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!);
        Signal("open");
        await Wait(()=>lobby.Players.Count==6 && Enumerable.Range(0,5).All(i=>Seen("guest-ready-"+i)),
            "five simultaneous guests complete game join",30000);
        var values=Enumerable.Range(0,5).Select(i=>uint.Parse(File.ReadAllText(Path.Combine(_sync,"guest-ready-"+i)))).ToArray();
        Check(values.Distinct().Count()==5 && h.ConnectedPeers.Count==5,"six-player native lobby with five distinct virtual addresses");
        await CheckHud();
        Signal("done");
        await Wait(()=>Enumerable.Range(0,5).All(i=>Seen("guest-done-"+i)),"all five guests stop");
        Static("DisconnectAndStop",lease);
    }

    async Task ManyGuest(Assembly mod)
    {
        await Wait(()=>Seen("open"),"host ready");
        _room=_room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        var lease=await Lease(false);
        await Join(mod,lease);
        Check(_client!.IsConnected && _client.NetId==GuestId,"six-player fixture guest joined real lobby");
        uint assigned=(uint)Get(Get(_session.GetField("_process",F)!.GetValue(null)!,"Peer")!,"VirtualIp")!;
        await CheckHud();
        File.WriteAllText(Path.Combine(_sync,"guest-ready-"+GuestIndex),assigned.ToString());
        await Wait(()=>Seen("done"),"host confirms addresses",22000);
        Static("DisconnectAndStop",lease);
        Signal("guest-done-"+GuestIndex);
    }

    private T? Find<T>(object x) where T:struct
    {
        foreach(var field in x.GetType().GetFields(F)) if (field.GetValue(x) is T value)return value;
        foreach(var p in x.GetType().GetProperties(F)) if (p.GetIndexParameters().Length==0 && p.GetValue(x) is T value)return value;
        return null;
    }

    async Task Guest(Assembly mod)
    {
        await Wait(()=>Seen("open"),"host ready");
        _room = _room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        Check(Get(_room,"RelayKey") is string{Length:16},"selected relay travels in room code");
        var method=_session.GetMethod("SelectRelays",F)!;
        try { await (Task)method.Invoke(null,[new[]{"tcp://127.0.0.1:1"},false,Get(_room,"RelayKey"),CancellationToken.None])!; throw new Exception("untrusted relay accepted"); }
        catch(InvalidOperationException)
        { Check(true,"guest refuses a room whose relay is not locally enabled"); }
        var first=await Lease(false);
        var result=await Join(mod,first);
        Check(_client!.IsConnected && _client.NetId==GuestId && _client.HostNetId==1,"guest version and lobby handshake completed");
        uint assigned=(uint)Get(Get(_session.GetField("_process",F)!.GetValue(null)!,"Peer")!,"VirtualIp")!;
        Check(assigned>=0x0a000040 && assigned<=0x0a0000f7,"host assigned the virtual UDP address automatically");
        GD.Print("JOIN_RESULT ", result);
        await CheckHud();
        Signal("joined");
        if (Env("FIX_BOND")=="managed-direct") await CheckManagedDirect(_client,false,1);
        else if (Env("FIX_BOND")=="direct") await CheckDirect(_client,false,1);
        else if (Env("FIX_BOND") is not null) await CheckBond(_client,false,1);
        if (Env("FIX_FAULT") is not null) await CheckRecovered(_client,"guest-postfault","host-postfault",1);
        await Wait(()=>Seen("leave"),"host requests departure");
        _client.Disconnect(NetError.Quit,true);
        await Wait(()=>!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!,"guest drain completes");
        Signal("left");
        await Wait(()=>Seen("rejoin"),"host ready for rejoin");
        var second=await Lease(false);
        await Join(mod,second);
        Check(_client!.IsConnected && _client.NetId==GuestId,"same guest rejoined native lobby");
        Signal("rejoined");
        await Wait(()=>Seen("arm"),"host armed");
        var transport=_session.GetField("_process",F)!.GetValue(null);
        Check((bool)Static("TryArmQuickReload",_client,_room)!,"guest arms transport reuse");
        Signal("armed");
        await Wait(()=>Seen("resume") && !_client.IsConnected,"host quit and restored load lobby");
        var fresh=await Lease(false,true);
        Check(!ReferenceEquals(second,fresh)&&ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),
              "guest quick reload kept relay transport and re-bound adapter");
        Static("Stop",second);
        var resumed=await Join(mod,fresh);
        var message=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLoadJoinResponseMessage>(resumed);
        Check(message.HasValue,"guest received a native load-join response");
        var run=message!.Value.GetType().GetFields(F).Select(x=>x.GetValue(message.Value)).OfType<SerializableRun>().SingleOrDefault();
        Check(run is not null && run.StartTime==117 && run.SerializableRng.Seed=="ABC123" &&
              run.Players.Select(x=>x.NetId).Order().SequenceEqual(new ulong[]{1,GuestId}) &&
              run.Players.All(x=>x.CurrentHp==21),"native load response preserves seed, IDs and HP");
        if(Env("FIX_COLD")=="1")
        {
            Rooms.GetMethod("ChangePersistence",F)!.Invoke(null,[true,ColdVaultPassphrase]);
            Rooms.GetMethod("RememberGuest",F)!.Invoke(null,[_room]);
            Check(ModStorage.For("sts2_lan_connect").Exists(ColdVaultFile),
                "guest room persisted with explicit opt-in");
        }
        Signal("resumed");
        await Wait(()=>Seen("done"),"host confirms restore");
        Static("DisconnectAndStop",fresh);
        Signal("guest-done");
    }

    public override void _Process(double delta) { if (_host?.IsConnected==true) _host.Update(); if (!_joining && _client?.IsConnected==true) _client.Update(); }
    public override async void _Ready()
    {
        try
        {
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            _sync=Env("FIX_SYNC");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_GAME_PCK"),false),"game resources loaded");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_MOD_PCK"),false),"mod resources loaded");
            var alc=AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            alc.Resolving+=(c,n)=>{
                var path=Path.Combine(Env("QUALITY_GAME"),n.Name+".dll");
                return File.Exists(path)?c.LoadFromAssemblyPath(path):null;
            };
            var mod=alc.LoadFromAssemblyPath(Env("QUALITY_MOD"));
            Type T(string n)=>mod.GetType("Sts2LanConnect.Scripts."+n,true)!;
            typeof(MegaCrit.Sts2.Core.Modding.ModManager).GetField("<State>k__BackingField",F)!.SetValue(null,MegaCrit.Sts2.Core.Modding.ModManagerState.Initialized);
            var mods=(List<Mod>)typeof(ModManager).GetField("_mods",F)!.GetValue(null)!;
            var loadedMod=new Mod { path=Env("QUALITY_MOD"),state=ModLoadState.Loaded, assemblies=[mod], manifest=new ModManifest {
                id="sts2_lan_connect",name="Managed transport candidate",author="fixture",version="0.2.0",affectsGameplay=true } };
            typeof(Mod).GetProperty("DiscoveredPath",F)!.SetValue(loadedMod,Path.GetDirectoryName(Env("QUALITY_MOD")));
            mods.Add(loadedMod);
            T("Entry").GetMethod("Init",F)!.Invoke(null,null);
            if(Env("FIX_CONFIG")=="1")
            {
                var store=ModStorage.For("sts2_lan_connect");
                Check((store.ReadText("config.json")??"").Contains("fixture-legacy")
                    && File.ReadAllText(Path.Combine(Path.GetDirectoryName(Env("QUALITY_MOD"))!,"config.json")).Contains("fixture-legacy"),
                    "legacy shipped configuration migrated into ModStorage from read-only folder");
            }
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            Check(GetTree().Root.GetNodeOrNull<Node>("Sts2LanConnectRuntimeMonitor") is not null,"candidate entry and runtime monitor initialized");
            MegaCrit.Sts2.Core.Modding.AssemblyInfo.Init();
            ModelDb.Init(ModelDb.AllAbstractModelSubtypes);
            ModelIdSerializationCache.Init();
            ModelDb.InitIds();
            MessageTypes.Initialize();
            if(Env("FIX_BOND")=="managed-direct")
            {
                var stun=mod.GetType("ManagedProof.ManagedStun",true)!;
                stun.GetProperty("FixtureServer",F)!.SetValue(null,
                    new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,int.Parse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()))));
                stun.GetProperty("FixtureAlternate",F)!.SetValue(null,
                    new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,int.Parse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()+"_ALT"))));
                if(int.TryParse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()+"_V6"),out int v6Port))
                    stun.GetProperty("FixtureV6",F)!.SetValue(null,
                        new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Loopback,v6Port));
            }
            _session=T("EasyTierSession");
            var catalog=T("EasyTierPeerCatalog");
            string settingsPath=(string)catalog.GetMethod("PreferencesPath",F)!.Invoke(null,null)!;
            if (!Path.GetFullPath(settingsPath).StartsWith(Path.GetFullPath(_sync)+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to use node settings outside fixture profile");
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(settingsPath,System.Text.Json.JsonSerializer.Serialize(new {
                Enabled=Env("FIX_RELAYS").Split(' '),Custom=Array.Empty<string>(),RecoveryGrace=true,ExpandedRelayPool=Env("FIX_BOND")=="four",LatencyFirst=Env("FIX_BOND")=="latency",RedundantGamePackets=Env("FIX_DUP")=="1",StoreRoomCodes=Env("FIX_COLD")=="1"
            }));
            if (Env("FIX_CONSENT")=="guest" && Env("FIX_ROLE")=="host")
            {
                var cfg=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
                cfg["DirectEnabled"]=false;
                File.WriteAllText(settingsPath,cfg.ToJsonString());
            }
            _room=T("EasyTierRoom").GetMethod("Decode",F)!.Invoke(null,[Env("FIX_ROOM")])!;
            if (Env("FIX_ROLE")=="observer") await Observer(mod);
            else if (Env("FIX_PHASE")=="cold") await Cold(mod);
            else if (Env("FIX_MANY")=="1")
            { if(Env("FIX_ROLE")=="host") await ManyHost(); else await ManyGuest(mod); }
            else if (Env("FIX_ROLE")=="host") await Host(); else await Guest(mod);
            GetTree().Quit(0);
        }
        catch(Exception e) { GD.PushError(e.ToString());GetTree().Quit(1); }
        finally { if(_session is not null) Static("Stop"); }
    }

    void IStartRunLobbyListener.PlayerConnected(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.PlayerChanged(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.AscensionChanged() {}
    void IStartRunLobbyListener.SeedChanged() {}
    void IStartRunLobbyListener.ModifiersChanged() {}
    void IStartRunLobbyListener.GameModeChanged() {}
    void IStartRunLobbyListener.MaxAscensionChanged() {}
    void IStartRunLobbyListener.RemotePlayerDisconnected(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.BeginRun(string s, List<ActModel> acts, IReadOnlyList<ModifierModel> modifiers) {}
    void IStartRunLobbyListener.LocalPlayerDisconnected(NetErrorInfo e) {}
    void ILoadRunLobbyListener.PlayerConnected(LoadRunLobbyPlayer p) {}
    void ILoadRunLobbyListener.RemotePlayerDisconnected(ulong p) {}
    Task<bool> ILoadRunLobbyListener.ShouldAllowRunToBegin()=>Task.FromResult(false);
    void ILoadRunLobbyListener.BeginRun() {}
    void ILoadRunLobbyListener.PlayerReadyChanged(ulong p) {}
    void ILoadRunLobbyListener.LocalPlayerDisconnected(NetErrorInfo e) {}
}
