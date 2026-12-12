using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ManagedProof;

internal static class RelayDiscovery
{
    internal sealed record Endpoint(Uri Uri, bool Discovered);
    private const int MaxResults = 12, MaxHops = 4, MaxSources = 16;
    private static readonly HttpMessageInvoker Http = new(NewPublicHandler());
    private static readonly HttpClient DiscoveryHttp = new(NewPublicHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    internal static HttpMessageInvoker PublicWeb => Http;

    internal static async Task<Endpoint[]> Resolve(IEnumerable<string> configured, CancellationToken ct)
    {
        var roots=configured.Select(Parse).OfType<Uri>().Take(MaxSources).ToArray();
        return (await Task.WhenAll(roots.Select(root=>ResolveRoot(root,ct))))
            .SelectMany(x=>x).GroupBy(x=>x.Uri.AbsoluteUri,StringComparer.Ordinal)
            .Select(x=>x.FirstOrDefault(e=>!e.Discovered)??x.First()).ToArray();
    }

    private static async Task<Endpoint[]> ResolveRoot(Uri root,CancellationToken ct)
    {
        if (Direct(root,true)) return [new(root,false)];
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(4));
        var results=new List<Endpoint>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        try { await Visit(root,timer.Token,seen,results,0); }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested) {}
        return results.ToArray();
    }

    private static Uri? Parse(string? raw)
    {
        if (raw is null || raw.Length is 0 or > 512 || !raw.Contains("://",StringComparison.Ordinal) ||
            raw.IndexOfAny(['\\','@','#'])>=0 || raw.Any(c=>char.IsControl(c)||char.IsWhiteSpace(c)) ||
            !Uri.TryCreate(raw,UriKind.Absolute,out var u) || u.UserInfo.Length!=0 || u.Fragment.Length!=0 ||
            u.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return null;
        try { _=u.IdnHost; } catch (UriFormatException) { return null; }
        return u;
    }

    internal static bool Direct(Uri u,bool configured) => u.Query.Length==0 && u.Port>0 &&
        (u.Scheme is "tcp" or "udp" && u.AbsolutePath is "/" or "" || u.Scheme=="wss" || (configured && u.Scheme=="ws" && u.IsLoopback));

    private static async Task Visit(Uri u, CancellationToken ct,HashSet<string> seen,List<Endpoint> results,int depth)
    {
        if (depth>=MaxHops || results.Count>=MaxResults || seen.Count>=32 || !seen.Add(u.AbsoluteUri)) return;
        ct.ThrowIfCancellationRequested();
        if (Direct(u,false))
        {
            if (!u.IsLoopback && (!IPAddress.TryParse(u.IdnHost,out var literal) || PublicV4(literal)))
                results.Add(new(u,true));
            return;
        }
        string[] candidates;
        try
        {
            if (u.Scheme=="https" && u.Port>0)
                candidates=await ReadHttps(u,ct);
            else if (u.Scheme is "txt" or "srv" && u.Port==-1 && u.Query.Length==0 &&
                     u.HostNameType==UriHostNameType.Dns && u.AbsolutePath is "/" or "")
                candidates=u.Scheme=="txt" ? (await Query(u.IdnHost,16,ct)).SelectMany(Tokens).ToArray()
                    : (await Task.WhenAll(new[]{"tcp","wss","udp"}.Select(async scheme=>
                        (await Query("_easytier._"+scheme+"."+u.IdnHost,33,ct)).Select(x=>scheme+"://"+x))))
                        .SelectMany(x=>x).ToArray();
            else return;
        }
        catch(Exception e) when(e is IOException or InvalidDataException or SocketException or HttpRequestException or
            NetworkInformationException or FormatException or ArgumentException)
        { return; }
        foreach(var candidate in candidates.Order(StringComparer.Ordinal).Take(24))
            if(Parse(candidate) is { } next) await Visit(next,ct,seen,results,depth+1);
    }

    private static string[] Tokens(string value) =>
        value.Split([' ','\t','\r','\n'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);

    private static async Task<string[]> ReadHttps(Uri u,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,u);
        request.Headers.UserAgent.ParseAdd("easytier/2.6.4");
        // Room credentials and identifiers are not sent to catalog providers.
        using var response=await DiscoveryHttp.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if ((int)response.StatusCode is >=300 and <400 &&
            response.Headers.TryGetValues("Location",out var values) && values.FirstOrDefault() is { } location)
        {
            if (Parse(location) is { } target && target.Scheme!="https") return [location];
            if (location.StartsWith("https://",StringComparison.OrdinalIgnoreCase) && Parse(location[8..]) is { } nested)
                return [nested.AbsoluteUri];
            if (!Uri.TryCreate(u,location,out var absolute) || absolute.Scheme!="https") return [];
            var embedded=absolute.Query.TrimStart('?').Split('&').Select(s=>s.Split('=',2))
                .Where(x=>x.Length==2).Select(x=>Uri.UnescapeDataString(x[1]))
                .Where(x=>Parse(x) is { } candidate && candidate.Scheme is "tcp" or "wss" or "udp" or "txt" or "srv").ToArray();
            return embedded.Length>0 ? embedded : [absolute.AbsoluteUri];
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength>8192) return [];
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        byte[] bytes=new byte[8193];
        int n=await stream.ReadAtLeastAsync(bytes,bytes.Length,false,ct);
        if (n==bytes.Length) return [];
        return Tokens(Encoding.UTF8.GetString(bytes,0,n));
    }

    private static SocketsHttpHandler NewPublicHandler() => new()
    {
        AllowAutoRedirect=false, UseProxy=false, UseCookies=false, MaxResponseHeadersLength=16,
        ConnectCallback=async (context,ct)=>new NetworkStream(await OpenPublic(context.DnsEndPoint.Host,context.DnsEndPoint.Port,ct),ownsSocket:true)
    };

    internal static async Task<Socket> OpenPublic(string host,int port,CancellationToken ct)
    {
        var all=await Dns.GetHostAddressesAsync(host,AddressFamily.InterNetwork,ct);
        foreach(var ip in all.Where(PublicV4).Take(4))
        {
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
            try { await socket.ConnectAsync(ip,port,ct); return socket; }
            catch(SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new IOException("Discovery endpoint has no reachable public IPv4 address");
    }

    internal static bool PublicV4(IPAddress address)
    {
        if(address.AddressFamily!=AddressFamily.InterNetwork) return false;
        var a=address.GetAddressBytes();
        return a[0] is >0 and <224 and not 10 and not 127 &&
            !(a[0]==100 && a[1] is >=64 and <=127) &&
            !(a[0]==169 && a[1]==254) && !(a[0]==172 && a[1] is >=16 and <=31) &&
            !(a[0]==192 && ((a[1]==168)||(a[1]==0 && a[2] is 0 or 2)||(a[1]==88 && a[2]==99))) &&
            !(a[0]==198 && (a[1] is 18 or 19 || a[1]==51 && a[2]==100)) &&
            !(a[0]==203 && a[1]==0 && a[2]==113);
    }

    internal static IPAddress[] SelectDnsServers(IEnumerable<IPAddress> candidates,int max=3)
    {
        var v4=new List<IPAddress>();
        var v6=new List<IPAddress>();
        var seen=new HashSet<IPAddress>();
        foreach(var raw in candidates)
        {
            if(raw is null || raw.IsIPv6SiteLocal) continue;
            var addr=raw.IsIPv4MappedToIPv6?raw.MapToIPv4():raw;
            if(addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any) || addr.Equals(IPAddress.None)) continue;
            if(!seen.Add(addr)) continue;
            if(addr.AddressFamily==AddressFamily.InterNetwork) v4.Add(addr);
            else if(addr.AddressFamily==AddressFamily.InterNetworkV6) v6.Add(addr);
        }
        var result=new List<IPAddress>(Math.Min(max,v4.Count+v6.Count));
        int i4=0, i6=0;
        while(result.Count<max && (i4<v4.Count || i6<v6.Count))
        {
            if(i4<v4.Count) result.Add(v4[i4++]);
            if(result.Count<max && i6<v6.Count) result.Add(v6[i6++]);
        }
        return result.ToArray();
    }

    internal static IPAddress[] DiscoverDnsServers()
    {
        NetworkInterface[] interfaces;
        try { interfaces=NetworkInterface.GetAllNetworkInterfaces(); }
        catch(NetworkInformationException) { return []; }
        var candidates=new List<IPAddress>();
        foreach(var nic in interfaces)
        {
            try
            {
                if(nic.OperationalStatus!=OperationalStatus.Up) continue;
                foreach(var dns in nic.GetIPProperties().DnsAddresses)
                    candidates.Add(dns);
            }
            catch(NetworkInformationException) {}
            catch(PlatformNotSupportedException) {}
            catch(NotImplementedException) {}
            catch(SocketException) {}
        }
        return SelectDnsServers(candidates);
    }

    internal static async Task<string[]> Query(string name,ushort type,CancellationToken ct)
    {
        var servers=DiscoverDnsServers();
        foreach(var server in servers)
        {
            using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromMilliseconds(1200));
            try { return await QueryServer(new(server,53),name,type,timer.Token); }
            catch(Exception e) when(!ct.IsCancellationRequested &&
                (e is IOException or SocketException or InvalidDataException or OperationCanceledException)) {}
        }
        return [];
    }

    internal static async Task<string[]> QueryServer(IPEndPoint server,string name,ushort type,CancellationToken ct)
    {
        name=new IdnMapping().GetAscii(name.TrimEnd('.')).ToLowerInvariant();
        if(name.Length is <1 or >253) throw new ArgumentException("Invalid DNS question");
        using var request=new MemoryStream();
        ushort id=(ushort)RandomNumberGenerator.GetInt32(65536);
        request.Write([(byte)(id>>8),(byte)id,1,0,0,1,0,0,0,0,0,0]);
        foreach(string label in name.Split('.'))
        {
            if(label.Length is <1 or >63 || label.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not '-' and not '_'))
                throw new ArgumentException("Invalid DNS label");
            request.WriteByte((byte)label.Length);request.Write(Encoding.ASCII.GetBytes(label));
        }
        request.Write([0,(byte)(type>>8),(byte)type,0,1]); byte[] query=request.ToArray();
        using var udp=new UdpClient(server.AddressFamily);
        ManagedStun.DisableUdpConnReset(udp.Client);
        udp.Connect(server);
        await udp.SendAsync(query,ct);
        var reply=(await udp.ReceiveAsync(ct)).Buffer;
        if (reply.Length>=12 && U16(reply,0)==id && (reply[2]&0x82)==0x82)
        {
            using var tcp=new TcpClient(server.AddressFamily);
            await tcp.ConnectAsync(server.Address,server.Port,ct);
            var stream=tcp.GetStream();
            await stream.WriteAsync(new byte[]{(byte)(query.Length>>8),(byte)query.Length},ct);
            await stream.WriteAsync(query,ct);
            var length=new byte[2]; await stream.ReadExactlyAsync(length,ct);
            int size=U16(length,0);
            if(size is <12 or >8192) throw new InvalidDataException("DNS TCP message length");
            reply=new byte[size]; await stream.ReadExactlyAsync(reply,ct);
        }
        return ReadAnswers(reply,id,name,type);
    }

    private static int U16(byte[] b,int p) => (uint)p+2<=(uint)b.Length?
        BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(p,2)):throw new InvalidDataException("Short DNS packet");

    private static string ReadName(byte[] b,ref int offset)
    {
        var labels=new List<string>(); int p=offset,jumps=0,chars=0;
        bool indirect=false;
        while(p<b.Length)
        {
            int n=b[p++];
            if(n==0) { if(!indirect) offset=p; return string.Join('.',labels).ToLowerInvariant(); }
            if((n&0xc0)==0xc0)
            {
                if (++jumps>16 || p>=b.Length) break;
                int next=((n&63)<<8)|b[p++];
                if(next>=p-2) break;
                if(!indirect) offset=p;
                indirect=true;p=next;continue;
            }
            if(n>63 || p+n>b.Length || (chars+=n+1)>254) break;
            string label=Encoding.ASCII.GetString(b,p,n);
            if(label.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not '-' and not '_')) break;
            labels.Add(label);p+=n;
        }
        throw new InvalidDataException("Invalid DNS name");
    }

    internal static string[] ReadAnswers(byte[] b,ushort id,string name,ushort type)
    {
        if(b.Length is <12 or >8192 || U16(b,0)!=id || (b[2]&0xfa)!=0x80 || U16(b,4)!=1)
            throw new InvalidDataException("Unexpected DNS response");
        int p=12;
        if(ReadName(b,ref p)!=name || U16(b,p)!=type || U16(b,p+2)!=1)
            throw new InvalidDataException("Unexpected DNS question");
        if ((b[3]&15)==3) return [];
        if ((b[3]&15)!=0) throw new InvalidDataException("DNS lookup refused");
        p+=4; int count=U16(b,6);
        if(count>64) throw new InvalidDataException("DNS answer limit");
        var aliases=new Dictionary<string,string>(); var answers=new List<(string,string)>();
        for(int i=0;i<count;i++)
        {
            string owner=ReadName(b,ref p); int kind=U16(b,p), cls=U16(b,p+2), size=U16(b,p+8);
            p+=10; int end=p+size;
            if(end>b.Length) throw new InvalidDataException("Short DNS record");
            if (cls==1 && kind==5)
            {
                int q=p; string alias=ReadName(b,ref q);
                if(q!=end) throw new InvalidDataException("Invalid CNAME record");
                aliases[owner]=alias;
            }
            else if (cls==1 && kind==type && kind==16)
            {
                byte[] buf=new byte[size];
                int written=0;
                while(p<end)
                {
                    int n=b[p++]; if(p+n>end) throw new InvalidDataException("Short TXT segment");
                    Buffer.BlockCopy(b,p,buf,written,n);
                    written+=n; p+=n;
                }
                answers.Add((owner,Encoding.UTF8.GetString(buf,0,written)));
            }
            else if(cls==1 && kind==type && kind==33 && size>=7)
            {
                int port=U16(b,p+4), q=p+6; string target=ReadName(b,ref q);
                if(q!=end) throw new InvalidDataException("Invalid SRV record");
                if(port>0 && target.Length>0) answers.Add((owner,target+":"+port));
            }
            p=end;
        }
        for(int i=0;i<8 && aliases.TryGetValue(name,out var alias);i++) name=alias;
        return answers.Where(x=>x.Item1==name).Select(x=>x.Item2).Distinct().ToArray();
    }
}
