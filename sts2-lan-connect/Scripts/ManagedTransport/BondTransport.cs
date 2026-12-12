using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ManagedProof;

// Two standard EasyTier foreign networks, one game UDP socket. On-wire
// sequence and path-health payloads are room-private (protected by EasyTier).
internal sealed class BondTransport(bool host,int port,string name,string secret,string token,
    (string Key,RelayDiscovery.Endpoint Endpoint)[] endpoints, Func<int> allowed,Action<string> report,bool latencyFirst)
{
    private const ushort Game=LoopbackTransport.GamePort, ProbePort=33772, GuestPort=44001;
    private const uint HostIp=LoopbackTransport.HostIp;
    private const int Header=12, FreshMs=1800;
    private long seq, redundant, duplicates;
    private readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<uint,Guest> guests=new();
    private Path[] paths=[];
    internal Task Ready=>ready.Task;
    internal Peer[] Peers=>paths.Select(p=>p.Peer).ToArray();
    internal (Uri Uri,Peer Peer)[] Links=>paths.Select(p=>(p.Endpoint.Uri,p.Peer)).ToArray();
    internal long RedundantPackets=>Interlocked.Read(ref redundant);
    internal long DuplicatesBeforeEnet=>Interlocked.Read(ref duplicates);
    internal int ReadyPaths=>paths.Count(p=>p.Peer.LinkReady && (host ?
        guests.Values.Any(g=>g.Valid(p.Index)) : p.Valid));
    private readonly ConcurrentDictionary<uint,ManagedDirectLane> _direct = new();
    private readonly object _directGate=new();
    private bool _directClosed;
    private UdpClient? _directGuestSocket;
    private CancellationToken _directStop;

    private static UdpClient CreateLoopbackUdp(int bindPort)
    {
        var client=new UdpClient(AddressFamily.InterNetwork);
        try
        {
            ManagedStun.DisableUdpConnReset(client.Client);
            client.Client.Bind(new IPEndPoint(IPAddress.Loopback,bindPort));
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<bool> TrySendLocal(UdpClient socket,ReadOnlyMemory<byte> payload,IPEndPoint? target,CancellationToken ct)
    {
        try
        {
            if(target is null) await socket.SendAsync(payload,ct);
            else await socket.SendAsync(payload,target,ct);
            return true;
        }
        catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode) || e.SocketErrorCode==SocketError.OperationAborted)
        {
            return false;
        }
        catch(ObjectDisposedException)
        {
            return false;
        }
    }

    internal uint ResolveDirectTarget(string? token)
    {
        if (token is null) return 0;
        var found=paths.SelectMany(p=>p.Peer.Routes).Where(p=>p.Name==token)
            .Select(p=>p.Ip).Distinct().Take(2).ToArray();
        if(found.Length!=1)return 0;
        uint target=found[0];
        return (host ? guests.TryGetValue(target,out var guest) && paths.Any(p=>Viable(p,target,guest)) :
            target==HostIp && paths.Any(p=>Viable(p,target,null))) ? target : 0;
    }
    internal void StartManagedDirect(uint target,IPEndPoint[] endpoints,byte[] key,byte[] salt,UdpClient socket)
    {
        lock(_directGate)
        {
            if(_directClosed || _directStop.IsCancellationRequested || _direct.ContainsKey(target) ||
                host && !guests.ContainsKey(target) ||
                !host && (target!=HostIp || _directGuestSocket is null))
                throw new InvalidOperationException("Direct session is unavailable");
            _direct[target]=new ManagedDirectLane(endpoints,key,salt,host,async(frame,ct)=>{
                if(host)
                {
                    if(!guests.TryGetValue(target,out var participant) || !Decode(frame,participant.Seen))return false;
                    return await TrySendLocal(participant.Socket,frame.AsMemory(Header),null,ct);
                }
                else
                {
                    int source=allowed();
                    if(source is <1 or >65535 || !Decode(frame,hostSeen))return false;
                    return await TrySendLocal(_directGuestSocket!,frame.AsMemory(Header),new IPEndPoint(IPAddress.Loopback,source),ct);
                }
            },_directStop,socket);
        }
    }
    internal async Task StopManagedDirect(uint target)
    {
        ManagedDirectLane? lane;
        lock(_directGate) _direct.TryRemove(target,out lane);
        if(lane is not null) await lane.DisposeAsync();
    }
    private readonly ConcurrentDictionary<uint,string> _natHints=new();
    internal void NoteNatHint(uint target,string value)=>_natHints[target]=value;
    internal string? NatHint(uint target)=>_natHints.GetValueOrDefault(target);
    internal long DirectRtt(uint target)=>_direct.TryGetValue(target,out var lane)?lane.Rtt:-1;
    internal string? DirectFamily(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Ready
        ? lane.UsesIPv6 ? "P2P UDP/IPv6" : "P2P UDP" : null;
    internal bool IsDirectReady(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Ready;
    internal bool IsDirectFinished(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Finished;
    internal string? DirectStatus(uint target)=>_direct.TryGetValue(target,out var lane)
        ? lane.Ready ? $"P2P 直连 · 收 {lane.Rx} 包/{lane.RxBytes} B · 发 {lane.Tx} 包/{lane.TxBytes} B" : (lane.Finished ? "P2P 验证未通过 · 使用中继" : $"P2P 探测中（{lane.Paths} 个候选） · 使用中继")
        : null;
#if STS2_DIRECT_LAB
    private readonly object _labGate=new();
    private DirectLaneLab? _lab;
    private uint _labRemote;
    private UdpClient? _labGuestSocket;
    private CancellationToken _labStop;
    internal bool LabDirectReady=>Volatile.Read(ref _lab)?.Ready==true;
    internal long LabDirectTx=>Volatile.Read(ref _lab)?.Tx??0;
    internal long LabDirectRx=>Volatile.Read(ref _lab)?.Rx??0;
    private long _labRelayFallback;
    internal long LabRelayFallback=>Interlocked.Read(ref _labRelayFallback);
    internal void StartAuthorizedDirectLab(uint remote,int localPort,int remotePort,byte[] key,byte[] salt,UdpClient? adopted=null)
    {
        if(adopted is not null && adopted.Client.LocalEndPoint is not IPEndPoint ep ||
           adopted is not null && !new IPEndPoint(IPAddress.Loopback,localPort).Equals(adopted.Client.LocalEndPoint))
            throw new ArgumentException("Fixture socket identity mismatch");
        if(localPort is <1024 or >65535 || remotePort is <1024 or >65535 || key.Length!=32 || salt.Length!=32)
            throw new ArgumentException("Validated fixture endpoints and ephemeral keys required");
        lock(_labGate)
        {
            if(_lab is not null || _labStop.IsCancellationRequested)
                throw new InvalidOperationException("Direct fixture already configured or room stopped");
            if(host && !guests.ContainsKey(remote) || !host && (remote!=HostIp || _labGuestSocket is null))
                throw new InvalidOperationException("Existing room seat required");
            _labRemote=remote;
            _lab=new DirectLaneLab(localPort,remotePort,key,salt,host,async(frame,ct)=>{
                if(host)
                {
                    if(!guests.TryGetValue(remote,out var participant) || !Decode(frame,participant.Seen))return false;
                    return await TrySendLocal(participant.Socket,frame.AsMemory(Header),null,ct);
                }
                else
                {
                    int port=allowed();
                    if(port is <1 or >65535 || !Decode(frame,hostSeen))return false;
                    return await TrySendLocal(_labGuestSocket!,frame.AsMemory(Header),new IPEndPoint(IPAddress.Loopback,port),ct);
                }
            },_labStop,adopted);
        }
    }
    internal async Task StopAuthorizedDirectLab()
    {
        DirectLaneLab? drop;
        lock(_labGate) { drop=_lab; _lab=null; }
        if(drop is not null)await drop.DisposeAsync();
    }
#endif
    private readonly LaneChoice _guestChoice=new();
    internal int ActivePath => host ? guests.OrderBy(g=>g.Key).Select(g=>Select(g.Key,g.Value))
        .OfType<Path>().FirstOrDefault()?.Lane??-1 : Select(HostIp,null)?.Lane??-1;
    internal Peer? Best=>paths.FirstOrDefault(p=>p.Lane==ActivePath)?.Peer ??
        paths.FirstOrDefault(p=>p.Peer.LinkReady)?.Peer ?? paths.FirstOrDefault()?.Peer;
    private bool Viable(Path p,uint target,Guest? g) => p.Peer.LinkReady &&
        (g?.Valid(p.Index)??p.Valid) && p.Peer.Route(target,out _);
    internal record Observation(uint Id,int Lane,bool Ready,bool Selected,long Rtt);
    internal Observation[] Observe(uint target)
    {
        Guest? g=null;
        if(host && !guests.TryGetValue(target,out g))return [];
        var selected=Select(target,g);
        return paths.Select(p=>new Observation(p.Peer.RelayId,p.Lane,Viable(p,target,g),ReferenceEquals(p,selected),
            (g?.Samples[p.Index]??p.Sample).Rtt)).ToArray();
    }
    internal uint NextHopFor(uint target)=>Observe(target).FirstOrDefault(p=>p.Selected)?.Id??0;
    internal long Drops=>paths.Sum(p=>Interlocked.Read(ref p.Drops));
    private Path? Select(uint dest,Guest? g)
    {
        if(!latencyFirst || paths.Length<2)return paths.FirstOrDefault(p=>Viable(p,dest,g));
        Span<long> usable=stackalloc long[4]; usable.Fill(-2);
        foreach(var p in paths)
            if(Viable(p,dest,g))usable[p.Index]=(g?.Samples[p.Index]??p.Sample).Rtt;
        int which=(g?.Choice??_guestChoice).Pick(usable,Environment.TickCount64);
        return which<0?null:paths[which];
    }
    internal sealed class LaneChoice
    {
        private readonly object gate=new();
        private int chosen=-1;
        private long since;
        internal int Pick(ReadOnlySpan<long> lanes,long now)
        {
            lock(gate)
            {
                if(chosen<0 || chosen>=lanes.Length || lanes[chosen]==-2)
                {
                    int initial=-1;
                    for(int i=0;i<lanes.Length;i++)
                    {
                        if(lanes[i]==-2)continue;
                        if(initial<0 || (lanes[i]>=0 && (lanes[initial]<0 || lanes[i]<lanes[initial])))
                            initial=i;
                    }
                    chosen=initial; since=now;
                    return chosen;
                }
                if(now-since<1600)return chosen;
                int bestMeasured=-1;
                for(int i=0;i<lanes.Length;i++)
                    if(lanes[i]>=0 && (bestMeasured<0 || lanes[i]<lanes[bestMeasured]))bestMeasured=i;
                if(bestMeasured<0)return chosen;
                if(lanes[chosen]<0 || lanes[chosen]-lanes[bestMeasured]>=18)
                {
                    chosen=bestMeasured;
                    since=now;
                }
                return chosen;
            }
        }
    }
    private sealed class PathSample
    {
        private long rtt=-1,stamp=-100000;
        internal long Rtt=>Environment.TickCount64-Interlocked.Read(ref stamp)>3000?-1:Interlocked.Read(ref rtt);
        internal void Record(long ms,long now)
        {
            if(ms is <0 or >FreshMs)return;
            long old=Rtt;
            Interlocked.Exchange(ref rtt,old<0?ms:(3*old+ms)/4);
            Interlocked.Exchange(ref stamp,now);
        }
    }

    internal sealed class ProbeWindow
    {
        private const int Capacity=6;
        private readonly object gate=new();
        private readonly (long Challenge,long SentAt)[] entries=new (long,long)[Capacity];
        private int next;

        internal void Record(long challenge,long now)
        {
            if(challenge==0)return;
            lock(gate)
            {
                entries[next]=(challenge,now);
                next=(next+1)%Capacity;
            }
        }

        internal bool TryMatch(long challenge,long now,long maxAgeMs,out long rttMs)
        {
            rttMs=-1;
            if(challenge==0)return false;
            lock(gate)
            {
                for(int i=0;i<Capacity;i++)
                {
                    var entry=entries[i];
                    if(entry.Challenge==challenge && now-entry.SentAt<=maxAgeMs)
                    {
                        long sentAt=entry.SentAt;
                        rttMs=Math.Max(0,now-sentAt);
                        for(int j=0;j<Capacity;j++)
                        {
                            if(entries[j].Challenge!=0 && entries[j].SentAt<=sentAt)
                                entries[j]=default;
                        }
                        return true;
                    }
                }
                return false;
            }
        }
    }

    internal sealed class HostProbeWindow
    {
        private const int Capacity=6;
        private struct Entry
        {
            public long Challenge;
            public long IssuedAt;
            public bool RttAcked;
            public bool EchoAcked;
        }
        private readonly Entry[] entries=new Entry[Capacity];
        private int next;

        internal void Record(long challenge,long now)
        {
            if(challenge==0)return;
            entries[next]=new Entry { Challenge=challenge, IssuedAt=now };
            next=(next+1)%Capacity;
        }

        internal bool TryMatchRtt(long echo,long now,long maxAgeMs,out long rttMs)
        {
            rttMs=-1;
            if(echo==0)return false;
            for(int i=0;i<Capacity;i++)
            {
                ref var entry=ref entries[i];
                if(entry.Challenge==echo && !entry.RttAcked && now-entry.IssuedAt<=maxAgeMs)
                {
                    long issuedAt=entry.IssuedAt;
                    rttMs=Math.Max(0,now-issuedAt);
                    for(int j=0;j<Capacity;j++)
                    {
                        if(entries[j].Challenge!=0 && entries[j].IssuedAt<=issuedAt)
                            entries[j].RttAcked=true;
                    }
                    return true;
                }
            }
            return false;
        }

        internal bool TryMatchEcho(long echo,long now,long maxAgeMs)
        {
            if(echo==0)return false;
            for(int i=0;i<Capacity;i++)
            {
                ref var entry=ref entries[i];
                if(entry.Challenge==echo && !entry.EchoAcked && now-entry.IssuedAt<=maxAgeMs)
                {
                    long issuedAt=entry.IssuedAt;
                    for(int j=0;j<Capacity;j++)
                    {
                        if(entries[j].Challenge!=0 && entries[j].IssuedAt<=issuedAt)
                            entries[j].EchoAcked=true;
                    }
                    return true;
                }
            }
            return false;
        }
    }

    internal sealed class PriorityDatagramQueue
    {
        private readonly Channel<(uint Destination,ushort From,ushort To,byte[] Bytes)> probes=
            Channel.CreateBounded<(uint,ushort,ushort,byte[])>(new BoundedChannelOptions(16)
                { SingleReader=true, FullMode=BoundedChannelFullMode.DropOldest });
        private readonly Channel<(uint Destination,ushort From,ushort To,byte[] Bytes)> data=
            Channel.CreateBounded<(uint,ushort,ushort,byte[])>(new BoundedChannelOptions(64)
                { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
        private readonly Channel<bool> signal=
            Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
                { SingleReader=true, FullMode=BoundedChannelFullMode.DropWrite });

        internal void EnqueueProbe((uint Destination,ushort From,ushort To,byte[] Bytes) item)
        {
            probes.Writer.TryWrite(item);
            signal.Writer.TryWrite(true);
        }

        internal bool TryEnqueueData((uint Destination,ushort From,ushort To,byte[] Bytes) item)
        {
            if(!data.Writer.TryWrite(item))return false;
            signal.Writer.TryWrite(true);
            return true;
        }

        internal async ValueTask<(uint Destination,ushort From,ushort To,byte[] Bytes)> ReadNextAsync(CancellationToken ct)
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                while(signal.Reader.TryRead(out _)) {}
                if(probes.Reader.TryRead(out var probe))return probe;
                if(data.Reader.TryRead(out var frame))return frame;
                if(!await signal.Reader.WaitToReadAsync(ct))
                    throw new OperationCanceledException(ct);
            }
        }
    }

    private sealed class Path(int index,int lane,RelayDiscovery.Endpoint ep,Peer peer)
    {
        internal readonly int Index=index, Lane=lane;
        internal readonly RelayDiscovery.Endpoint Endpoint=ep;
        internal readonly Peer Peer=peer;
        internal readonly PriorityDatagramQueue Queue=new();
        internal readonly ProbeWindow Probes=new();
        internal long Echo, Drops;
        internal readonly PathSample Sample=new();
        internal long LastConfirm=-100000;
        internal bool Valid=>Environment.TickCount64-Interlocked.Read(ref LastConfirm)<=FreshMs;
    }
    private sealed class Guest(UdpClient socket, bool redundantSend) : IDisposable
    {
        internal readonly UdpClient Socket=socket;
        internal readonly object Gate=new();
        internal readonly bool Redundant=redundantSend;
        internal readonly HostProbeWindow[] Probes=[new(),new(),new(),new()];
        internal readonly long[] Confirm=[-100000,-100000,-100000,-100000];
        internal readonly SequenceWindow Seen=new();
        internal long TxSequence;
        internal readonly LaneChoice Choice=new();
        internal readonly PathSample[] Samples=[new(),new(),new(),new()];
        internal bool Valid(int index)=>Environment.TickCount64-Interlocked.Read(ref Confirm[index])<=FreshMs;
        public void Dispose()=>Socket.Dispose();
    }

    // Exact duplicate rejection, allowing ordinary cross-link reordering.
    internal sealed class SequenceWindow
    {
        private ulong most, window;
        internal bool Accept(ulong value)
        {
            if(value==0) return false;
            lock(this)
            {
                if(value>most)
                {
                    ulong gap=value-most;
                    window=gap>=64?1:(window<<(int)gap)|1;
                    most=value; return true;
                }
                ulong behind=most-value;
                if(behind>=64 || (window & (1UL<<(int)behind))!=0) return false;
                window|=1UL<<(int)behind;return true;
            }
        }
    }
    private bool duplicating;
    private readonly SequenceWindow hostSeen=new();
    private static byte[] Frame(byte[] payload, ulong number)
    {
        var frame=new byte[payload.Length+Header];
        BinaryPrimitives.WriteUInt32LittleEndian(frame,0x53425433);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(4),number);
        payload.CopyTo(frame,Header);
        return frame;
    }
    private bool Decode(byte[] data,SequenceWindow seen)
    {
        if(data.Length is <Header or >1400+Header ||
          BinaryPrimitives.ReadUInt32LittleEndian(data)!=0x53425433) return false;
        if(seen.Accept(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4)))) return true;
        Interlocked.Increment(ref duplicates);
        return false;
    }

    internal async Task Run(bool sendRedundant,CancellationToken ct)
    {
        duplicating=sendRedundant;
        using var life=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop=life.Token;
        using var udp=host?null:CreateLoopbackUdp(port);
        lock(_directGate)
        {
            _directClosed=false;
            _directStop=stop;
            _directGuestSocket=udp;
        }
#if STS2_DIRECT_LAB
        lock(_labGate)
        {
            _labStop=stop;
            _labGuestSocket=udp;
        }
#endif
        var identity=new Peer.PeerIdentity(host?HostIp:0);
        paths=endpoints.Select((e,i)=>new Path(i,e.Key[0]-'0' ,e.Endpoint,
            new Peer(name+"-b"+e.Key[2..],secret,identity,token,report))).ToArray();
        var loops=new ConcurrentBag<Task>();
        void Start(Task t)=>loops.Add(t);
        foreach(var path in paths)
        {
            path.Peer.Datagram+=(from,sp,dp,bytes)=>Receive(path,from,sp,dp,bytes,udp,Start,stop);
            Start(path.Peer.RunBondLink(path.Endpoint.Uri,path.Endpoint.Discovered,stop));
            Start(Writer(path,stop));
        }
        if (!host) Start(ReceiveLocal(udp!,stop));
        var critical=loops.ToArray();
        var watchdog=Watch(stop);
        loops.Add(watchdog);
        try
        {
            await await Task.WhenAny(critical.Append(watchdog));
        }
        finally
        {
            await life.CancelAsync();
            ManagedDirectLane[] activeDirect;
            lock(_directGate)
            {
                _directClosed=true;
                activeDirect=_direct.Values.ToArray();
                _direct.Clear();
            }
            foreach(var lane in activeDirect) await lane.DisposeAsync();
#if STS2_DIRECT_LAB
            DirectLaneLab? labLane;
            lock(_labGate) { labLane=_lab; _lab=null; }
            if(labLane is not null) await labLane.DisposeAsync();
#endif
            try{await Task.WhenAll(loops);}catch when(stop.IsCancellationRequested){}
            foreach(var g in guests.Values)g.Dispose();
            foreach(var p in paths)p.Peer.Dispose();
        }
    }

    private async Task Watch(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            foreach(var p in paths.Where(p=>p.Peer.LinkReady))
            {
                if(host)
                {
                    if(p.Peer.Advertised.Task.IsCompletedSuccessfully) ready.TrySetResult();
                }
                else if(p.Peer.VirtualIp!=0)
                {
                    byte[] probe=new byte[17];
                    probe[0]=duplicating?(byte)2:(byte)1;
                    long challenge=Wire.Random64Signed();
                    p.Probes.Record(challenge,Environment.TickCount64);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(1),challenge);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(9),Interlocked.Read(ref p.Echo));
                    p.Queue.EnqueueProbe((HostIp,GuestPort,ProbePort,probe));
                    if(p.Valid) ready.TrySetResult();
                }
            }
            await Task.Delay(500,ct);
        }
    }

    private async Task Writer(Path p,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            var datagram=await p.Queue.ReadNextAsync(ct);
            await p.Peer.SendUdp(datagram.Destination,datagram.From,datagram.To,datagram.Bytes,ct);
        }
    }
    private void Send(uint dest,ushort from,ushort to,byte[] bytes,Guest? g)
    {
        if(bytes.Length>1400 || paths.Length==0) return;
        var frame=Frame(bytes,(ulong)(g is null?Interlocked.Increment(ref seq):Interlocked.Increment(ref g.TxSequence)));
        if(_direct.TryGetValue(dest,out var managed) && managed.TrySend(frame)) return;
#if STS2_DIRECT_LAB
        if(dest==_labRemote && Volatile.Read(ref _lab) is {} lane)
        {
            if(lane.TrySend(frame))return;
            Interlocked.Increment(ref _labRelayFallback);
        }
#endif
        int sent=0;
        var selected=Select(dest,g);
        bool duplicate=g?.Redundant??duplicating;
        bool Push(Path p)
        {
            if(p.Queue.TryEnqueueData((dest,from,to,frame))) { sent++;return true; }
            Interlocked.Increment(ref p.Drops);return false;
        }
        if(selected is not null && Push(selected) && !duplicate)return;
        foreach(var p in paths)
        {
            if(ReferenceEquals(p,selected) || !Viable(p,dest,g))continue;
            if(Push(p) && (!duplicate || sent>=2))break;
        }
        if(sent>1) Interlocked.Increment(ref redundant);
    }

    private async Task ReceiveLocal(UdpClient listener,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet=await listener.ReceiveAsync(ct);
            }
            catch(ObjectDisposedException) when(ct.IsCancellationRequested) { return; }
            catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode) ||
                (e.SocketErrorCode==SocketError.OperationAborted && !ct.IsCancellationRequested))
            { continue; }
            if(packet.RemoteEndPoint.Port==allowed()) Send(HostIp,GuestPort,Game,packet.Buffer,null);
        }
    }

    private async Task Receive(Path path,uint source,ushort sp,ushort dp,byte[] data,
        UdpClient? udp, Action<Task> start,CancellationToken ct)
    {
        if(!host)
        {
            if(source!=HostIp || dp!=GuestPort)return;
            if(sp==ProbePort && data.Length==17 && data[0]==3)
            {
                long now=Environment.TickCount64;
                long challenge=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(1));
                if(path.Probes.TryMatch(challenge,now,FreshMs,out long rtt))
                {
                    path.Sample.Record(rtt,now);
                    long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
                    Interlocked.Exchange(ref path.Echo,echo);
                    Interlocked.Exchange(ref path.LastConfirm,now);
                    var ack=new byte[17]; ack[0]=4;
                    BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(9),echo);
                    path.Queue.EnqueueProbe((HostIp,GuestPort,ProbePort,ack));
                }
            }
            else if(sp==Game && allowed() is >0 and <=65535 && Decode(data,hostSeen))
            {
                int destination=allowed();
                if(destination>0)
                    await TrySendLocal(udp!,data.AsMemory(Header),new IPEndPoint(IPAddress.Loopback,destination),ct);
            }
            return;
        }
        if(sp!=GuestPort || source<0x0a000040 || source>0x0a0000f7) return;
        if(dp==ProbePort && data.Length==17 && data[0]==4 && guests.TryGetValue(source,out var acked))
        {
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            int ix=path.Index;
            lock(acked.Gate)
            {
                long now=Environment.TickCount64;
                if(acked.Probes[ix].TryMatchRtt(echo,now,FreshMs,out long rtt))
                {
                    acked.Samples[ix].Record(rtt,now);
                    Interlocked.Exchange(ref acked.Confirm[ix],now);
                }
            }
        }
        else if(dp==ProbePort && data.Length==17 && data[0] is 1 or 2)
        {
            Guest g;
            lock(guests)
            {
                if(!guests.TryGetValue(source,out g!))
                {
                    if(guests.Count>=184) return;
                    var outgoing=CreateLoopbackUdp(0);
                    outgoing.Connect(IPAddress.Loopback,port);
                    guests[source]=g=new Guest(outgoing,data[0]==2);
                    start(ReceiveHost(g,source,ct));
                }
            }
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            long challenge=Wire.Random64Signed();
            int i=path.Index;
            lock(g.Gate)
            {
                long now=Environment.TickCount64;
                if(g.Probes[i].TryMatchEcho(echo,now,FreshMs))
                {
                    Interlocked.Exchange(ref g.Confirm[i],now);
                }
                g.Probes[i].Record(challenge,now);
            }
            var response=(byte[])data.Clone();response[0]=3;
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(9),challenge);
            path.Queue.EnqueueProbe((source,ProbePort,GuestPort,response));
        }
        else if(dp==Game && guests.TryGetValue(source,out var peer) && Decode(data,peer.Seen))
            await TrySendLocal(peer.Socket,data.AsMemory(Header),null,ct);
    }
    private async Task ReceiveHost(Guest g,uint who,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                var received=await g.Socket.ReceiveAsync(ct);
                Send(who,Game,GuestPort,received.Buffer,g);
            }
            catch(ObjectDisposedException) { return; }
            catch(SocketException e) when(e.SocketErrorCode==SocketError.OperationAborted && ct.IsCancellationRequested) { return; }
            catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode)) {}
        }
    }
}
