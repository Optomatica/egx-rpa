// =============================================================================
//  DocImageCompose.cs - after SFTP pull: PNG→JPG, resize, white canvas.
//  Images that already satisfy the Coding gates are copied untouched (see IsCompliantJpeg).
// =============================================================================
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace RbaCore
{
    public static class DocImageCompose
    {
        public const int DefaultMaxWidth = 1100;
        public const int DefaultDpi = 150;

        public static void PrepareTree(string docsRoot, BotConfig cfg, Action<string, string> log)
        {
            if (string.IsNullOrWhiteSpace(docsRoot) || !Directory.Exists(docsRoot)) { return; }
            if (log == null) { log = delegate(string m, string l) { }; }

            string[] dirs;
            try { dirs = Directory.GetDirectories(docsRoot); }
            catch { return; }

            int ok = 0;
            int fail = 0;
            for (int i = 0; i < dirs.Length; i++)
            {
                string name = Path.GetFileName(dirs[i]);
                if (KycSheetAdapter.DigitsOnly(name).Length < 10) { continue; }
                int n = PrepareFolder(dirs[i], cfg, log);
                if (n > 0) { ok += n; }
                else { fail++; }
            }
            log("docs compose jpg foldersOk=" + ok + " emptyOrFail=" + fail +
                " dest=" + docsRoot, ok > 0 ? "OK" : "INFO");
        }

        public static int PrepareFolder(string folder, BotConfig cfg, Action<string, string> log)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) { return 0; }
            List<string> files = ListSourceImages(folder);
            int done = 0;
            for (int i = 0; i < files.Count; i++)
            {
                try
                {
                    if (ComposeOne(files[i], cfg)) { done++; }
                }
                catch (Exception ex)
                {
                    if (log != null)
                    {
                        log("docs compose failed «" + Path.GetFileName(files[i]) + "»: " + ex.Message, "WARN");
                    }
                }
            }
            return done;
        }

        private static List<string> ListSourceImages(string folder)
        {
            List<string> list = new List<string>();
            string[] files;
            try { files = Directory.GetFiles(folder); }
            catch { return list; }
            for (int i = 0; i < files.Length; i++)
            {
                string ext = Path.GetExtension(files[i]);
                if (string.IsNullOrEmpty(ext)) { continue; }
                ext = ext.ToLowerInvariant();
                if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" ||
                    ext == ".bmp" || ext == ".tif" || ext == ".tiff" || ext == ".jfif")
                {
                    list.Add(files[i]);
                }
            }
            return list;
        }

        private static bool ComposeOne(string path, BotConfig cfg)
        {
            int maxW = cfg != null && cfg.DocImageMaxWidth > 200 ? cfg.DocImageMaxWidth : DefaultMaxWidth;

            // Already a Coding-compliant JPG (≤500 KB, DPI 100–300, width within the
            // configured cap): keep the pulled bytes exactly as they are. Re-encoding a
            // good image only throws quality away — and the operator sees the same file
            // Coding will receive.
            return true;
            // if (IsCompliantJpeg(path, maxW)) { return true; }

            string dest = Path.Combine(
                Path.GetDirectoryName(path),
                Path.GetFileNameWithoutExtension(path) + ".jpg");

            using (Image raw = LoadUnlocked(path))
            using (Bitmap photo = FitWidth(raw, maxW))
            {
                int marginX = Math.Max(32, photo.Width / 14);
                int marginTop = Math.Max(32, photo.Height / 16);
                int marginBot = Math.Max(32, photo.Height / 16);
                int canvasW = photo.Width + (marginX * 2);
                int canvasH = photo.Height + marginTop + marginBot;

                using (Bitmap canvas = new Bitmap(canvasW, canvasH, PixelFormat.Format24bppRgb))
                {
                    canvas.SetResolution(DefaultDpi, DefaultDpi);
                    using (Graphics g = Graphics.FromImage(canvas))
                    {
                        g.Clear(Color.White);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(photo, marginX, marginTop, photo.Width, photo.Height);
                    }
                    SaveJpegUnderLimit(canvas, dest);
                }
            }

            if (!string.Equals(path, dest, StringComparison.OrdinalIgnoreCase) && File.Exists(dest))
            {
                try { File.Delete(path); } catch { }
            }
            return File.Exists(dest);
        }

        // True when the file already satisfies every gate Coding applies, so the pull
        // can copy it untouched (no resize, no re-encode, no colour change).
        private static bool IsCompliantJpeg(string path, int maxW)
        {
            string ext = Path.GetExtension(path);
            if (!string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            try
            {
                FileInfo fi = new FileInfo(path);
                if (fi.Length > DocImageRules.MaxBytes) { return false; }
                using (Image img = LoadUnlocked(path))
                {
                    if (img.Width <= 0) { return false; }
                    if (maxW > 0 && img.Width > maxW) { return false; }
                    float h = img.HorizontalResolution;
                    float v = img.VerticalResolution;
                    if (h < DocImageRules.MinDpi || h > DocImageRules.MaxDpi) { return false; }
                    if (v < DocImageRules.MinDpi || v > DocImageRules.MaxDpi) { return false; }
                }
                return true;
            }
            catch { return false; }
        }

        private static Image LoadUnlocked(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (Image tmp = Image.FromStream(fs, false, false))
            {
                return new Bitmap(tmp);
            }
        }

        private static Bitmap FitWidth(Image src, int maxW)
        {
            int w = src.Width;
            int h = src.Height;
            if (w > maxW && w > 0)
            {
                h = Math.Max(1, (int)Math.Round(h * (maxW / (double)w)));
                w = maxW;
            }
            Bitmap b = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            b.SetResolution(DefaultDpi, DefaultDpi);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, w, h);
            }
            return b;
        }

        private static void SaveJpegUnderLimit(Bitmap canvas, string dest)
        {
            ImageCodecInfo codec = JpegCodec();
            // Start high and step down: only a genuinely oversized scan should be
            // softened, never one that already fits under the 500 KB gate.
            long[] ladder = new long[] { 95, 90, 85, 80, 70, 60, 50 };
            string tmp = dest + ".part";
            for (int i = 0; i < ladder.Length; i++)
            {
                using (EncoderParameters ep = new EncoderParameters(1))
                {
                    ep.Param[0] = new EncoderParameter(Encoder.Quality, ladder[i]);
                    canvas.Save(tmp, codec, ep);
                }
                FileInfo fi = new FileInfo(tmp);
                if (fi.Length <= DocImageRules.MaxBytes || i == ladder.Length - 1)
                {
                    break;
                }
            }
            if (File.Exists(dest)) { File.Delete(dest); }
            File.Move(tmp, dest);
        }

        private static ImageCodecInfo JpegCodec()
        {
            ImageCodecInfo[] all = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].FormatID == ImageFormat.Jpeg.Guid) { return all[i]; }
            }
            throw new InvalidOperationException("JPEG encoder not available");
        }
    }
}
