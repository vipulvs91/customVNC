using System.IO;

namespace CustomVnc;

// A rectangle of the remote screen, in pixels.
readonly record struct Area(int X, int Y, int Width, int Height);

// The latest picture of the remote screen. The network thread writes it; ScreenView copies from it.
class RemoteScreen
{
    public readonly int Width, Height;
    public readonly int[] Pixels;     // one int per pixel, 0x00RRGGBB

    public RemoteScreen(int width, int height)
    {
        if (width < 1 || height < 1 || width > 16384 || height > 16384)
            throw new IOException("The remote computer reported an impossible screen size: " + width + " x " + height);
        Width = width; Height = height;
        Pixels = new int[width * height];
    }
}
