using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CustomVnc;

// Speaks RFB, the protocol behind VNC (RFC 6143): signs in, asks for screen changes, decodes them,
// and sends mouse and key events.
class RfbClient : IDisposable
{
    // Raised on the network thread. MainWindow hands them over to the window's own thread.
    public Action<RemoteScreen> ScreenChanged = delegate { };
    public Action<Area> Updated = delegate { };
    public Action<int[], int, int, int, int> CursorChanged = delegate { };   // pixels, width, height, hot spot x and y
    public Action<string> ClipboardReceived = delegate { };
    public Action<Exception> Closed = delegate { };

    public string DesktopName = "";
    public RemoteScreen Screen { get; private set; } = null!;

    const int Raw = 0, CopyRect = 1, Zlib = 6, Zrle = 16, Cursor = -239, DesktopSize = -223, LastRect = -224;

    readonly TcpClient tcp;
    readonly NetworkStream net;
    readonly Stream input;
    readonly BlockingCollection<byte[]> outbox = new BlockingCollection<byte[]>();
    readonly InflateReader zlibStream = new InflateReader(), zrleStream = new InflateReader();
    volatile bool disposed;
    bool small;                       // 16 bits per pixel instead of 32
    readonly byte[] work = new byte[64 * 64 * 4];

    public RfbClient(TcpClient connection)
    {
        tcp = connection;
        tcp.NoDelay = true;           // send key presses at once instead of waiting to fill a packet
        net = tcp.GetStream();
        input = new BufferedStream(net, 1 << 16);
    }

    // ---- Signing in

    // Give a user name to sign in with a Mac account, or leave it empty to use the VNC password.
    public void Handshake(string user, string password, bool compatible, bool fewerColours)
    {
        net.ReadTimeout = 45000;
        string version;
        try { version = Encoding.ASCII.GetString(ReadBytes(12)); }
        catch (IOException)
        {
            throw new Exception("SSH works, but no screen sharing answered on the remote computer. On a Mac, turn it on in System Settings > General > Sharing > Screen Sharing.");
        }
        if (!version.StartsWith("RFB ")) throw new Exception("Port 5900 on the remote computer isn't a VNC server.");
        // Macs announce "003.889", Apple's own variant. Answering 3.8 selects the standard protocol.
        long asked = Environment.TickCount64;
        SendNow(Encoding.ASCII.GetBytes("RFB 003.008\n"));

        int count = ReadByte();
        fastestMs = Environment.TickCount64 - asked;
        if (count == 0) throw new Exception("The remote computer refused the connection: " + ReadText());
        byte[] offered = ReadBytes(count);

        if (user.Length > 0 && Array.IndexOf(offered, (byte)30) >= 0) { SendNow(new byte[] { 30 }); AppleAuth(user, password); }
        else if (user.Length == 0 && Array.IndexOf(offered, (byte)2) >= 0) { SendNow(new byte[] { 2 }); VncAuth(password); }
        else throw new Exception(
            (user.Length > 0
                ? "The remote computer doesn't offer the remote computer account sign-in this viewer knows. Try the VNC password instead."
                : "The remote computer isn't accepting a VNC password. On a Mac, turn it on under the info button beside Screen Sharing, or sign in with a Mac account.")
            + " (It offered: " + string.Join(", ", offered) + ")");

        if (ReadU32() != 0)
        {
            string reason = "";
            try { reason = ReadText(); } catch (IOException) { }
            throw new Exception("The remote computer rejected the sign-in. Check the user name and password. " + reason);
        }

        SendNow(new byte[] { 1 });    // 1 = share the screen, don't disconnect other viewers
        int width = ReadU16(), height = ReadU16();
        ReadBytes(16);                // the server's preferred pixel format, which we replace below
        DesktopName = ReadText();
        Screen = new RemoteScreen(width, height);

        // Ask for 32 bits per pixel, laid out exactly like RemoteScreen.Pixels, or for 16 on a slow link.
        small = fewerColours;
        SendNow(small ? new byte[] { 0, 0, 0, 0, 16, 16, 0, 1, 0, 31, 0, 63, 0, 31, 11, 5, 0, 0, 0, 0 }
                      : new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        // Say which ways of packing the picture we understand, best first.
        int[] encodings = compatible
            ? new[] { Raw, Cursor, DesktopSize }
            : new[] { Zrle, Zlib, CopyRect, Raw, Cursor, DesktopSize, LastRect };
        MemoryStream m = new MemoryStream();
        m.WriteByte(2); m.WriteByte(0);
        PutU16(m, encodings.Length);
        foreach (int e in encodings) PutU32(m, (uint)e);
        SendNow(m.ToArray());
        net.ReadTimeout = Timeout.Infinite;
    }

    // Security type 2. The remote computer sends 16 random bytes; we return them encrypted with the password.
    void VncAuth(string password)
    {
        byte[] challenge = ReadBytes(16), key = new byte[8];
        byte[] typed = Encoding.GetEncoding(28591).GetBytes(password);
        for (int i = 0; i < 8 && i < typed.Length; i++)
            for (int bit = 0; bit < 8; bit++)       // VNC uses each key byte with its bits reversed
                if ((typed[i] & (1 << bit)) != 0) key[i] |= (byte)(0x80 >> bit);
        if (typed.Length == 0) throw new Exception("Enter the VNC password.");
        using (DES des = DES.Create())
        {
            des.Mode = CipherMode.ECB; des.Padding = PaddingMode.None; des.Key = key;
            using (ICryptoTransform t = des.CreateEncryptor()) SendNow(t.TransformFinalBlock(challenge, 0, 16));
        }
    }

    // Security type 30, Apple's own. Both sides agree on a secret (Diffie-Hellman), and the
    // user name and password travel encrypted with it. All of this is also inside the SSH tunnel.
    void AppleAuth(string user, string password)
    {
        int generator = ReadU16(), size = ReadU16();
        if (size < 16 || size > 1024) throw new IOException("Unexpected sign-in key size.");
        BigInteger prime = FromBytes(ReadBytes(size)), serverPublic = FromBytes(ReadBytes(size));
        if (prime < 3) throw new IOException("Unexpected sign-in key.");

        byte[] secret = new byte[size], credentials = new byte[128];
        using (RandomNumberGenerator random = RandomNumberGenerator.Create())
        {
            random.GetBytes(secret);
            random.GetBytes(credentials);
        }
        BigInteger mine = FromBytes(secret);
        byte[] myPublic = ToBytes(BigInteger.ModPow(generator, mine, prime), size);
        byte[] shared = ToBytes(BigInteger.ModPow(serverPublic, mine, prime), size);

        PutCredential(credentials, 0, user, "user name");
        PutCredential(credentials, 64, password, "password");
        byte[] encrypted;
        using (MD5 md5 = MD5.Create())
        using (Aes aes = Aes.Create())
        {
            aes.KeySize = 128; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
            aes.Key = md5.ComputeHash(shared);
            using (ICryptoTransform t = aes.CreateEncryptor()) encrypted = t.TransformFinalBlock(credentials, 0, 128);
        }
        byte[] reply = new byte[128 + size];
        encrypted.CopyTo(reply, 0);
        myPublic.CopyTo(reply, 128);
        SendNow(reply);
    }

    static void PutCredential(byte[] target, int offset, string text, string what)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > 63) throw new Exception("The " + what + " is too long for Screen Sharing (63 bytes at most).");
        bytes.CopyTo(target, offset);
        target[offset + bytes.Length] = 0;
    }

    // BigInteger stores its bytes smallest first with a sign; the network sends them largest first.
    static BigInteger FromBytes(byte[] bigEndian)
    {
        byte[] little = new byte[bigEndian.Length + 1];
        for (int i = 0; i < bigEndian.Length; i++) little[i] = bigEndian[bigEndian.Length - 1 - i];
        return new BigInteger(little);
    }

    static byte[] ToBytes(BigInteger value, int size)
    {
        byte[] little = value.ToByteArray(), big = new byte[size];
        for (int i = 0; i < size && i < little.Length; i++) big[size - 1 - i] = little[i];
        return big;
    }

    // ---- Receiving the picture

    public void Run()
    {
        foreach (ThreadStart loop in new ThreadStart[] { SendLoop, ReceiveLoop, PaceLoop })
            new Thread(loop) { IsBackground = true }.Start();
    }

    void ReceiveLoop()
    {
        try
        {
            ScreenChanged(Screen);
            Show(new Area(0, 0, Screen.Width, Screen.Height));
            while (true)
            {
                int message = ReadByte();
                if (message == 0) ReadUpdate();
                else if (message == 1) { ReadBytes(3); ReadBytes(ReadU16() * 6); }  // colour table, not used
                else if (message == 2) { }                                          // bell
                else if (message == 3) { ReadBytes(3); ClipboardReceived(ReadText()); }
                else throw new IOException("The remote computer sent a message this viewer doesn't know (" + message + ").");
            }
        }
        catch (Exception e) { if (!disposed) Closed(e); }
    }

    void ReadUpdate()
    {
        long started = Stopwatch.GetTimestamp();
        busy = 0;
        PictureStarts();
        ReadByte();
        int count = ReadU16();
        for (int i = 0; i < count; i++)
        {
            int x = ReadU16(), y = ReadU16(), w = ReadU16(), h = ReadU16();
            int encoding = (int)ReadU32();
            if (encoding == LastRect) break;
            if (encoding == Cursor) { ReadCursor(x, y, w, h); continue; }
            if (encoding == DesktopSize)
            {
                Screen = new RemoteScreen(w, h);
                ScreenChanged(Screen);
                wanted = new Area(0, 0, w, h);
                Request(false);
                continue;
            }
            if (x + w > Screen.Width || y + h > Screen.Height) throw new IOException("The remote computer sent a picture outside the screen.");
            byte[] packed = encoding is Zlib or Zrle ? ReadBytes(ReadLength()) : Array.Empty<byte>();
            long decoding = Stopwatch.GetTimestamp();
            if (encoding == Raw) ReadRaw(ReadInto, x, y, w, h);
            else if (encoding == CopyRect) ReadCopy(x, y, w, h);
            else if (encoding == Zlib) { zlibStream.Feed(packed); ReadRaw(zlibStream.ReadInto, x, y, w, h); }
            else if (encoding == Zrle) { zrleStream.Feed(packed); ReadZrle(x, y, w, h); }
            else throw new IOException("The remote computer used a picture format this viewer doesn't know (" + encoding + ").");
            if (packed.Length > 0) busy += Stopwatch.GetTimestamp() - decoding;
            Updated(new Area(x, y, w, h));
        }
        PictureArrived(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        Interlocked.Increment(ref Frames);
        Interlocked.Add(ref DecodeTicks, busy);
    }

    delegate void Reader(byte[] target, int count);

    void ReadRaw(Reader read, int x, int y, int w, int h)
    {
        int size = small ? 2 : 4;
        byte[] line = new byte[w * size];
        for (int row = 0; row < h && w > 0; row++)
        {
            read(line, line.Length);
            int at = (y + row) * Screen.Width + x;
            if (!small) Buffer.BlockCopy(line, 0, Screen.Pixels, at * 4, line.Length);
            else for (int i = 0; i < w; i++) Screen.Pixels[at + i] = Colour(line, i * 2);
        }
    }

    // "This area now looks like that other area", which makes scrolling and moving windows cheap.
    void ReadCopy(int x, int y, int w, int h)
    {
        int fromX = ReadU16(), fromY = ReadU16();
        if (fromX + w > Screen.Width || fromY + h > Screen.Height) throw new IOException("The remote computer copied from outside the screen.");
        for (int i = 0; i < h; i++)
        {
            int row = fromY < y ? h - 1 - i : i;    // go bottom up when the areas could overlap
            Array.Copy(Screen.Pixels, (fromY + row) * Screen.Width + fromX, Screen.Pixels, (y + row) * Screen.Width + x, w);
        }
    }

    // The shape of the remote pointer. Drawing it here makes the pointer move at once,
    // instead of after a round trip over the network.
    void ReadCursor(int hotX, int hotY, int w, int h)
    {
        if (w > 512 || h > 512) throw new IOException("The remote computer sent an impossible pointer.");
        int size = small ? 2 : 4, stride = (w + 7) / 8;
        byte[] colours = ReadBytes(w * h * size), mask = ReadBytes(stride * h);
        int[] pixels = new int[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((mask[y * stride + x / 8] & 0x80 >> x % 8) != 0)
                    pixels[y * w + x] = Colour(colours, (y * w + x) * size) | unchecked((int)0xff000000);
        CursorChanged(pixels, w, h, hotX, hotY);
    }

    // ZRLE: the area is cut into 64 x 64 tiles. Each tile is plain pixels, one colour, a small palette,
    // or runs of the same colour, and the whole thing is then compressed with zlib.
    void ReadZrle(int x, int y, int w, int h)
    {
        InflateReader z = zrleStream;
        int size = small ? 2 : 3;
        int[] palette = new int[128], tile = new int[64 * 64];
        for (int ty = y; ty < y + h; ty += 64)
            for (int tx = x; tx < x + w; tx += 64)
            {
                int tw = Math.Min(64, x + w - tx), th = Math.Min(64, y + h - ty), total = tw * th;
                int kind = z.ReadByte(), colours = kind & 127;
                bool runs = kind >= 128;
                z.ReadInto(work, colours * size);
                for (int i = 0; i < colours; i++) palette[i] = Colour(work, i * size);

                if (!runs && colours == 0)
                {
                    z.ReadInto(work, total * size);
                    for (int i = 0; i < total; i++) tile[i] = Colour(work, i * size);
                }
                else if (!runs && colours == 1) Array.Fill(tile, palette[0], 0, total);
                else if (!runs)
                {
                    if (colours > 16) throw new IOException("Bad picture data (palette).");
                    int bits = colours == 2 ? 1 : colours <= 4 ? 2 : 4, stride = (tw * bits + 7) / 8;
                    z.ReadInto(work, stride * th);
                    for (int r = 0; r < th; r++)
                        for (int c = 0; c < tw; c++)
                        {
                            int shift = 8 - bits - (c * bits) % 8;
                            tile[r * tw + c] = palette[(work[r * stride + c * bits / 8] >> shift) & ((1 << bits) - 1)];
                        }
                }
                else
                    for (int i = 0; i < total; )
                    {
                        int colour, length = 1;
                        bool run = true;
                        if (colours == 0) { z.ReadInto(work, size); colour = Colour(work, 0); }
                        else
                        {
                            int index = z.ReadByte();
                            run = index >= 128;
                            colour = palette[index & 127];
                        }
                        if (run)
                        {
                            int b;
                            do { b = z.ReadByte(); length += b; } while (b == 255 && length <= total);
                        }
                        if (i + length > total) throw new IOException("Bad picture data (run too long).");
                        Array.Fill(tile, colour, i, length);
                        i += length;
                    }

                for (int r = 0; r < th; r++) Array.Copy(tile, r * tw, Screen.Pixels, (ty + r) * Screen.Width + tx, tw);
            }
    }

    int Colour(byte[] b, int i)
    {
        if (!small) return b[i] | b[i + 1] << 8 | b[i + 2] << 16;
        int v = b[i] | b[i + 1] << 8, r = v >> 11, g = v >> 5 & 63, l = v & 31;
        return (r << 3 | r >> 2) << 16 | (g << 2 | g >> 4) << 8 | (l << 3 | l >> 2);
    }

    // ---- Asking for changes
    //
    // The server sends a picture only when asked. Asking again only after a picture has arrived would waste
    // a whole network round trip per picture: at 47 ms, never more than about 18 pictures a second. So when
    // pictures are small, several requests are on their way at once. When pictures are large, the link is
    // the limit, and asking too early would only make them queue up and arrive late. So requests are spaced
    // by the time a picture takes to arrive, and extra ones stop as soon as answers begin to be late.

    const int FrameMs = 16, IdleMs = 200;
    readonly Queue<long> requests = new();    // when each unanswered request was sent; also used as the lock
    Area wanted;
    long busy, lastSent, lastUpdate, pictureStart;
    double transferMs, fastestMs, lateMs;     // fastestMs starts as the round trip measured while signing in
    bool receiving;                           // in the middle of a picture
    bool owed;                                // a picture arrived and nothing has been asked since

    // Counters for the toolbar. Bytes counts what arrives; DecodeTicks is the time spent unpacking it.
    public long Frames, Bytes, DecodeTicks;

    // Asks only for the visible part of the screen, so a hidden display costs no bandwidth.
    public void Show(Area area) { lock (requests) if (area != wanted) { wanted = area; Request(false); } }

    void PictureStarts()
    {
        long now = Environment.TickCount64;
        lock (requests)
        {
            if (now - lastUpdate > IdleMs) requests.Clear();   // it waited for a change, so its timing says nothing
            else if (requests.TryDequeue(out long sent))
            {
                fastestMs = Math.Min(fastestMs, now - sent);
                lateMs = now - sent - fastestMs;
                // Requests that reach the server before anything changes are answered together, with one picture.
                while (transferMs < 50 && requests.TryPeek(out sent) && now - sent > fastestMs + FrameMs) requests.Dequeue();
            }
            lastUpdate = pictureStart = now;
            receiving = owed = true;
        }
    }

    void PictureArrived(double ms)
    {
        lock (requests)
        {
            transferMs = Math.Max(ms, transferMs * 0.8 + ms * 0.2);
            lastUpdate = Environment.TickCount64;
            receiving = false;
        }
        RequestIfDue();
    }

    void PaceLoop()
    {
        while (!disposed) { Thread.Sleep(4); RequestIfDue(); }
    }

    void RequestIfDue()
    {
        long now = Environment.TickCount64;
        lock (requests)
        {
            double transfer = receiving ? Math.Max(transferMs, now - pictureStart) : transferMs;
            double spacing = Math.Max(FrameMs, transfer * 1.1);
            if (now - lastSent < spacing) return;
            // After a silence, nothing is on its way any more, whatever the count says.
            if (!receiving && now - lastUpdate > fastestMs + 2 * FrameMs) requests.Clear();
            bool changing = now - lastUpdate < IdleMs, late = lateMs > 30 + transferMs / 2;
            double most = 1 + Math.Ceiling(fastestMs / spacing);     // enough to cover one round trip
            if (requests.Count == 0 ? owed || changing : changing && !late && requests.Count < most) Request(true);
        }
    }

    void Request(bool onlyChanges)
    {
        lock (requests)
        {
            requests.Enqueue(lastSent = Environment.TickCount64);
            owed = false;
            MemoryStream m = new MemoryStream();
            m.WriteByte(3); m.WriteByte((byte)(onlyChanges ? 1 : 0));
            PutU16(m, wanted.X); PutU16(m, wanted.Y); PutU16(m, wanted.Width); PutU16(m, wanted.Height);
            Queue(m.ToArray());
        }
    }

    // ---- Sending mouse and keys

    public void SendPointer(int x, int y, int buttons)
    {
        Queue(new byte[] { 5, (byte)buttons, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y });
    }

    public void SendKey(uint key, bool down)
    {
        Queue(new byte[] { 4, (byte)(down ? 1 : 0), 0, 0, (byte)(key >> 24), (byte)(key >> 16), (byte)(key >> 8), (byte)key });
    }

    // A separate thread does the sending, so a slow network never freezes the window.
    void Queue(byte[] message) { try { outbox.Add(message); } catch (InvalidOperationException) { } }

    // Some mice report 1000 moves a second. Only the newest position matters, so moves go out at most
    // every 8 ms. Clicks, keys and everything else are sent at once, in order.
    void SendLoop()
    {
        const int moveMs = 8;
        byte[]? move = null;
        int buttons = 0;
        long lastMove = 0;
        try
        {
            while (true)
            {
                int wait = move == null ? Timeout.Infinite : (int)Math.Max(0, lastMove + moveMs - Environment.TickCount64);
                if (outbox.TryTake(out byte[]? m, wait))
                {
                    if (m[0] == 5 && m[1] == buttons) { move = m; continue; }
                    if (m[0] == 5) buttons = m[1];
                    if (move != null && m[0] != 3) { SendNow(move); move = null; }
                    SendNow(m);
                }
                else if (move != null) { SendNow(move); move = null; lastMove = Environment.TickCount64; }
                else return;      // disposed
            }
        }
        catch (Exception) { tcp.Close(); }   // the receiving thread notices and reports it
    }

    void SendNow(byte[] data) { net.Write(data, 0, data.Length); }

    // ---- Reading numbers and text. RFB sends the largest byte first.

    byte[] ReadBytes(int count) { byte[] data = new byte[count]; ReadInto(data, count); return data; }

    void ReadInto(byte[] data, int count)
    {
        Bytes += count;
        for (int got = 0; got < count; )
        {
            int n = input.Read(data, got, count - got);
            if (n <= 0) throw new EndOfStreamException("The remote computer closed the connection.");
            got += n;
        }
    }

    int ReadByte()
    {
        int b = input.ReadByte();
        if (b < 0) throw new EndOfStreamException("The remote computer closed the connection.");
        return b;
    }

    int ReadU16() { return ReadByte() << 8 | ReadByte(); }
    uint ReadU32() { return (uint)ReadU16() << 16 | (uint)ReadU16(); }

    int ReadLength()
    {
        uint n = ReadU32();
        if (n > 256 << 20) throw new IOException("The remote computer sent a message that is too large.");
        return (int)n;
    }

    string ReadText() { return Encoding.UTF8.GetString(ReadBytes(ReadLength())); }

    static void PutU16(Stream s, int v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    static void PutU32(Stream s, uint v) { PutU16(s, (int)(v >> 16)); PutU16(s, (int)(v & 0xffff)); }

    public void Dispose() { disposed = true; outbox.CompleteAdding(); tcp.Close(); }
}
