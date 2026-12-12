using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using static ManagedProof.Wire;

namespace ManagedProof;

// Managed single-uplink endpoint. A physical link may be re-opened without changing node identity. Only authenticated data to a configured UDP
// port is used. Sync on a shared relay is unauthenticated metadata, not identity.
internal sealed class Peer(string name, string secret, Peer.PeerIdentity identity, string nodeToken, Action<string>? report) : IDisposable
{
    internal Peer(string name,string secret,uint initialIp,string nodeToken,Action<string>? report)
        : this(name,secret,new PeerIdentity(initialIp),nodeToken,report) {}
    internal sealed class PeerIdentity(uint initialIp)
    {
        internal readonly uint Id = (uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
        internal uint Ip=initialIp;
        internal readonly uint InitialIp=initialIp;
        private readonly Dictionary<uint,uint> leases=new();
        internal uint Lease(uint remote,Func<uint,bool> occupied)
        {
            lock(leases)
            {
                if(leases.TryGetValue(remote,out var have)) return have;
                for(uint a=0x0a000040;a<=0x0a0000f7;a++)
                    if(!leases.ContainsValue(a) && !occupied(a)) { leases.Add(remote,a);return a; }
                return 0;
            }
        }
    }
    internal const long RouteExpiryMs = 45_000;
    internal const long ActiveVerifyWindowMs = 6_000;
    private Func<long> _clock = static () => Environment.TickCount64;
    internal Func<long> Clock { get => _clock; set => _clock = value ?? (static () => Environment.TickCount64); }
    private long Now() => _clock();
    private bool hostLeaseServer => identity.InitialIp == 0x0a000001;
    private bool requestLease => identity.InitialIp == 0;
    private readonly byte[] leaseNonce = RandomNumberGenerator.GetBytes(24);
    private uint leaseHost;
    private const uint HostAddress=0x0a000001;
    private const byte LeasePortVersion=1;
    internal uint VirtualIp => Volatile.Read(ref identity.Ip);
    internal uint RelayId => Volatile.Read(ref relay);
    internal record SeenPeer(uint Id,uint Ip,string? Name,long Rx,long Tx,long RxBytes,long TxBytes,long SeenAt)
    { internal long AdvertisedAt { get; init; } internal long PacketAt { get; init; } }
    private readonly ConcurrentDictionary<uint,SeenPeer> records = new();
    internal SeenPeer[] Routes => records.Values.Where(x=>Now()-x.SeenAt<RouteExpiryMs).ToArray();
    internal long RelayRx => Interlocked.Read(ref relayRx);
    internal long RelayTx => Interlocked.Read(ref relayTx);
    internal long RelayRxBytes => Interlocked.Read(ref relayRxBytes);
    internal long RelayTxBytes => Interlocked.Read(ref relayTxBytes);
    private long relayRx, relayTx, relayRxBytes, relayTxBytes, rxBytes, txBytes;
    internal long RxBytes => Interlocked.Read(ref rxBytes);
    internal long TxBytes => Interlocked.Read(ref txBytes);
    private void ReceivedRelay(int bytes) { Interlocked.Increment(ref relayRx); Interlocked.Add(ref relayRxBytes,bytes); }
    private long lastRttMs = -1;
    internal long LastRttMs => Interlocked.Read(ref lastRttMs);
    private long pingSentAt;
    private uint pingSequence;
    private readonly uint id = identity.Id;
    private readonly ulong session = Random64();
    private readonly byte[] uuid = Join(N(1,(uint)Random64()),N(2,(uint)Random64()),N(3,(uint)Random64()),N(4,(uint)Random64()));
    private readonly AesGcm txCipher = new(Derive(UTF(secret),2),16);
    private readonly AesGcm rxCipher = new(Derive(UTF(secret),2),16);
    private TcpClient? tcp;
    private int linkReady, allowReconnect;
    private long reconnects;
    internal bool LinkReady => Volatile.Read(ref linkReady) != 0;
    internal long Reconnects => Interlocked.Read(ref reconnects);
    internal void EnableReconnect() => Volatile.Write(ref allowReconnect, 1);
    private static bool Transient(Exception e) =>
        e is IOException or SocketException or WebSocketException or OperationCanceledException or TimeoutException;
    private static uint RequireUInt32(ulong value,string field) =>
        value<=uint.MaxValue?(uint)value:throw new InvalidDataException($"{field} out of uint32 range");
    private readonly SemaphoreSlim sendGate = new(1);
    private readonly record struct RouteEntry(uint Id,long Last,long VerifiedAt);
    private readonly ConcurrentDictionary<uint,RouteEntry> routes = new();
    private readonly ConcurrentDictionary<(uint Addr,uint PeerId),(long Last,string? Nick)> announced = new();
    private readonly Dictionary<(uint,uint,ulong,byte),Pieces> fragments = new();
    private sealed record Pieces(byte[]?[] Chunks,long Born) { public byte[] Descriptor=[]; public int Size; }
    private uint relay;
    private bool shared;
    private NetworkStream? stream;
    private ClientWebSocket? web;
    private UdpRelay? udp;
    private long lastSyncTransaction;
    private long lastPong;
    private int dataRx, dataTx, rejects;
    internal int Rx => Volatile.Read(ref dataRx);
    internal int Tx => Volatile.Read(ref dataTx);
    internal int Rejected => Volatile.Read(ref rejects);
    internal uint Id => id;
    internal TaskCompletionSource Advertised { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal event Func<uint,ushort,ushort,byte[],Task>? Datagram;

    private async Task<bool> Send(byte type,uint to,byte[] body,bool encrypt,CancellationToken stop,bool pong=false)
    {
        if (body.Length>1956) throw new InvalidDataException("Oversize packet");
        var bytes=new byte[20+body.Length+(encrypt?28:0)];
        Le(bytes,(uint)bytes.Length-4); Le(bytes.AsSpan(4),pong?to:id); Le(bytes.AsSpan(8),pong?id:to);
        bytes[12]=type; bytes[13]=encrypt?(byte)1:(byte)0; bytes[14]=1;
        Le(bytes.AsSpan(16),(uint)body.Length);
        await sendGate.WaitAsync(stop);
        try
        {
            if (type != 2 && !LinkReady) return false;
            using var write=CancellationTokenSource.CreateLinkedTokenSource(stop);
            write.CancelAfter(TimeSpan.FromSeconds(3));
            if (encrypt)
            {
                RandomNumberGenerator.Fill(bytes.AsSpan(36+body.Length,12));
                txCipher.Encrypt(bytes.AsSpan(36+body.Length,12),body,bytes.AsSpan(20,body.Length),
                    bytes.AsSpan(20+body.Length,16));
            }
            else body.CopyTo(bytes,20);
            if (web is not null) await web.SendAsync(bytes.AsMemory(4),WebSocketMessageType.Binary,true,write.Token);
            else if(udp is not null) await udp.Write(bytes.AsMemory(4),write.Token);
            else await stream!.WriteAsync(bytes,write.Token);
            Interlocked.Increment(ref relayTx); Interlocked.Add(ref relayTxBytes,udp is not null?bytes.Length+4:web is null?bytes.Length:bytes.Length-4);
            return true;
        }
        catch (Exception e) when (Transient(e) && !stop.IsCancellationRequested)
        {
            // A timed out partial TCP write cannot safely be followed by another frame.
            Volatile.Write(ref linkReady,0);
            web?.Abort();
            udp?.Dispose();
            stream?.Close();
            tcp?.Close();
            if (type!=1) throw;
            return false;
        }
        finally { sendGate.Release(); }
    }

    private async Task<byte[]> Receive(CancellationToken ct)
    {
        if (web is not null)
        {
            byte[] block = new byte[2000];
            int total=0;
            while (true)
            {
                if (total==block.Length) throw new InvalidDataException("Oversize WebSocket frame");
                var part=await web.ReceiveAsync(block.AsMemory(total),ct);
                if (part.MessageType==WebSocketMessageType.Close) throw new EndOfStreamException("WebSocket closed");
                if (part.MessageType!=WebSocketMessageType.Binary) throw new InvalidDataException("Binary WebSocket frame required");
                total+=part.Count;
                if (part.EndOfMessage)
                {
                    if (total<16) throw new InvalidDataException("Incomplete WebSocket frame");
                    ReceivedRelay(total); return block[..total];
                }
            }
        }
        if(udp is not null)
        {
            var packet=await udp.Read(ct);
            ReceivedRelay(packet.Length+8);
            return packet;
        }
        byte[] prefix=new byte[4]; await stream!.ReadExactlyAsync(prefix,ct);
        uint length=Le(prefix);
        if (length is <16 or >2000) throw new InvalidDataException($"TCP tunnel frame length {length}");
        byte[] bytes=new byte[length]; await stream.ReadExactlyAsync(bytes,ct);
        ReceivedRelay(bytes.Length+4); return bytes;
    }

    internal async Task Connect(Uri url,CancellationToken ct,bool discovered=false)
    {
        if(url.Scheme!="udp")
        {
            await ConnectOnce(url,ct,discovered);
            return;
        }
        for(int attempt=0;;attempt++)
        {
            using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromSeconds(2));
            try { await ConnectOnce(url,timer.Token,discovered); return; }
            catch(Exception e) when(attempt<2 && !ct.IsCancellationRequested &&
                (Transient(e) || e is InvalidDataException))
            {
                await CloseLink(ct);
            }
        }
    }

    private async Task ConnectOnce(Uri url,CancellationToken ct,bool discovered)
    {
        if (url.Port is <1 or >65535 || url.UserInfo.Length!=0 || url.Query.Length!=0 || url.Fragment.Length!=0)
            throw new ArgumentException("Invalid configured relay URL");
        if (url.Scheme=="tcp")
        {
            if(discovered) stream=new NetworkStream(await RelayDiscovery.OpenPublic(url.IdnHost,url.Port,ct),ownsSocket:true);
            else
            {
                tcp = new() { NoDelay = true };
                await tcp.ConnectAsync(url.IdnHost,url.Port,ct);
                stream=tcp.GetStream();
            }
        }
        else if(url.Scheme=="udp") udp=await UdpRelay.Open(url,discovered,ct);
        else if (url.Scheme=="wss" || (url.Scheme=="ws" && url.IsLoopback))
        {
            web=new ClientWebSocket();
            web.Options.KeepAliveInterval=TimeSpan.FromSeconds(15);
            // Do not bypass OS certificate or name validation.
            if(discovered) await web.ConnectAsync(url,RelayDiscovery.PublicWeb,ct);
            else await web.ConnectAsync(url,ct);
        }
        else throw new ArgumentException("Unsupported relay transport");
        var digest=Derive(Join(UTF(name),UTF(secret)),4);
        await Send(2,0,Join(N(1,0xd1e1a5e1),N(2,id),N(3,1),S(5,name),B(6,digest)),false,ct);
        byte[] f=await Receive(ct);
        // UDP can reorder a relay keepalive ahead of its handshake response.
        // Do not adopt a relay id until an actual validated type-2 response arrives.
        if(udp is not null)
            for(int i=0;i<16 && f[8]!=2 && f[9]==0 && f[8] is 4 or 5 && f.Length==20;i++)
                f=await Receive(ct);
        if (f[8]!=2 || f[9]!=0 || Le(f.AsSpan(12))!=f.Length-16) throw new InvalidDataException($"Expected legacy relay handshake, got type {f[8]}");
        var answer=new Pb(f[16..]);
        uint relayId=RequireUInt32(answer.Num(2),"Relay peer id");
        bool isShared=answer.Str(5)!=name;
        var gotDigest=answer.Bytes(6);
        if (relayId==0 || relayId==id || Le(f)!=relayId || answer.Num(1)!=0xd1e1a5e1 || answer.Num(3)!=1 ||
            gotDigest.Length!=32 || (isShared ? gotDigest.Any(x=>x!=0) : !CryptographicOperations.FixedTimeEquals(gotDigest,digest)))
            throw new InvalidDataException("Relay handshake identity/digest mismatch");
        Volatile.Write(ref relay,relayId);
        Volatile.Write(ref shared,isShared);
        Interlocked.Exchange(ref lastPong,Now());
        Volatile.Write(ref linkReady,1);
        report?.Invoke($"handshake relay={relayId} shared={isShared}");
    }

    // Keep logical peer id, address allocation, and the game sockets live. Retry
    // only the original relay. Do not reroute to a different endpoint mid-room.
    internal async Task Run(Uri endpoint, CancellationToken ct, bool discovered=false)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunLink(ct); ct.ThrowIfCancellationRequested(); throw new IOException("Relay transport ended"); }
            catch (Exception e) when (Volatile.Read(ref allowReconnect)!=0 && !ct.IsCancellationRequested &&
                (Transient(e) || e is ObjectDisposedException or InvalidDataException))
            {
                await CloseLink(ct);
                report?.Invoke("relay link interrupted; retrying original endpoint");
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1000,ct);
                    using var attempt=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        await Connect(endpoint,attempt.Token,discovered);
                        Interlocked.Increment(ref reconnects);
                        report?.Invoke("relay transport reopened; awaiting game traffic");
                        break;
                    }
                    catch (Exception retry) when (!ct.IsCancellationRequested &&
                        (Transient(retry) || retry is InvalidDataException))
                    { await CloseLink(ct); }
                }
            }
        }
    }

    internal async Task RunBondLink(Uri endpoint,bool discovered,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                using(var timer=CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timer.CancelAfter(TimeSpan.FromSeconds(3));
                    await Connect(endpoint,timer.Token,discovered);
                }
                EnableReconnect();
                await Run(endpoint,ct,discovered);
            }
            catch(Exception e) when(!ct.IsCancellationRequested &&
                (Transient(e) || e is ObjectDisposedException or InvalidDataException))
            { await CloseLink(ct); await Task.Delay(1000,ct); }
        }
    }

    private async Task RunLink(CancellationToken ct)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task a=ReadLoop(linked.Token), b=Maintain(linked.Token);
        try { await await Task.WhenAny(a,b); }
        finally
        {
            Volatile.Write(ref linkReady,0);
            await linked.CancelAsync();
            try { await Task.WhenAll(a,b); } catch when (linked.IsCancellationRequested) {}
        }
    }

    private async Task CloseLink(CancellationToken ct)
    {
        Volatile.Write(ref linkReady,0);
        await sendGate.WaitAsync(ct);
        try
        {
            web?.Dispose(); web=null;
            udp?.Dispose(); udp=null;
            stream?.Dispose(); stream=null;
            tcp?.Dispose(); tcp=null;
            Interlocked.Exchange(ref lastRttMs,-1);
            fragments.Clear();
        }
        finally { sendGate.Release(); }
    }

    private async Task Maintain(CancellationToken ct)
    {
        uint count=1;
        while (!ct.IsCancellationRequested)
        {
            long now=Now();
            if (now-Interlocked.Read(ref lastPong)>6500)
                throw new IOException("Relay stopped replying to keepalive");
            PruneExpiredRoutes(now);
            byte[] seq=new byte[4];
            uint currentPing=count++;
            Volatile.Write(ref pingSequence,currentPing);
            Le(seq,currentPing);
            Interlocked.Exchange(ref pingSentAt,now);
            uint currentRelay=RelayId;
            await Send(4,currentRelay,seq,false,ct);
            uint addr=VirtualIp;
            byte[] self=Join(N(1,id),B(2,uuid),addr==0?[]:B(4,N(1,addr)),S(6,nodeToken),
                N(9,addr==0?1UL:2UL),S(10,"2.6.4"),B(11,[]),N(12,session),N(13,24));
            byte[] row=Join(B(1,Join(N(1,id),N(2,1))),B(2,V(currentRelay)));
            byte[] req=Join(N(1,id),N(2,session),N(3,1),B(4,B(1,self)),B(7,B(1,row)));
            ulong tx=Random64();
            Interlocked.Exchange(ref lastSyncTransaction,unchecked((long)tx));
            await Rpc(8,currentRelay,tx,Join(S(1,name),S(2,"OspfRouteRpc"),S(3,"OspfRouteRpc"),N(4,1)),
                Join(B(2,req),N(3,3000)),!Volatile.Read(ref shared),ct);
            if (VirtualIp==0 && Route(HostAddress,out var host))
            {
                Volatile.Write(ref leaseHost,host);
                report?.Invoke("address request, host route found");
                await SendLease(8,host,leaseNonce,0,ct);
                // If same-code resume left both a stale and fresh host announced, also probe up to 2 alternate announced hosts.
                int extra=0;
                foreach(var kv in announced)
                {
                    if(kv.Key.Addr==HostAddress && kv.Key.PeerId!=host && now-kv.Value.Last<=RouteExpiryMs)
                    {
                        await SendLease(8,kv.Key.PeerId,leaseNonce,0,ct);
                        if(++extra>=2) break;
                    }
                }
            }
            await Task.Delay(VirtualIp==0?500:1400,ct);
        }
    }

    private Task Rpc(byte type,uint to,ulong tx,byte[] desc,byte[] content,bool encrypt,CancellationToken ct) =>
        Send(type,to,Join(N(1,id),N(2,to),N(3,tx),desc.Length>0?B(4,desc):[],
            B(5,content),N(6,type==8?1UL:0UL),N(7,1),B(10,Join(N(1,1),N(2,1)))),encrypt,ct);

    private async Task ReadLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var f=await Receive(ct);
            try { await Handle(f,ct); }
            catch (Exception e) when (e is InvalidDataException or CryptographicException or OverflowException)
            { Interlocked.Increment(ref rejects); }
        }
    }
    internal async Task Handle(byte[] f,CancellationToken ct)
    {
        uint from=Le(f), to=Le(f.AsSpan(4)), len=Le(f.AsSpan(12));
        byte type=f[8], flags=f[9];
        bool encrypted=(flags&1)!=0;
        if ((flags&0x10)!=0 || len>1984 || f.Length!=16+len+(encrypted?28:0))
            throw new InvalidDataException("Bad peer frame length or unsupported compression");
        uint currentRelay=RelayId;
        if (type==5 && from==id && to==currentRelay && flags==0 && len==4)
        {
            var now=Now();
            Interlocked.Exchange(ref lastPong,now);
            if (Le(f.AsSpan(16))==Volatile.Read(ref pingSequence))
                Interlocked.Exchange(ref lastRttMs,Math.Max(0,now-Interlocked.Read(ref pingSentAt)));
            return;
        }
        if (type==4 && from==currentRelay && to==id && flags==0 && len==4)
        { await Send(5,currentRelay,f[16..],false,ct,pong:true); return; }
        if (to!=id || from==0 || from==id) return;
        byte[] payload;
        if (encrypted)
        {
            payload=new byte[len];
            rxCipher.Decrypt(f.AsSpan((int)len+32,12),f.AsSpan(16,(int)len),f.AsSpan((int)len+16,16),payload);
        }
        else payload=f[16..];
        if (type==1)
        {
            long now=Now();
            if (!encrypted || !ReadUdp(payload,VirtualIp,out var src,out var sp,out var dp,out var bytes) ||
                bytes.Length>1416 || !ResolveAuthenticatedSender(src,from,now))
                throw new InvalidDataException("UDP not from a known authenticated room route");
            if (Datagram is not null) await Datagram(src,sp,dp,bytes);
            if (sp!=33771 && dp!=33771)
            {
                if (records.TryGetValue(src,out var probeRow) && probeRow.Id==from)
                    records.AddOrUpdate(src,probeRow,(key,latest)=>latest.Id==from
                        ? latest with{SeenAt=now,PacketAt=now}:latest);
                return;
            }
            Interlocked.Increment(ref dataRx); Interlocked.Add(ref rxBytes,bytes.Length);
            if (records.TryGetValue(src,out var row) && row.Id==from)
                records.AddOrUpdate(src,row,(key,latest)=>latest.Id==from
                    ? latest with{Rx=latest.Rx+1,RxBytes=latest.RxBytes+bytes.Length,SeenAt=now,PacketAt=now}:latest);
        }
        else if (type is 8 or 9)
        {
            if (from!=currentRelay)
            {
                if (encrypted) await HandleLease(type,from,payload,ct);
                return;
            }
            if (!Volatile.Read(ref shared) && !encrypted) return;
            await HandleRpc(type,from,payload,ct);
        }
    }

    private Task SendLease(byte type,uint other,byte[] nonce,uint ip,CancellationToken ct)
    {
        CheckLeaseAddress(ip);
        byte[] desc=Join(S(1,name),S(2,"Sts2RoomLease"),S(3,"Sts2RoomLease"),N(4,LeasePortVersion));
        return Rpc(type,other,Random64(),desc,Join(B(1,nonce),N(2,ip)),true,ct);
    }

    private static void CheckLeaseAddress(uint ip)
    {
        if (ip!=0 && (ip<0x0a000040 || ip>0x0a0000f7)) throw new InvalidDataException("Invalid test lease range");
    }

    private async Task HandleLease(byte type,uint from,byte[] data,CancellationToken ct)
    {
        var packet=new Pb(data);
        if (packet.Num(1)!=from || packet.Num(2)!=id || packet.Num(7)!=1 ||
            (packet.Num(6)!=0)!=(type==8)) return;
        var descriptor=new Pb(packet.Bytes(4));
        if (descriptor.Str(1)!=name || descriptor.Str(2)!="Sts2RoomLease" ||
            descriptor.Str(3)!="Sts2RoomLease" || descriptor.Num(4)!=LeasePortVersion) return;
        var body=new Pb(packet.Bytes(5));
        byte[] nonce=body.Bytes(1);
        if (nonce.Length!=leaseNonce.Length) return;
        uint requested=RequireUInt32(body.Num(2),"Lease IPv4");
        if (hostLeaseServer && type==8 && requested==0)
        {
            PruneExpiredRoutes(Now());
            var ip=identity.Lease(from,addr=>Route(addr,out _));
            if(ip==0) return;
            report?.Invoke("address lease granted");
            await SendLease(9,from,nonce,ip,ct);
        }
        else if (requestLease && VirtualIp==0 && type==9 &&
                 requested!=0 && CryptographicOperations.FixedTimeEquals(nonce,leaseNonce) &&
                 (from==Volatile.Read(ref leaseHost) || IsFreshAnnounced(HostAddress,from,Now())))
        {
            CheckLeaseAddress(requested);
            long now=Now();
            PromoteVerifiedRoute(HostAddress,from,now);
            Interlocked.CompareExchange(ref identity.Ip,requested,0);
            report?.Invoke("managed IPv4 assigned");
        }
    }

    private bool IsFreshAnnounced(uint addr,uint peer,long now) =>
        announced.TryGetValue((addr,peer),out var info) && now-info.Last<=RouteExpiryMs;

    private void PromoteVerifiedRoute(uint addr,uint peer,long now)
    {
        string? nick=announced.TryGetValue((addr,peer),out var info)?info.Nick:null;
        long adv=announced.TryGetValue((addr,peer),out var advInfo)?advInfo.Last:now;
        routes[addr]=new(peer,now,now);
        records.AddOrUpdate(addr,
            _=>new(peer,addr,nick,0,0,0,0,now) {AdvertisedAt=adv,PacketAt=now},
            (_,prev)=>prev.Id==peer
                ? prev with {SeenAt=now,PacketAt=now,Name=prev.Name??nick}
                : new(peer,addr,nick,0,0,0,0,now) {AdvertisedAt=adv,PacketAt=now});
    }

    internal bool ResolveAuthenticatedSender(uint src,uint from,long now)
    {
        if (routes.TryGetValue(src,out var current))
        {
            if (current.Id==from)
            {
                if (now-current.Last<=RouteExpiryMs)
                {
                    routes[src]=new(from,now,now);
                    return true;
                }
                routes.TryRemove(new KeyValuePair<uint,RouteEntry>(src,current));
            }
            else
            {
                bool currentExpired=now-current.Last>RouteExpiryMs;
                bool currentActive=!currentExpired && current.VerifiedAt>0 && now-current.VerifiedAt<=ActiveVerifyWindowMs;
                if (!currentActive && IsFreshAnnounced(src,from,now))
                {
                    PromoteVerifiedRoute(src,from,now);
                    return true;
                }
                return false;
            }
        }
        if (IsFreshAnnounced(src,from,now))
        {
            PromoteVerifiedRoute(src,from,now);
            return true;
        }
        return false;
    }

    internal void PruneExpiredRoutes(long now)
    {
        foreach (var kv in routes)
        {
            if (now-kv.Value.Last>RouteExpiryMs)
                routes.TryRemove(kv);
        }
        foreach (var kv in announced)
        {
            if (now-kv.Value.Last>RouteExpiryMs)
                announced.TryRemove(kv);
        }
        foreach (var kv in records)
        {
            if (now-kv.Value.SeenAt>=RouteExpiryMs)
                records.TryRemove(kv);
        }
    }

    internal void ApplyRouteAnnouncement(uint addr,uint peer,string nick,long now)
    {
        if (addr==VirtualIp || (addr&0xffffff00)!=(HostAddress&0xffffff00) || (addr&255) is 0 or 255 ||
            peer==0 || peer==id || peer==RelayId) return;
        string? cleanNick=nick.Length is >0 and <=64?nick:null;
        if (announced.Count<512 || announced.ContainsKey((addr,peer)))
            announced[(addr,peer)]=(now,cleanNick);
        if (routes.TryGetValue(addr,out var old))
        {
            if (old.Id==peer)
            {
                routes[addr]=old with {Last=now};
                if (records.TryGetValue(addr,out var known) && known.Id==peer)
                    records.TryUpdate(addr,known with {AdvertisedAt=now,SeenAt=now},known);
                return;
            }
            bool oldExpired=now-old.Last>RouteExpiryMs;
            bool oldActivelyVerified=old.VerifiedAt>0 && now-old.VerifiedAt<=ActiveVerifyWindowMs;
            if (!oldExpired && oldActivelyVerified) return;
        }
        else if (routes.Count>=254)
        {
            PruneExpiredRoutes(now);
            if (routes.Count>=254) return;
        }
        routes[addr]=new(peer,now,0);
        records[addr]=new(peer,addr,cleanNick,0,0,0,0,now) {AdvertisedAt=now};
        report?.Invoke($"route {new IPAddress(new byte[]{(byte)(addr>>24),(byte)(addr>>16),(byte)(addr>>8),(byte)addr})} peer={peer}");
    }

    private async Task HandleRpc(byte type,uint from,byte[] payload,CancellationToken ct)
    {
        var rpc=new Pb(payload);
        if (rpc.Num(1)!=from || rpc.Num(2)!=id || (rpc.Num(6)!=0)!=(type==8)) return;
        var compression=new Pb(rpc.Bytes(10));
        if (compression.Num(1)>1) throw new InvalidDataException("Compressed RPC not supported");
        var total=rpc.Num(7); var index=rpc.Num(8);
        var content=rpc.Bytes(5); var descriptor=rpc.Bytes(4);
        if (total>1)
        {
            var nowFrag=Now();
            foreach (var k in fragments.Where(kv=>nowFrag-kv.Value.Born>5000).Select(kv=>kv.Key).ToArray()) fragments.Remove(k);
            if (total>32 || index>=total) throw new InvalidDataException("Bad fragment count");
            var key=(from,id,rpc.Num(3),type);
            if (!fragments.TryGetValue(key,out var state))
            {
                if (fragments.Count>=8) return;
                fragments[key]=state=new(new byte[total][],nowFrag);
            }
            if ((ulong)state.Chunks.Length!=total || state.Chunks[index] is not null) return;
            state.Chunks[index]=content; state.Size+=content.Length;
            if (state.Size>48000) { fragments.Remove(key); return; }
            if (index==0) state.Descriptor=descriptor;
            if (state.Chunks.Any(x=>x is null)) return;
            fragments.Remove(key); descriptor=state.Descriptor; content=Join(state.Chunks.Select(x=>x!).ToArray());
        }
        var wrapper=new Pb(content);
        if (type==9)
        {
            if (rpc.Num(3)==unchecked((ulong)Interlocked.Read(ref lastSyncTransaction)))
            {
                var result=new Pb(wrapper.Bytes(1));
                if (wrapper.Fields.Any(x=>x.Number==2) || result.Fields.Any(x=>x.Number==3))
                    report?.Invoke("sync refused by relay");
                else if (result.Num(2)!=0) Advertised.TrySetResult();
            }
            return;
        }
        var desc=new Pb(descriptor);
        if (desc.Str(1)!=name || desc.Str(2)!="OspfRouteRpc" || desc.Str(3)!="OspfRouteRpc" || desc.Num(4)!=1)
            return;
        var request=new Pb(wrapper.Bytes(2));
        if (request.Num(1)!=from) return;
        long now=Now();
        PruneExpiredRoutes(now);
        foreach (byte[] info in new Pb(request.Bytes(4)).Repeated(1))
        {
            var p=new Pb(info);
            uint addr=RequireUInt32(new Pb(p.Bytes(4)).Num(1),"OSPF route IPv4");
            uint peer=RequireUInt32(p.Num(1),"OSPF peer id");
            ApplyRouteAnnouncement(addr,peer,p.Str(6),now);
        }
        await Rpc(9,from,rpc.Num(3),[],B(1,Join(N(1,1),N(2,session))),!Volatile.Read(ref shared),ct);
    }

    internal bool Route(uint dst,out uint dest)
    {
        long now=Now();
        if (routes.TryGetValue(dst,out var route))
        {
            if (now-route.Last<=RouteExpiryMs) { dest=route.Id; return true; }
            routes.TryRemove(new KeyValuePair<uint,RouteEntry>(dst,route));
        }
        dest=0; return false;
    }
    internal async Task<bool> SendUdp(uint dst,ushort sport,ushort dport,byte[] payload,CancellationToken ct)
    {
        if (!LinkReady || !Route(dst,out var target)) return false;
        if (!await Send(1,target,IpUdp(VirtualIp,dst,sport,dport,payload),true,ct)) return false;
        if (sport!=33771 && dport!=33771) return true;
        Interlocked.Increment(ref dataTx); Interlocked.Add(ref txBytes,payload.Length);
        long now=Now();
        if (records.TryGetValue(dst,out var row) && row.Id==target)
            records.AddOrUpdate(dst,row,(key,latest)=>latest.Id==target
                ? latest with{Tx=latest.Tx+1,TxBytes=latest.TxBytes+payload.Length,SeenAt=now}:latest);
        return true;
    }
    public void Dispose() { web?.Dispose(); udp?.Dispose(); stream?.Dispose(); tcp?.Dispose(); txCipher.Dispose(); rxCipher.Dispose(); sendGate.Dispose(); }
}
