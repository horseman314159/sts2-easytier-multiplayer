using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
namespace ManagedProof;

// RFC 8489 binding. Only a configured discovery service can nominate our candidate.
internal static class ManagedStun
{
#if STS2_DIRECT_LAB
    internal static IPEndPoint? FixtureServer { get; set; }
    internal static IPEndPoint? FixtureAlternate { get; set; }
    internal static IPEndPoint? FixtureV6 { get; set; }
#endif
    internal static IPEndPoint Normalize(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6?new(endpoint.Address.MapToIPv4(),endpoint.Port):endpoint;
    internal static IPEndPoint OnSocket(UdpClient udp,IPEndPoint ep) =>
        udp.Client.AddressFamily==AddressFamily.InterNetworkV6 && ep.Address.AddressFamily==AddressFamily.InterNetwork
            ? new(ep.Address.MapToIPv6(),ep.Port):ep;
    internal static bool ValidCandidate(IPEndPoint candidate)
    {
        if(candidate.Port is <1024 or >65535) return false;
        var address=Normalize(candidate).Address;
        if(RelayDiscovery.PublicV4(address)) return true;
#if STS2_DIRECT_LAB
        if(FixtureServer is not null && IPAddress.IsLoopback(address)) return true;
#endif
        if(address.AddressFamily!=AddressFamily.InterNetworkV6 || address.ScopeId!=0)return false;
        var b=address.GetAddressBytes();
        // Global unicast only; don't initiate connections to scoped or transition addresses.
        return (b[0]&0xe0)==0x20 && !(b[0]==0x20 && b[1]==0x02) &&
            !(b[0]==0x20 && b[1]==0x01 && b[2]==0x0d && b[3]==0xb8) &&
            !(b[0]==0x3f && b[1]==0xff && (b[2]&0xf0)==0);
    }
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    internal static void DisableUdpConnReset(Socket socket)
    {
        if(!OperatingSystem.IsWindows()) return;
        try { socket.IOControl(SioUdpConnReset,new byte[4],null); }
        catch(SocketException) {}
        catch(PlatformNotSupportedException) {}
        catch(ObjectDisposedException) {}
    }

    internal static bool IsTransientUdpError(SocketError error) =>
        error is SocketError.ConnectionReset or SocketError.ConnectionRefused
            or SocketError.HostUnreachable or SocketError.NetworkUnreachable
            or SocketError.MessageSize or SocketError.WouldBlock
            or SocketError.TryAgain or SocketError.Interrupted
            or SocketError.NoBufferSpaceAvailable;

    internal static UdpClient Bind()
    {
        if(Socket.OSSupportsIPv6)
        {
            UdpClient? dual=null;
            try
            {
                dual=new UdpClient(AddressFamily.InterNetworkV6);
                dual.Client.DualMode=true;
                DisableUdpConnReset(dual.Client);
                dual.Client.Bind(new IPEndPoint(IPAddress.IPv6Any,0));
                return dual;
            }
            catch(SocketException){dual?.Dispose();}
            catch(PlatformNotSupportedException){dual?.Dispose();}
        }
        var udp=new UdpClient(AddressFamily.InterNetwork);
        try
        {
            DisableUdpConnReset(udp.Client);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any,0));
            return udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }
    internal static async Task<Result> Discover(UdpClient udp,CancellationToken ct)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(5600);
        Result first = new(null,0), second = new(null,0), v6 = new(null,0);
        async Task<Result> Probe(IPEndPoint server)
        {
            try { return await Discover(udp,server,budget.Token); }
            catch(OperationCanceledException) when(!ct.IsCancellationRequested){return new(null,0);}
            catch(SocketException){return new(null,0);}
        }
        try
        {
#if STS2_DIRECT_LAB
            if(FixtureServer is {} fixture)
            {
                first=await Probe(fixture);
                if(FixtureAlternate is {} fallback && !fallback.Equals(fixture))
                    second=await Probe(fallback);
                if(FixtureV6 is {} v6Fixture && udp.Client.AddressFamily==AddressFamily.InterNetworkV6)
                    v6=await Probe(v6Fixture);
                return Merge(first,second,v6);
            }
#endif
            // Both names are original EasyTier default discovery providers.
            var v6Lookup = udp.Client.AddressFamily==AddressFamily.InterNetworkV6
                ? ResolveV6(budget.Token) : Task.FromResult<IPEndPoint?>(null);
            var resolutions = new[]{"stun.miwifi.com","stun.chat.bilibili.com"}
                .Select(host=>Resolve(host,budget.Token)).ToArray();
            await Task.WhenAll(resolutions);
            var addresses=resolutions.Select(t=>t.Result).OfType<IPEndPoint>().Distinct().ToArray();
            if(addresses.Length>0) first=await Probe(addresses[0]);
            if(addresses.Length>1) second=await Probe(addresses[1]);
            if(await v6Lookup is {} ipv6) v6=await Probe(ipv6);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        catch(SocketException){}
        return Merge(first,second,v6);
    }
    private static async Task<IPEndPoint?> Resolve(string name,CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(800);
            var address=(await Dns.GetHostAddressesAsync(name,AddressFamily.InterNetwork,timeout.Token))
                .FirstOrDefault(RelayDiscovery.PublicV4);
            return address is null ? null : new(address,3478);
        }
        catch(SocketException){return null;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
    }
    private static async Task<IPEndPoint?> ResolveV6(CancellationToken ct)
    {
        using var lookup=CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(1300);
        try
        {
            var entries=await RelayDiscovery.Query("stun-v6.easytier.cn",16,lookup.Token);
            foreach(var token in entries.Take(4).SelectMany(x=>x.Split(new[]{',',' ','\n','\r',';'},StringSplitOptions.RemoveEmptyEntries)).Take(6))
            {
                var candidate=token.Contains("://",StringComparison.Ordinal)?token:"udp://"+token;
                if(!Uri.TryCreate(candidate,UriKind.Absolute,out var uri) ||
                    uri.Scheme is not ("udp" or "stun") || uri.UserInfo.Length!=0 ||
                    uri.AbsolutePath is not ("" or "/") || uri.Query.Length!=0 || uri.Fragment.Length!=0) continue;
                int port=uri.Port<0?3478:uri.Port;
                var addresses=await Dns.GetHostAddressesAsync(uri.IdnHost.Trim('[',']'),AddressFamily.InterNetworkV6,lookup.Token);
                var endpoint=addresses.Select(a=>new IPEndPoint(a,port)).FirstOrDefault(ValidCandidate);
                if(endpoint is not null)return endpoint;
            }
        }
        catch(Exception e) when(e is SocketException or IOException or ArgumentException ||
            e is OperationCanceledException && !ct.IsCancellationRequested) {}
        return null;
    }
    private static Result Merge(Result a,Result b,Result ipv6)
    {
        var primary=a.Candidate??b.Candidate;
        var alternate=a.Candidate is not null && b.Candidate is not null && !a.Candidate.Equals(b.Candidate) ? b.Candidate : null;
        string hint = primary is null ? "未测到 UDP 映射" : a.Candidate is null || b.Candidate is null
            ? "仅一个地址发现点有结果" : alternate is null ? "两个发现点的映射一致" : "映射随目的地变化";
        return new(primary,a.Rejected+b.Rejected+ipv6.Rejected,alternate,hint,ipv6.Candidate);
    }
    private const uint Cookie=0x2112a442;
    internal record Result(IPEndPoint? Candidate,int Rejected,IPEndPoint? Alternate=null,string Hint="未测到",IPEndPoint? V6=null);
    internal static async Task<Result> Discover(UdpClient udp,IPEndPoint server,CancellationToken life)
    {
        if(!ValidCandidate(server)) return new(null,0);
        byte[] request=new byte[20]; request[1]=1;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4),Cookie);
        RandomNumberGenerator.Fill(request.AsSpan(8));
        int rejected=0;
        for(int attempt=0;attempt<2;attempt++)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(life);
            deadline.CancelAfter(500*(attempt+1));
            try
            {
                await udp.SendAsync(request,OnSocket(udp,server),deadline.Token);
                for(int i=0;i<16;i++)
                {
                    UdpReceiveResult datagram;
                    try
                    {
                        datagram=await udp.ReceiveAsync(deadline.Token);
                    }
                    catch(SocketException e) when(IsTransientUdpError(e.SocketErrorCode))
                    {
                        if(e.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable)
                            break;
                        continue;
                    }
                    var ep=server.Equals(Normalize(datagram.RemoteEndPoint))?Decode(datagram.Buffer,request.AsSpan(8)):null;
                    if(ep?.Address.AddressFamily!=server.Address.AddressFamily)ep=null;
                    if(ep is not null)return new(ep,rejected);
                    rejected++;
                }
            }
            catch(OperationCanceledException) when(!life.IsCancellationRequested){}
            catch(SocketException e) when(e.SocketErrorCode is SocketError.NetworkUnreachable
                or SocketError.HostUnreachable or SocketError.AddressFamilyNotSupported)
            {
                break;
            }
            catch(SocketException){}
        }
        return new(null,rejected);
    }
    private static bool IsAllowedBindingAttribute(int type) =>
        type is 0x0001 // MAPPED-ADDRESS (RFC 3489/5389)
            or 0x0004  // SOURCE-ADDRESS (RFC 3489)
            or 0x0005  // CHANGED-ADDRESS (RFC 3489)
            or 0x0008  // MESSAGE-INTEGRITY (RFC 5389)
            or 0x000B  // OTHER-ADDRESS (RFC 5780)
            or 0x001C  // MESSAGE-INTEGRITY-SHA256 (RFC 8489)
            or 0x0026  // PADDING (RFC 5780)
            or 0x0027; // RESPONSE-PORT (RFC 5780)

    internal static IPEndPoint? Decode(ReadOnlySpan<byte> data,ReadOnlySpan<byte> id)
    {
        if(data.Length is <20 or >512 || data[0]!=1 || data[1]!=1 ||
           BinaryPrimitives.ReadUInt32BigEndian(data[4..])!=Cookie ||
           !CryptographicOperations.FixedTimeEquals(data.Slice(8,12),id) ||
           BinaryPrimitives.ReadUInt16BigEndian(data[2..])!=data.Length-20 || (data.Length&3)!=0)return null;
        IPEndPoint? candidate=null;
        Span<byte> mixed=stackalloc byte[16];
        ReadOnlySpan<byte> attr=data[20..];
        while(!attr.IsEmpty)
        {
            if(attr.Length<4)return null;
            int type=BinaryPrimitives.ReadUInt16BigEndian(attr);
            int len=BinaryPrimitives.ReadUInt16BigEndian(attr[2..]);
            int padded=(len+3)&~3;
            if(attr.Length<4+padded)return null;
            if(type==0x0020)
            {
                if(candidate is not null || len<8 || attr[4]!=0)return null;
                var family=attr[5];
                int count=family==1 && len==8?4:family==2 && len==20?16:0;
                if(count==0)return null;
                int port=BinaryPrimitives.ReadUInt16BigEndian(attr[6..])^(int)(Cookie>>16);
                BinaryPrimitives.WriteUInt32BigEndian(mixed,Cookie);
                id.CopyTo(mixed[4..]);
                for(int i=0;i<count;i++)mixed[i]^=attr[8+i];
                var ip=new IPAddress(mixed[..count]);
                var mapped = new IPEndPoint(ip,port);
                if(!ValidCandidate(mapped))return null;
                candidate=mapped;
            }
            else if(type<0x8000 && !IsAllowedBindingAttribute(type))return null;
            attr=attr[(4+padded)..];
        }
        return candidate;
    }
}
