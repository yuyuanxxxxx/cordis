// Build-time helper: converts a PNG into a multi-size .ico (PNG-compressed
// entries, 16/24/32/48/64/128/256). Compiled with Roslyn csc.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

internal static class MakeIco
{
    private static void Main(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("usage: make-ico <input.png> <out.ico>");
        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        using (var src = new Bitmap(args[0]))
        {
            var blobs = new List<byte[]>();
            foreach (int s in sizes)
            {
                using (var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(src, 0, 0, s, s);
                    }
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        blobs.Add(ms.ToArray());
                    }
                }
            }
            using (var fs = File.Create(args[1]))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((short)0); // reserved
                bw.Write((short)1); // type: icon
                bw.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int s = sizes[i];
                    bw.Write((byte)(s == 256 ? 0 : s)); // width; 0 = 256
                    bw.Write((byte)(s == 256 ? 0 : s)); // height
                    bw.Write((byte)0); // palette
                    bw.Write((byte)0); // reserved
                    bw.Write((short)1); // planes
                    bw.Write((short)32); // bpp
                    bw.Write(blobs[i].Length);
                    bw.Write(offset);
                    offset += blobs[i].Length;
                }
                foreach (byte[] blob in blobs) bw.Write(blob);
            }
        }
        Console.WriteLine("icon written: " + args[1]);
    }
}
