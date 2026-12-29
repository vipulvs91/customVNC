using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace CustomVnc.Tests;

// A minimal VNC server that announces itself the way a Mac does and sends exactly what a test tells it to.
class FakeServer : IDisposable
{
    public const string User = "someone", Password = "right password", VncPassword = "vncpass1";
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly MemoryStream packed = new();
    readonly ZLibStream zlib;
    NetworkStream net = null!;

    public FakeServer() { listener.Start(); zlib = new ZLibStream(packed, CompressionLevel.Fastest); }

    public TcpClient Connect() { var c = new TcpClient(); c.Connect((IPEndPoint)listener.LocalEndpoint); return c; }

    // Runs the server's half of the sign-in. Returns false if the password was wrong.
    public Task<bool> Accept(int width, int height) => Task.Run(() =>
    {
        net = listener.AcceptTcpClient().GetStream();
        Send(Encoding.ASCII.GetBytes("RFB 003.889\n"));
        Read(12);
        Send(new byte[] { 3, 30, 33, 2 });
        bool ok = Read(1)[0] == 30 ? AppleAuth() : VncAuth();
        Send(ok ? new byte[4] : new byte[] { 0, 0, 0, 1, 0, 0, 0, 2, (byte)'n', (byte)'o' });
        if (!ok) return false;
        Read(1);
        Send(U16(width, height).Concat(new byte[16]).Concat(new byte[] { 0, 0, 0, 4 }).Concat(Encoding.ASCII.GetBytes("Desk")).ToArray());
        Read(20);
        Read(1 + 1); Read((Read(2) is var n ? n[0] << 8 | n[1] : 0) * 4);
        return true;
    });

    bool AppleAuth()
    {
        BigInteger p = BigInteger.Pow(2, 521) - 1, secret = new(RandomNumberGenerator.GetBytes(32), true);
        const int size = 66;
        byte[] Big(BigInteger v) => v.ToByteArray(true, true) is var b ? new byte[size - b.Length].Concat(b).ToArray() : b;
        Send(U16(2, size).Concat(Big(p)).Concat(Big(BigInteger.ModPow(2, secret, p))).ToArray());
        byte[] secretText = Read(128), theirs = Read(size);
        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Big(BigInteger.ModPow(new BigInteger(theirs, true, true), secret, p)));
        byte[] plain = aes.DecryptEcb(secretText, PaddingMode.None);
        string Text(int at) => Encoding.UTF8.GetString(plain, at, Array.IndexOf(plain, (byte)0, at) - at);
        return Text(0) == User && Text(64) == Password;
    }

    bool VncAuth()
    {
        byte[] challenge = RandomNumberGenerator.GetBytes(16);
        Send(challenge);
        using var des = DES.Create();
        des.Key = Encoding.ASCII.GetBytes(VncPassword).Select(b => (byte)Enumerable.Range(0, 8).Sum(i => (b >> i & 1) << 7 - i)).ToArray();
        return des.EncryptEcb(challenge, PaddingMode.None).SequenceEqual(Read(16));
    }

    public void Rect(int x, int y, int w, int h, int encoding, params byte[][] body) =>
        Send(new byte[] { 0, 0 }.Concat(U16(1, x, y, w, h)).Concat(U32(encoding)).Concat(body.SelectMany(b => b)).ToArray());

    // One piece of the session-long zlib stream, with its length in front.
    public byte[] Pack(byte[] data)
    {
        packed.SetLength(0);
        zlib.Write(data);
        zlib.Flush();
        return U32((int)packed.Length).Concat(packed.ToArray()).ToArray();
    }

    public void Send(byte[] b) => net.Write(b);
    public byte[] Read(int n) { byte[] b = new byte[n]; net.ReadExactly(b); return b; }
    public static byte[] U16(params int[] v) => v.SelectMany(i => new[] { (byte)(i >> 8), (byte)i }).ToArray();
    public static byte[] U32(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
    public void Dispose() { net?.Dispose(); listener.Stop(); }
}
