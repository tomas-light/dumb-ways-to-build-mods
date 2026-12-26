using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace BuildTogether;

internal readonly record struct Endpoint(ushort Port, byte[] Id)
{
#if LAB
    public static Endpoint Parse(string line)
    {
        var values = line.Split(' ');
        var id = Convert.FromHexString(values[1]);
        if (id.Length != 8) throw new InvalidDataException("Unexpected room ticket");
        return new Endpoint(ushort.Parse(values[0]), id);
    }
    public string Encode() => $"{Port} {Convert.ToHexString(Id)}";
#endif
}

// Steam carries only the guest's Fusion datagrams. Both ends bind exclusively to loopback.
internal sealed class SteamLink : IDisposable
{
    private const int Header = 21;
    private const byte Hello = 1, Accept = 2, Confirm = 3, Payload = 4, Close = 5;
    private readonly byte[] send = new byte[4096], receive = new byte[4096];
    private readonly SteamChannel channel;
    private readonly Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly ulong localNonce;
    private readonly bool host;
    private readonly Action<IntPtr,int> handler;
    private EndPoint peer;
    private ulong remoteNonce;
    private float nextHello;
    public bool Ready { get; private set; }
    public int PacketsReceived { get; private set; }
    public string Describe() => channel.Describe();
    public Endpoint GuestTarget => new((ushort)((IPEndPoint)udp.LocalEndPoint).Port, BitConverter.GetBytes(remoteNonce));

    public SteamLink(ulong friend, Endpoint? guestPort)
    {
        host = guestPort.HasValue;
        channel = new SteamChannel(friend, host);
        handler = Receive;
        udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Blocking = false;
        udp.ReceiveBufferSize = 1 << 20;
        if (guestPort is Endpoint endpoint) peer = new IPEndPoint(IPAddress.Loopback, endpoint.Port);
        localNonce = BitConverter.ToUInt64(guestPort?.Id ?? RandomNumberGenerator.GetBytes(8));
        // Wire version for Steam build 27396498, Fusion 2.0.12.
        BinaryPrimitives.WriteUInt32LittleEndian(send, 0x01425744);
        BinaryPrimitives.WriteUInt64LittleEndian(send.AsSpan(5), localNonce);
    }

    public void Pump(float now)
    {
        channel.Read(handler);
        if (!Ready && now >= nextHello)
        {
            Send(Hello);
            nextHello = now + 1;
        }
        if (!Ready) return;
        for (int i = 0; i < 128 && udp.Available > 0; i++)
        {
            EndPoint source = new IPEndPoint(IPAddress.Loopback, 0);
            int count = udp.ReceiveFrom(send, Header, send.Length - Header, SocketFlags.None, ref source);
            peer ??= source;
            if (count > 0 && peer.Equals(source)) Send(Payload, count);
        }
    }

    private void Send(byte type, int size = 0)
    {
        send[4] = type;
        BinaryPrimitives.WriteUInt64LittleEndian(send.AsSpan(13), remoteNonce);
        channel.Send(send, Header + size, type != Payload);
    }

    private void Receive(IntPtr ptr, int length)
    {
        if (length < Header) return;
        Marshal.Copy(ptr, receive, 0, length);
        if (BinaryPrimitives.ReadUInt32LittleEndian(receive) != 0x01425744) return;
        var sender = BinaryPrimitives.ReadUInt64LittleEndian(receive.AsSpan(5));
        var echo = BinaryPrimitives.ReadUInt64LittleEndian(receive.AsSpan(13));
        if (sender == 0 || (Ready && sender != remoteNonce)) return;
        switch (receive[4])
        {
            case Hello when host:
                remoteNonce = sender;
                Send(Accept);
                break;
            case Accept when !host && echo == localNonce:
                remoteNonce = sender;
                Send(Confirm);
                Ready = true;
                break;
            case Confirm when host && echo == localNonce && sender == remoteNonce:
                Ready = true;
                break;
            case Payload when Ready && echo == localNonce && peer != null && length > Header:
                udp.SendTo(receive, Header, length - Header, SocketFlags.None, peer);
                PacketsReceived++;
                break;
            case Close when Ready && echo == localNonce:
                throw new IOException("Peer left the room");
        }
    }

    public void Dispose()
    {
        try { if (Ready) Send(Close); }
        catch (IOException) { }
        finally { udp.Dispose(); channel.Dispose(); }
    }
}
