using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace ManagedProof;

internal sealed class ManagedDirectPath : IDisposable
{
    private const int Header=9, Tag=16, GameMax=1212, ChallengeSize=16, ChallengeWindow=6;
    private const long HealthyMs=1100, ProbeIntervalMs=250;
    public enum Kind:byte { Probe=1, Echo=2, Game=3 }
    private readonly AesGcm tx, rx;
    private readonly IPEndPoint[] others;
    private IPEndPoint? selected;
    private long rtt=-1;
    internal IPEndPoint? Selected(long now) { lock(gate)return !disposed && now<=validUntil?selected:null; }
    internal long Rtt(long now) { lock(gate)return !disposed && now<=validUntil?rtt:-1; }
    private readonly object gate=new();
    private bool disposed;
    private ulong sent, high, seen;
    private readonly (byte[]? Token,long SentAt)[] challenges=new (byte[]?,long)[ChallengeWindow];
    private int challengeNext;
    private long lastProbe=-10_000, validUntil=-10_000;
    private int ignored;
    public int Rejected=>Volatile.Read(ref ignored);
    public bool Ready(long now){ lock(gate)return !disposed && now<=validUntil; }
    internal int NextProbeDelayMs(long now)
    {
        lock(gate)
        {
            long remaining=ProbeIntervalMs-(now-lastProbe);
            return remaining<=0?0:(int)Math.Min(remaining,ProbeIntervalMs);
        }
    }

    public ManagedDirectPath(IPEndPoint[] remotes, byte[] pairKey, byte[] epoch, bool host)
    {
        if(remotes.Length is <1 or >3 || remotes.Any(ep=>!ManagedStun.ValidCandidate(ep)) || pairKey.Length!=32 || epoch.Length!=32)
            throw new ArgumentException("Private fixture endpoints and fresh 256-bit material required");
        others=remotes;
        tx=Derive(pairKey,epoch,host?"host-to-guest":"guest-to-host");
        rx=Derive(pairKey,epoch,host?"guest-to-host":"host-to-guest");
    }
    private static AesGcm Derive(byte[] key,byte[] epoch,string direction)
    {
        byte[] output=HKDF.DeriveKey(HashAlgorithmName.SHA256,key,32,epoch,
            System.Text.Encoding.ASCII.GetBytes("sts2-direct-peer-v1/"+direction));
        try { return new AesGcm(output,Tag); }
        finally { CryptographicOperations.ZeroMemory(output); }
    }
    private static byte[] Nonce(ulong seq)
    {
        var nonce=new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4),seq);
        return nonce;
    }
    private byte[] Protect(Kind type,ReadOnlySpan<byte> data)
    {
        var packet=new byte[Header+data.Length+Tag];
        if(sent==ulong.MaxValue)throw new InvalidOperationException("Rotate direct-path keys");
        packet[0]=(byte)type;
        ulong n=++sent;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(1),n);
        tx.Encrypt(Nonce(n),data,packet.AsSpan(Header,data.Length),packet.AsSpan(Header+data.Length),packet.AsSpan(0,Header));
        return packet;
    }
    public byte[]? Probe(long now)
    {
        lock(gate)
        {
            if(disposed || now-lastProbe<ProbeIntervalMs)return null;
            lastProbe=now;
            byte[] token=RandomNumberGenerator.GetBytes(ChallengeSize);
            challenges[challengeNext]=(token,now);
            challengeNext=(challengeNext+1)%ChallengeWindow;
            return Protect(Kind.Probe,token);
        }
    }
    public byte[]? Game(byte[] data,long now)
    {
        lock(gate)return !disposed && now<=validUntil && data.Length is >0 and <=GameMax?Protect(Kind.Game,data):null;
    }
    private bool AcceptCounter(ulong n)
    {
        if(n==0)return false;
        if(n>high)
        {
            ulong delta=n-high; seen=delta>=64?1:(seen<<(int)delta)|1;
            high=n;return true;
        }
        ulong behind=high-n;
        if(behind>=64 || (seen&(1UL<<(int)behind))!=0)return false;
        seen|=1UL<<(int)behind;return true;
    }
    private (byte[]?,byte[]?) Ignore(){Interlocked.Increment(ref ignored);return (null,null);}
    public (byte[]? Reply, byte[]? Game) Receive(byte[] packet,IPEndPoint sender,long now)
    {
        if(!ManagedStun.ValidCandidate(sender) || !others.Any(ep=>ep.Address.Equals(sender.Address)) || packet.Length<Header+Tag+1 || packet.Length>Header+Tag+GameMax)
            return Ignore();
        var type=(Kind)packet[0];
        int n=packet.Length-Header-Tag;
        if(type is not (Kind.Game or Kind.Probe or Kind.Echo) ||
           type!=Kind.Game && n!=ChallengeSize) return Ignore();
        var counter=BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(1));
        var plaintext=new byte[n];
        lock(gate)
        {
            if(disposed)return (null,null);
            try
            {
                rx.Decrypt(Nonce(counter),packet.AsSpan(Header,n),packet.AsSpan(Header+n),
                    plaintext,packet.AsSpan(0,Header));
            }
            catch(CryptographicException){return Ignore();}
            if(type==Kind.Game && (!sender.Equals(selected) || now>validUntil))return Ignore();
            if(!AcceptCounter(counter))return Ignore();
            if(type==Kind.Probe)
                return (Protect(Kind.Echo,plaintext),null);
            if(type==Kind.Echo)
            {
                int matched=-1;
                for(int i=0;i<ChallengeWindow;i++)
                {
                    var entry=challenges[i];
                    if(entry.Token is not null && now-entry.SentAt<=HealthyMs &&
                       CryptographicOperations.FixedTimeEquals(plaintext,entry.Token))
                    {
                        matched=i;
                        break;
                    }
                }
                if(matched<0)return Ignore();
                long sentAt=challenges[matched].SentAt;
                for(int i=0;i<ChallengeWindow;i++)
                {
                    if(challenges[i].Token is not null && challenges[i].SentAt<=sentAt)
                        challenges[i]=default;
                }
                selected=sender; rtt=Math.Max(0,now-sentAt);
                validUntil=now+HealthyMs;
            }
            return type==Kind.Game && now<=validUntil?(null,plaintext):(null,null);
        }
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            tx.Dispose();
            rx.Dispose();
        }
    }
}
