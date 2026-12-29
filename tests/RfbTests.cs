using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Xunit;

namespace CustomVnc.Tests;

public class RfbTests
{
    const int Zlib = 6, Zrle = 16, CursorShape = -239, Resize = -223;

    static async Task<(RfbClient, FakeServer)> Start(int w, int h, bool fewer = false)
    {
        var server = new FakeServer();
        Task<bool> accepted = server.Accept(w, h);
        var client = new RfbClient(server.Connect());
        client.Handshake(FakeServer.User, FakeServer.Password, false, fewer);
        Assert.True(await accepted);
        return (client, server);
    }

    static void WaitFor(Func<bool> done)
    {
        Assert.True(SpinWait.SpinUntil(done, 5000), "Timed out");
    }

    [Theory]
    [InlineData(FakeServer.User, FakeServer.Password, true)]
    [InlineData(FakeServer.User, "wrong", false)]
    [InlineData("", FakeServer.VncPassword, true)]
    [InlineData("", "wrong", false)]
    public async Task SignsInOnlyWithTheRightPassword(string user, string password, bool works)
    {
        using var server = new FakeServer();
        Task<bool> accepted = server.Accept(10, 10);
        using var client = new RfbClient(server.Connect());
        Exception? error = Record.Exception(() => client.Handshake(user, password, false, false));
        Assert.Equal(works, await accepted);
        Assert.Equal(works, error == null);
        if (works) Assert.Equal("Desk", client.DesktopName);
    }

    [Fact]
    public async Task DecodesZlibCopyAndRaw()
    {
        var (client, server) = await Start(40, 30);
        using var _ = client; using var __ = server;
        client.Run();
        int[] expected = Enumerable.Range(0, 1200).Select(i => i * 7919 & 0xffffff).ToArray();
        byte[] bytes = expected.SelectMany(p => BitConverter.GetBytes(p)).ToArray();
        server.Rect(0, 0, 40, 15, Zlib, server.Pack(bytes[..2400]));
        server.Rect(0, 15, 40, 15, Zlib, server.Pack(bytes[2400..]));
        server.Rect(3, 4, 20, 20, 1, FakeServer.U16(1, 2));        // overlapping copy
        server.Rect(0, 0, 2, 1, 0, BitConverter.GetBytes(0x112233), BitConverter.GetBytes(0x445566));
        int[] before = (int[])expected.Clone();
        for (int y = 0; y < 20; y++) Array.Copy(before, (y + 2) * 40 + 1, expected, (y + 4) * 40 + 3, 20);
        expected[0] = 0x112233; expected[1] = 0x445566;
        WaitFor(() => Interlocked.Read(ref client.Frames) == 4);
        Assert.Equal(expected, client.Screen.Pixels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecodesEveryKindOfZrleTile(bool fewer)
    {
        var (client, server) = await Start(64 * 6, 10, fewer);
        using var _ = client; using var __ = server;
        client.Run();
        int red = 0xff0000, green = 0x00ff00, blue = 0x0000ff;
        byte[] C(int c) => fewer ? BitConverter.GetBytes((ushort)((c >> 19 & 31) << 11 | (c >> 10 & 63) << 5 | (c >> 3 & 31)))
                                 : new[] { (byte)c, (byte)(c >> 8), (byte)(c >> 16) };
        var data = new List<byte>();
        void Put(params byte[][] b) { foreach (byte[] x in b) data.AddRange(x); }
        Put(new byte[] { 0 }); for (int i = 0; i < 640; i++) Put(C(i % 2 == 0 ? red : blue));           // plain pixels
        Put(new byte[] { 1 }, C(green));                                                                // one colour
        Put(new byte[] { 2 }, C(red), C(green)); for (int i = 0; i < 80; i++) data.Add(0x0f);           // 2 colours, 1 bit each
        Put(new byte[] { 3 }, C(red), C(green), C(blue)); for (int i = 0; i < 160; i++) data.Add(0x1b & 0xfe); // 0,1,2,2
        Put(new byte[] { 128 }, C(blue), new byte[] { 255, 255, 129 });                                  // 640 long run
        Put(new byte[] { 130 }, C(red), C(blue), new byte[] { 0, 129, 255, 255, 128 });                  // 1 red, 639 blue
        server.Rect(0, 0, 64 * 6, 10, Zrle, server.Pack(data.ToArray()));
        WaitFor(() => Interlocked.Read(ref client.Frames) == 1);
        int At(int tile, int x) => client.Screen.Pixels[3 * 64 * 6 + tile * 64 + x];
        Assert.Equal(new[] { red, blue }, new[] { At(0, 0), At(0, 1) });
        Assert.Equal(green, At(1, 9));
        Assert.Equal(new[] { red, green }, new[] { At(2, 3), At(2, 4) });
        Assert.Equal(new[] { red, green, blue, blue }, new[] { At(3, 0), At(3, 1), At(3, 2), At(3, 3) });
        Assert.Equal(blue, At(4, 63));
        Assert.Equal(red, client.Screen.Pixels[5 * 64]);
        Assert.Equal(blue, client.Screen.Pixels[5 * 64 + 1]);
    }

    [Fact]
    public async Task FollowsResizesAndPointerShapes()
    {
        var (client, server) = await Start(10, 10);
        using var _ = client; using var __ = server;
        int[]? pointer = null;
        client.CursorChanged = (p, w, h, x, y) => pointer = p;
        client.Run();
        server.Rect(1, 0, 2, 1, CursorShape, BitConverter.GetBytes(0x123456), BitConverter.GetBytes(0), new byte[] { 0x80 });
        server.Rect(0, 0, 33, 22, Resize);
        WaitFor(() => client.Screen.Width == 33 && client.Screen.Height == 22);
        Assert.Equal(new[] { unchecked((int)0xff123456), 0 }, pointer);
    }

    [Fact]
    public async Task AsksForTheNextPictureWithoutWaiting()
    {
        // Pictures keep coming while requests are read slowly, so several must be on their way at once.
        var (client, server) = await Start(10, 10);
        using var _ = client; using var __ = server;
        client.Run();
        server.Read(10);
        for (int i = 0; i < 10; i++) { server.Rect(0, 0, 1, 1, 0, new byte[4]); await Task.Delay(20); }
        for (int i = 0; i < 5; i++) Assert.Equal(new byte[] { 3, 1 }, server.Read(10)[..2]);
    }

    [Fact]
    public async Task RejectsPicturesOutsideTheScreen()
    {
        var (client, server) = await Start(10, 10);
        using var _ = client; using var __ = server;
        Exception? error = null;
        client.Closed = e => error = e;
        client.Run();
        server.Rect(5, 5, 6, 6, 0, new byte[144]);
        WaitFor(() => error != null);
    }

    [Theory]
    [InlineData("-oProxyCommand=x")]
    [InlineData("a b@host")]
    [InlineData("")]
    public void RefusesLoginsThatSshCouldMisread(string login) => Assert.ThrowsAny<Exception>(() => SshTunnel.CheckLogin(login));

    [Fact]
    public void MapsKeys()
    {
        Assert.Equal(Keys.Command, Keys.Modifier(Key.LeftCtrl, false, true));
        Assert.Equal(Keys.Control, Keys.Modifier(Key.LWin, false, true));
        Assert.Equal(Keys.Command, Keys.Modifier(Key.LWin, false, false));
        Assert.Equal(Keys.Command, Keys.Modifier(Key.LWin, true, true));       // on a Mac keyboard nothing is swapped
        Assert.Equal((uint)'é', Keys.Lookup(Key.D2, PhysicalKey.Digit2, "é", false, false));
        Assert.Equal((uint)'a', Keys.Lookup(Key.A, PhysicalKey.A, "å", false, true));
        Assert.Equal(0xffbeu, Keys.Lookup(Key.F1, PhysicalKey.F1, null, false, false));
        Assert.Equal(0xffadu, Keys.Lookup(Key.Subtract, PhysicalKey.NumPadSubtract, "-", false, false));
        Assert.Equal(0x010020acu, Keys.FromChar('€'));
    }
}
