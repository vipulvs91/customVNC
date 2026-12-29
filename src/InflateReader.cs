using System;
using System.IO;
using System.IO.Compression;

namespace CustomVnc;

// The remote computer compresses the whole session as one long zlib stream, delivered in pieces. This class accepts
// the pieces and hands out the unpacked bytes.
class InflateReader
{
    class Pieces : Stream
    {
        byte[] data = new byte[0];
        int at;
        public void Add(byte[] more)
        {
            byte[] joined = new byte[data.Length - at + more.Length];
            Buffer.BlockCopy(data, at, joined, 0, data.Length - at);
            Buffer.BlockCopy(more, 0, joined, data.Length - at, more.Length);
            data = joined; at = 0;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, data.Length - at);
            Buffer.BlockCopy(data, at, buffer, offset, n);
            at += n;
            return n;
        }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    readonly Pieces pieces = new();
    DeflateStream? inflate;
    readonly byte[] ready = new byte[1 << 16];   // unpacked but not handed out yet
    int at, end;

    public void Feed(byte[] compressed)
    {
        pieces.Add(compressed);
        if (inflate != null || compressed.Length < 2) return;
        pieces.ReadExactly(new byte[2]);   // skip the zlib header; DeflateStream reads what follows it
        inflate = new DeflateStream(pieces, CompressionMode.Decompress);
    }

    public int ReadByte()
    {
        if (at == end) Refill();
        return ready[at++];
    }

    public void ReadInto(byte[] data, int count)
    {
        for (int got = 0; got < count; )
        {
            if (at == end) Refill();
            int n = Math.Min(count - got, end - at);
            Buffer.BlockCopy(ready, at, data, got, n);
            at += n; got += n;
        }
    }

    void Refill()
    {
        at = 0;
        end = inflate == null ? 0 : inflate.Read(ready, 0, ready.Length);
        if (end <= 0) { end = 0; throw new IOException("The compressed picture ended early. Try compatibility mode."); }
    }
}
