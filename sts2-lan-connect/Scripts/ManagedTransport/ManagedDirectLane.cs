using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
namespace ManagedProof;

internal sealed class ManagedDirectLane : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly ManagedDirectPath _proof;
    private readonly IPEndPoint[] _peers;
    private readonly int _unverifiedTimeoutMs;
    private long _txBytes,_rxBytes;
    internal long Rtt=>_proof.Rtt(Environment.TickCount64);
    internal long TxBytes=>Interlocked.Read(ref _txBytes);
    internal long RxBytes=>Interlocked.Read(ref _rxBytes);
    internal int Paths=>_peers.Length;
    internal bool UsesIPv6=>_proof.Selected(Environment.TickCount64)?.AddressFamily==AddressFamily.InterNetworkV6;
    private readonly CancellationTokenSource _life;
    private readonly object _lifeGate=new();
    private bool _lifeDisposed;
    private int _stopped;
    private int _resourcesDisposed;
    private readonly Task _run;
    private readonly Channel<byte[]> _send=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16) { SingleReader=true });
    private long _tx,_rx;
    internal bool Ready => Volatile.Read(ref _stopped)==0 && !_run.IsCompleted && _proof.Ready(Environment.TickCount64);
    internal bool Finished => _run.IsCompleted;
    internal long Tx => Interlocked.Read(ref _tx);
    internal long Rx => Interlocked.Read(ref _rx);

    internal ManagedDirectLane(IPEndPoint[] endpoints,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient adopted)
        : this(endpoints,key,salt,host,receive,parent,adopted,8000) {}

    internal ManagedDirectLane(IPEndPoint[] endpoints,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient adopted,int unverifiedTimeoutMs)
    {
        _peers=endpoints;
        _udp=adopted;
        _unverifiedTimeoutMs=Math.Max(50,unverifiedTimeoutMs);
        ManagedStun.DisableUdpConnReset(_udp.Client);
        _proof=new ManagedDirectPath(_peers,key,salt,host);
        _life=CancellationTokenSource.CreateLinkedTokenSource(parent);
        _run=Run(receive);
    }
    internal bool TrySend(byte[] payload) =>
        Volatile.Read(ref _stopped)==0 && payload.Length<=1212 && Ready && _send.Writer.TryWrite(payload);

    private void CancelLife()
    {
        lock(_lifeGate)
        {
            if(_lifeDisposed) return;
            try { _life.Cancel(); }
            catch(ObjectDisposedException) {}
        }
    }

    private void DisposeResourcesOnce()
    {
        if(Interlocked.Exchange(ref _resourcesDisposed,1)!=0) return;
        _send.Writer.TryComplete();
        try { _udp.Dispose(); } catch(ObjectDisposedException) {}
        try { _proof.Dispose(); } catch(ObjectDisposedException) {}
        lock(_lifeGate)
        {
            if(!_lifeDisposed)
            {
                _lifeDisposed=true;
                _life.Dispose();
            }
        }
    }

    private async Task TryProbe(byte[] probe,IPEndPoint endpoint,CancellationToken ct)
    {
        try { await _udp.SendAsync(probe,ManagedStun.OnSocket(_udp,endpoint),ct); }
        catch(SocketException) {} // One inaccessible family must not cancel the other.
        catch(ObjectDisposedException) {}
    }

    private async Task Run(Func<byte[],CancellationToken,Task<bool>> receive)
    {
        var token=_life.Token;
        async Task Pump()
        {
            while(!token.IsCancellationRequested)
            {
                UdpReceiveResult datagram;
                try
                {
                    datagram=await _udp.ReceiveAsync(token);
                }
                catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode))
                {
                    continue;
                }
                catch(ObjectDisposedException)
                {
                    return;
                }
                var (reply,game)=_proof.Receive(datagram.Buffer,ManagedStun.Normalize(datagram.RemoteEndPoint),Environment.TickCount64);
                if(reply is not null)
                {
                    try { await _udp.SendAsync(reply,datagram.RemoteEndPoint,token); }
                    catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode)) {}
                    catch(ObjectDisposedException) { return; }
                }
                if(game is not null && await receive(game,token)) {Interlocked.Increment(ref _rx);Interlocked.Add(ref _rxBytes,game.Length);}
            }
        }
        async Task Out()
        {
            long lastVerified=Environment.TickCount64;
            while(!token.IsCancellationRequested)
            {
                long now=Environment.TickCount64;
                if(_proof.Ready(now)) lastVerified=now;
                if(now-lastVerified>=_unverifiedTimeoutMs) return; // stop sending to an unverified endpoint

                if(_proof.Probe(now) is {} probe)
                {
                    var selected=_proof.Selected(now);
                    if(selected is not null) await TryProbe(probe,selected,token);
                    else foreach(var candidate in _peers) await TryProbe(probe,candidate,token);
                }
                for(int i=0;i<16 && _send.Reader.TryRead(out var frame);i++)
                {
                    long sendNow=Environment.TickCount64;
                    if(_proof.Selected(sendNow) is {} target && _proof.Game(frame,sendNow) is {} payload)
                    {
                        try
                        {
                            await _udp.SendAsync(payload,ManagedStun.OnSocket(_udp,target),token);
                            Interlocked.Increment(ref _tx);Interlocked.Add(ref _txBytes,frame.Length);
                        }
                        catch(SocketException e) when(ManagedStun.IsTransientUdpError(e.SocketErrorCode)) {}
                        catch(ObjectDisposedException) { return; }
                    }
                }
                if(_send.Reader.TryPeek(out _)) continue;
                now=Environment.TickCount64;
                if(_proof.Ready(now)) lastVerified=now;
                long untilTimeout=_unverifiedTimeoutMs-(now-lastVerified);
                if(untilTimeout<=0) return;
                int waitMs=Math.Min(_proof.NextProbeDelayMs(now),(int)Math.Min(untilTimeout,250));
                if(waitMs<=0) continue;
                using var wake=CancellationTokenSource.CreateLinkedTokenSource(token);
                wake.CancelAfter(waitMs);
                try
                {
                    if(!await _send.Reader.WaitToReadAsync(wake.Token)) return;
                }
                catch(OperationCanceledException) when(!token.IsCancellationRequested) {}
            }
        }
        var a=Pump();var b=Out();
        try { await await Task.WhenAny(a,b); }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(SocketException) {}  // fixture link failure never tears down the game
        catch(ObjectDisposedException) {}
        finally
        {
            Interlocked.Exchange(ref _stopped,1);
            _send.Writer.TryComplete();
            CancelLife();
            try{await Task.WhenAll(a,b);}
            catch(OperationCanceledException){}
            catch(SocketException){}
            catch(ObjectDisposedException){}
            DisposeResourcesOnce();
        }
    }
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _stopped,1);
        _send.Writer.TryComplete();
        CancelLife();
        try{await _run;}
        catch(OperationCanceledException){}
        catch(SocketException){}
        catch(ObjectDisposedException){}
        finally{DisposeResourcesOnce();}
    }
}
