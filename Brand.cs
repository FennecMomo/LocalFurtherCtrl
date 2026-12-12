using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LocalFurtherCtrl;

internal static class Brand
{
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    internal static readonly Bitmap Image = Draw();
    internal static readonly Icon Icon = MakeIcon();

    private static Bitmap Draw()
    {
        var image = new Bitmap(96, 96);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var backdrop = new SolidBrush(Theme.Ink);
        g.FillEllipse(backdrop, 0, 0, 96, 96);
        using var mint = new Pen(Color.FromArgb(128, 230, 208), 6) { LineJoin = LineJoin.Round };
        using var white = new Pen(Color.White, 6) { LineJoin = LineJoin.Round };
        g.DrawRectangle(mint, 13, 20, 47, 34);
        g.FillRectangle(backdrop, 34, 41, 49, 36);
        g.DrawRectangle(white, 35, 42, 47, 34);
        g.DrawLine(mint, 45, 59, 71, 59);
        g.DrawLines(mint, new Point[] { new(62, 50), new(71, 59), new(62, 68) });
        return image;
    }

    private static Icon MakeIcon()
    {
        nint raw = Image.GetHicon();
        try { using var shared = Icon.FromHandle(raw); return (Icon)shared.Clone(); }
        finally { DestroyIcon(raw); }
    }
}
