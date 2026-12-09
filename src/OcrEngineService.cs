using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace GameTranslator
{
    public class OcrEngineService
    {
        private OcrEngine _engine;
        private string _langTag;

        public string ActiveLanguage { get { return _langTag; } }

        public OcrEngineService(string languageTag)
        {
            Initialize(languageTag);
        }

        public void Initialize(string languageTag)
        {
            _langTag = string.IsNullOrEmpty(languageTag) ? "ja" : languageTag;
            OcrEngine eng = null;
            try
            {
                var lang = new Language(_langTag);
                if (OcrEngine.IsLanguageSupported(lang))
                    eng = OcrEngine.TryCreateFromLanguage(lang);
            }
            catch { }

            if (eng == null)
            {
                eng = OcrEngine.TryCreateFromUserProfileLanguages();
                if (eng != null) _langTag = eng.RecognizerLanguage.LanguageTag;
            }
            if (eng == null)
            {
                var avail = OcrEngine.AvailableRecognizerLanguages;
                if (avail != null && avail.Count > 0)
                {
                    eng = OcrEngine.TryCreateFromLanguage(avail[0]);
                    _langTag = avail[0].LanguageTag;
                }
            }
            if (eng == null)
                throw new InvalidOperationException("No Windows OCR language pack installed.");
            _engine = eng;
        }

        private static T AwaitOp<T>(IAsyncOperation<T> op)
        {
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            using (var ev = new ManualResetEventSlim(false))
            {
                op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus status) { ev.Set(); };
                ev.Wait();
                return op.GetResults();
            }
        }

        /// <summary>
        /// Runs Windows OCR with quiet edge padding. Tries 1x native resolution first (Windows OCR degrades
        /// on over-magnified large fonts), and only upscales as fallback for tiny text or empty first pass.
        /// </summary>
        public List<string> RecognizeLines(Bitmap bmp, int targetHeight)
        {
            if (bmp == null || bmp.Width < 4 || bmp.Height < 4) return new List<string>();

            // Pass 1: native 1x with background-matched border padding (best for crisp 1080p/1440p/4K game fonts & tight snips)
            var lines = RunOcrPass(bmp, 1.0, true);
            if (lines.Count > 0) return lines;

            // Pass 2 fallback: upscale if tiny text or 1x returned nothing
            double scale = 1.8;
            if (targetHeight > 0 && bmp.Height < targetHeight)
                scale = Math.Max(1.4, Math.Min(2.2, (double)targetHeight / bmp.Height));
            lines = RunOcrPass(bmp, scale, true);
            if (lines.Count > 0) return lines;

            // Pass 3 fallback: downscale if giant font (> 180px single-line banner)
            if (bmp.Height > 140)
                lines = RunOcrPass(bmp, 0.65, true);
            return lines;
        }

        private List<string> RunOcrPass(Bitmap bmp, double scale, bool addPadding)
        {
            var result = new List<string>();
            int nw = Math.Max(4, (int)Math.Round(bmp.Width * scale));
            int nh = Math.Max(4, (int)Math.Round(bmp.Height * scale));
            int pad = addPadding ? Math.Max(20, Math.Min(48, nh / 3)) : 0;

            using (var work = new Bitmap(nw + pad * 2, nh + pad * 2, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(work))
                {
                    if (pad > 0)
                    {
                        Color bg = SampleEdgeColor(bmp);
                        g.Clear(bg);
                    }
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, pad, pad, nw, nh);
                }

                byte[] bytes;
                using (var ms = new MemoryStream())
                {
                    work.Save(ms, ImageFormat.Bmp);
                    bytes = ms.ToArray();
                }

                using (var ras = new InMemoryRandomAccessStream())
                {
                    using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(bytes);
                        AwaitOp(writer.StoreAsync());
                        writer.DetachStream();
                    }
                    ras.Seek(0);

                    var dec = AwaitOp(BitmapDecoder.CreateAsync(ras));
                    using (var sb = AwaitOp(dec.GetSoftwareBitmapAsync()))
                    {
                        var ocr = AwaitOp(_engine.RecognizeAsync(sb));
                        if (ocr != null && ocr.Lines != null)
                        {
                            foreach (var line in ocr.Lines)
                            {
                                string cleaned = CleanOcrLine(line.Text, _langTag);
                                if (!string.IsNullOrEmpty(cleaned))
                                    result.Add(cleaned);
                            }
                        }
                    }
                }
            }
            return result;
        }

        private static Color SampleEdgeColor(Bitmap bmp)
        {
            try
            {
                int w = bmp.Width;
                int h = bmp.Height;
                Color c1 = bmp.GetPixel(Math.Min(1, w - 1), Math.Min(1, h - 1));
                Color c2 = bmp.GetPixel(Math.Max(0, w - 2), Math.Min(1, h - 1));
                Color c3 = bmp.GetPixel(Math.Min(1, w - 1), Math.Max(0, h - 2));
                Color c4 = bmp.GetPixel(Math.Max(0, w - 2), Math.Max(0, h - 2));
                return Color.FromArgb(255,
                    (c1.R + c2.R + c3.R + c4.R) / 4,
                    (c1.G + c2.G + c3.G + c4.G) / 4,
                    (c1.B + c2.B + c3.B + c4.B) / 4);
            }
            catch
            {
                return Color.FromArgb(255, 24, 30, 42);
            }
        }

        public string RecognizeText(Bitmap bmp, int targetHeight, string joiner)
        {
            var lines = RecognizeLines(bmp, targetHeight);
            return string.Join(joiner, lines.ToArray());
        }

        private static bool IsCjkOrJp(char c)
        {
            return (c >= 0x3000 && c <= 0x30FF) ||
                   (c >= 0x31F0 && c <= 0x31FF) ||
                   (c >= 0x4E00 && c <= 0x9FFF) ||
                   (c >= 0xFF00 && c <= 0xFFEF);
        }

        public static string CleanOcrLine(string raw, string langTag)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (langTag != null && (langTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase) || langTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)))
            {
                var sb = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == ' ')
                    {
                        char prev = sb.Length > 0 ? sb[sb.Length - 1] : '\0';
                        char next = (i + 1 < s.Length) ? s[i + 1] : '\0';
                        if (IsCjkOrJp(prev) || IsCjkOrJp(next))
                            continue;
                    }
                    sb.Append(c);
                }
                s = sb.ToString();
            }
            s = Regex.Replace(s, @"\s{2,}", " ").Trim();
            return s;
        }
    }
}
