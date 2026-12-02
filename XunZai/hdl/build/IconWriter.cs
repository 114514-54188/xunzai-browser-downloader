// 生成多尺寸经典 ICO（BMP 帧，兼容 .NET Framework 的 System.Drawing.Icon 与 Explorer）
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class IconWriter
{
    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static Bitmap Render(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            float pad = Math.Max(0.5f, size * 0.04f);
            float w = size - pad * 2;
            using (var path = RoundedRect(pad, pad, w, w, size * 0.26f))
            {
                var rect = new RectangleF(pad, pad, w, w);
                using (var brush = new LinearGradientBrush(rect,
                    Color.FromArgb(255, 59, 110, 246), Color.FromArgb(255, 124, 77, 255),
                    LinearGradientMode.ForwardDiagonal))
                {
                    g.FillPath(brush, path);
                }
            }

            var pts = new[]
            {
                new PointF(0.56f * size, 0.13f * size),
                new PointF(0.27f * size, 0.56f * size),
                new PointF(0.46f * size, 0.56f * size),
                new PointF(0.41f * size, 0.87f * size),
                new PointF(0.74f * size, 0.43f * size),
                new PointF(0.53f * size, 0.43f * size)
            };
            using (var bolt = new GraphicsPath())
            using (var white = new SolidBrush(Color.White))
            {
                bolt.AddPolygon(pts);
                g.FillPath(white, bolt);
            }
        }
        return bmp;
    }

    /// <summary>把一张 32bpp 位图写成 ICO 的 BMP 帧数据。</summary>
    private static byte[] Frame(Bitmap bmp)
    {
        int size = bmp.Width;
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms);

        int maskStride = ((size + 31) / 32) * 4;

        bw.Write(40);              // biSize
        bw.Write(size);            // biWidth
        bw.Write(size * 2);        // biHeight（XOR + AND）
        bw.Write((short)1);        // biPlanes
        bw.Write((short)32);       // biBitCount
        bw.Write(0);               // biCompression
        bw.Write(size * size * 4 + maskStride * size); // biSizeImage
        bw.Write(0);               // biXPelsPerMeter
        bw.Write(0);               // biYPelsPerMeter
        bw.Write(0);               // biClrUsed
        bw.Write(0);               // biClrImportant

        // XOR：自下而上写 BGRA
        for (int y = size - 1; y >= 0; y--)
        {
            for (int x = 0; x < size; x++)
            {
                Color c = bmp.GetPixel(x, y);
                bw.Write(c.B);
                bw.Write(c.G);
                bw.Write(c.R);
                bw.Write(c.A);
            }
        }

        // AND 掩码：全 0（透明信息交给 alpha 通道）
        var zero = new byte[maskStride * size];
        bw.Write(zero);

        bw.Flush();
        byte[] data = ms.ToArray();
        bw.Dispose();
        return data;
    }

    public static void Write(string path, int[] sizes)
    {
        var blobs = new List<byte[]>();
        foreach (int s in sizes)
        {
            using (var bmp = Render(s))
            {
                blobs.Add(Frame(bmp));
            }
        }

        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)blobs.Count);
            int offset = 6 + 16 * blobs.Count;
            for (int i = 0; i < blobs.Count; i++)
            {
                int s = sizes[i];
                bw.Write((byte)(s >= 256 ? 0 : s));
                bw.Write((byte)(s >= 256 ? 0 : s));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write(blobs[i].Length);
                bw.Write(offset);
                offset += blobs[i].Length;
            }
            foreach (byte[] b in blobs)
            {
                bw.Write(b);
            }
        }
    }
}
