using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ManagedProof;

// EasyTier UDP tunnel framing. Only a configured relay, no listener, STUN,
// incoming endpoint discovery, or hole punching.
internal sealed class UdpRelay : IDisposable
{
    private readonly Socket socket;
    private readonly uint connection=(uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
    private UdpRelay(Socket sock)=>socket=sock;
    internal static IPAddress[] SelectCandidates(IPAddress[] addresses,bool discovered,int max=4)
    {
        var v4=new List<IPAddress>();
        var v6=new List<IPAddress>();
        var seen=new HashSet<IPAddress>();
        foreach(var raw in addresses)
        {
            var ip=raw.IsIPv4MappedToIPv6?raw.MapToIPv4():raw;
            if(discovered && !RelayDiscovery.PublicV4(ip)) continue;
            if(!seen.Add(ip)) continue;
            if(ip.AddressFamily==AddressFamily.InterNetwork) v4.Add(ip);
            else if(ip.AddressFamily==AddressFamily.InterNetworkV6) v6.Add(ip);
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

    internal static async Task<UdpRelay> Open(Uri endpoint,bool discovered,CancellationToken ct)
    {
        var addresses=await Dns.GetHostAddressesAsync(endpoint.IdnHost,ct);
        Exception? failure=null;
        foreach(var ip in SelectCandidates(addresses,discovered,4))
        {
            using var attempt=CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(1));
            var sock=new Socket(ip.AddressFamily,SocketType.Dgram,ProtocolType.Udp);
            ManagedStun.DisableUdpConnReset(sock);
            var link=new UdpRelay(sock);
            try
            {
                await sock.ConnectAsync(new IPEndPoint(ip,endpoint.Port),attempt.Token);
                var nonce=RandomNumberGenerator.GetBytes(8);
                await link.Send(1,nonce,attempt.Token);
                byte[] incoming=new byte[32];
                while(!attempt.IsCancellationRequested)
                {
                    int n=await sock.ReceiveAsync(incoming,SocketFlags.None,attempt.Token);
                    if(n==16 && link.HasHeader(incoming.AsSpan(0,n),2) &&
                       CryptographicOperations.FixedTimeEquals(nonce,incoming.AsSpan(8,8))) return link;
                }
                throw new TimeoutException("No EasyTier UDP handshake response");
            }
            catch(Exception e) when(!ct.IsCancellationRequested &&
                 (e is SocketException or OperationCanceledException or TimeoutException))
            { link.Dispose(); failure=e; }
            catch { link.Dispose(); throw; }
        }
        throw new IOException("Cannot establish configured EasyTier UDP relay",failure);
    }

    private bool HasHeader(ReadOnlySpan<byte> wire, byte type) =>
        wire.Length>=8 && BinaryPrimitives.ReadUInt32LittleEndian(wire)==connection &&
        wire[4]==type && BinaryPrimitives.ReadUInt16LittleEndian(wire[6..])==wire.Length-8;

    private async Task Send(byte flags,ReadOnlyMemory<byte> body,CancellationToken ct)
    {
        var buffer=new byte[8+body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer,connection);
        buffer[4]=flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6),(ushort)body.Length);
        body.CopyTo(buffer.AsMemory(8));
        if(await socket.SendAsync(buffer,SocketFlags.None,ct)!=buffer.Length)
            throw new IOException("Partial UDP datagram");
    }
    internal Task Write(ReadOnlyMemory<byte> body,CancellationToken ct)=>Send(3,body,ct);

    internal async Task<byte[]> Read(CancellationToken ct)
    {
        var packet=new byte[2009];
        while(!ct.IsCancellationRequested)
        {
            int bytes=await socket.ReceiveAsync(packet,SocketFlags.None,ct);
            if(bytes<=2008 && HasHeader(packet.AsSpan(0,bytes),3) && bytes>=24)
                return packet[8..bytes];
            if(bytes==8 && HasHeader(packet.AsSpan(0,bytes),4)) throw new EndOfStreamException("UDP relay closed");
        }
        throw new OperationCanceledException(ct);
    }
    public void Dispose()=>socket.Dispose();
}
