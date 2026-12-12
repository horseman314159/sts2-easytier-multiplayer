using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace ManagedProof;

// In-process transport entry point. The caller owns its session cancellation.
// Not the game lobby, the Steam invite layer, or a publisher package.
internal static class LoopbackTransport
{
    internal const ushort GamePort=33771;
    internal const uint HostIp=0x0a000001;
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

    internal static async Task RunAsync(string network,string secret,uint ownIp,int localPort,Uri relay,
        Action<string>? report,Action<Peer>? started,CancellationToken cancellation,
        Func<int>? allowedSource = null, bool verifyRoute = false, string nodeToken = "sts2-managed-proof", bool discovered=false)
    {
        bool host=ownIp==HostIp;
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var ct=linked.Token;
        using var peer=new Peer(network,secret,ownIp,nodeToken,report);
        using (var connect=CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(8));
            await peer.Connect(relay,connect.Token,discovered);
        }
        using var guestSocket=host?null:CreateLoopbackUdp(localPort);
        var hostSockets=new Dictionary<(uint,ushort),(UdpClient Socket,long Seen)>();
        IPEndPoint? guestGame=null;
        ushort virtualGuestPort=44001;
        const ushort checkPort=33772;
        var pong=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nonce=System.Security.Cryptography.RandomNumberGenerator.GetBytes(24);
        var loops=new List<Task>();
        peer.Datagram += async (ip,sport,dport,buffer)=>
        {
            if (host)
            {
                if (verifyRoute && dport==checkPort && buffer.Length==nonce.Length)
                {
                    await peer.SendUdp(ip,checkPort,sport,buffer,ct);
                    return;
                }
                if (dport!=GamePort) return;
                var now=Environment.TickCount64;
                if (!hostSockets.TryGetValue((ip,sport),out var mapping))
                {
                    foreach(var old in hostSockets.Where(x=>now-x.Value.Seen>45000).ToArray())
                    {
                        hostSockets.Remove(old.Key);
                        old.Value.Socket.Dispose();
                    }
                    loops.RemoveAll(t=>t.IsCompletedSuccessfully);
                    if (hostSockets.Count>=48) return;
                    var socket=CreateLoopbackUdp(0);
                    socket.Connect(IPAddress.Loopback,localPort);
                    mapping=(socket,now);
                    loops.Add(Task.Run(async ()=>{
                        while (!ct.IsCancellationRequested)
                        {
                            UdpReceiveResult got;
                            try { got=await socket.ReceiveAsync(ct); }
                            catch(ObjectDisposedException) { return; }
                            catch(OperationCanceledException) when(ct.IsCancellationRequested) { return; }
                            catch(SocketException e) when(e.SocketErrorCode==SocketError.OperationAborted) { return; }
                            catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode))
                            { continue; }
                            if (got.Buffer.Length<=1400) await peer.SendUdp(ip,GamePort,sport,got.Buffer,ct);
                        }
                    }));
                }
                hostSockets[(ip,sport)] = (mapping.Socket,now);
                try { await mapping.Socket.SendAsync(buffer,ct); }
                catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode) || e.SocketErrorCode==SocketError.OperationAborted) {}
                catch(ObjectDisposedException) {}
            }
            else if (verifyRoute && ip==HostIp && sport==checkPort && dport==virtualGuestPort &&
                     System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(buffer,nonce))
                { report?.Invoke("bidirectional readiness confirmed"); pong.TrySetResult(); }
            else if (ip==HostIp && sport==GamePort && dport==virtualGuestPort)
            {
                int allowedPort=allowedSource?.Invoke() ?? 0;
                var target=allowedSource is null ? Volatile.Read(ref guestGame)
                    : allowedPort is >0 and <=65535 ? new IPEndPoint(IPAddress.Loopback,allowedPort) : null;
                if (target is not null)
                {
                    try { await guestSocket!.SendAsync(buffer,target,ct); }
                    catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode) || e.SocketErrorCode==SocketError.OperationAborted) {}
                    catch(ObjectDisposedException) {}
                }
            }
        };
        Task guestLoop=host?Task.Delay(Timeout.Infinite,ct):Task.Run(async ()=>
        {
            var lastReport=0L;
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult got;
                try { got=await guestSocket!.ReceiveAsync(ct); }
                catch(ObjectDisposedException) when(ct.IsCancellationRequested) { return; }
                catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode) ||
                    (e.SocketErrorCode==SocketError.OperationAborted && !ct.IsCancellationRequested))
                { continue; }
                if (!peer.Route(HostIp,out _))
                {
                    if (Environment.TickCount64-lastReport>1000) { report?.Invoke("waiting host route"); lastReport=Environment.TickCount64; }
                    continue;
                }
                var current=Volatile.Read(ref guestGame);
                if (allowedSource is not null ? got.RemoteEndPoint.Port!=allowedSource()
                    : current is not null && !current.Equals(got.RemoteEndPoint)) continue;
                if (got.Buffer.Length>1400) continue;
                Volatile.Write(ref guestGame,got.RemoteEndPoint);
                await peer.SendUdp(HostIp,virtualGuestPort,GamePort,got.Buffer,ct);
            }
        });
        var run=peer.Run(relay,ct,discovered);
        try
        {
            if (verifyRoute)
            {
                using var ready=CancellationTokenSource.CreateLinkedTokenSource(ct);
                ready.CancelAfter(TimeSpan.FromSeconds(13));
                await peer.Advertised.Task.WaitAsync(ready.Token);
                if (!host)
                {
                    while (peer.VirtualIp==0 || !pong.Task.IsCompleted)
                    {
                        ready.Token.ThrowIfCancellationRequested();
                        if (run.IsCompleted) await run;
                        if (peer.VirtualIp!=0) await peer.SendUdp(HostIp,virtualGuestPort,checkPort,nonce,ready.Token);
                        await Task.WhenAny(pong.Task,Task.Delay(200,ready.Token));
                    }
                }
            }
            peer.EnableReconnect();
            started?.Invoke(peer);
            await await Task.WhenAny(guestLoop,run);
        }
        catch (OperationCanceledException) when(ct.IsCancellationRequested) {}
        finally
        {
            await linked.CancelAsync();
            try { await Task.WhenAll(run,guestLoop); } catch {}
            foreach(var sock in hostSockets.Values) sock.Socket.Dispose();
            try { await Task.WhenAll(loops); } catch {}
            report?.Invoke($"counters tx={peer.Tx} rx={peer.Rx} rejected={peer.Rejected}");
        }
    }
}
