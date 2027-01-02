using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;

namespace GameTranslator
{
    // Stella Sora (ステラソラ, JP server) story player, calibrated on LDPlayer 9 fullscreen 2560x1440 (game 16:9).
    // All coordinates are relative (0..1) to the captured client area; tunables live in profile.json "detector_config"
    // and are read with profile.Cfg("key", fallback). Offline replica: tools/ss_sim.py.
    //
    // Story gate : the two round buttons top-right (Q = toolbar toggle, X = auto) are light with navy icons.
    // Layouts    : box     - translucent white box at the bottom, navy text; name plate above-left, or protagonist
    //                        portrait inside the box (no name plate), or neither (narration).
    //              thought - dark charcoal cloud/thought box at the bottom, white text (inner monologue; optional portrait).
    //              cinema  - letterbox; white "名前：台詞" lines centred in the bottom black band.
    //              cg      - letterbox close-up; white name + faint divider line + white text just above the band.
    //              center  - narration in the middle of a plain backdrop (black text on light vignette / white|red on black).
    // Line ready : box lines show a bouncing teal pin bottom-right once typing has finished -> emit right away.
    //              Without the pin (other layouts, or the occasional pin-less box line) the text mask must stay
    //              unchanged for nopin_settle_ms before the line is offered to the watcher.
    // Choices    : the whole screen is dimmed (Q button body turns mid-grey) and 1..n light pills (~0.38W x 0.07H)
    //              with navy text appear: style "center" (centred) or style "right" (speech bubble with a chat icon,
    //              right edge at ~0.969W). Each pill is OCR'd separately; the chat icon is cut off the OCR rect.
    public class StellaSoraDetector : IGameDetector
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private string _candSig = "";
        private long _candSinceMs;
        // center layout: signature of the settled page and of its part outside the bilingual overlay band
        private string _centerLockSig = "";
        private string _centerLockOutside = "";

        private struct RectF
        {
            public double X0, Y0, X1, Y1;
            public RectF(double x0, double y0, double x1, double y1) { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; }
            public Rectangle Px(int W, int H)
            {
                int l = Clamp((int)Math.Round(X0 * W), 0, W - 1), t = Clamp((int)Math.Round(Y0 * H), 0, H - 1);
                int r = Clamp((int)Math.Round(X1 * W), l + 1, W), b = Clamp((int)Math.Round(Y1 * H), t + 1, H);
                return Rectangle.FromLTRB(l, t, r, b);
            }
        }

        private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        private static RectF R(GameProfile p, string key, double x0, double y0, double x1, double y1)
        {
            return new RectF(p.Cfg(key + "_x0", x0), p.Cfg(key + "_y0", y0), p.Cfg(key + "_x1", x1), p.Cfg(key + "_y1", y1));
        }

        private static string CfgStr(GameProfile p, string key, string fallback)
        {
            object v;
            if (p.detector_config == null || !p.detector_config.TryGetValue(key, out v) || v == null) return fallback;
            return Convert.ToString(v);
        }

        // ---------------- pixel helpers ----------------
        private sealed class Img
        {
            public byte[] B; public int Stride, W, H;
            public int Luma(int x, int y) { int i = y * Stride + x * 4; return (B[i + 2] * 77 + B[i + 1] * 150 + B[i] * 29) >> 8; }
            public int Sat(int x, int y) { int i = y * Stride + x * 4; int b = B[i], g = B[i + 1], r = B[i + 2]; return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)); }
            public int Red(int x, int y) { return B[y * Stride + x * 4 + 2]; }
            public int Green(int x, int y) { return B[y * Stride + x * 4 + 1]; }
            public int Blue(int x, int y) { return B[y * Stride + x * 4]; }
        }

        // Fraction of sampled pixels in rect satisfying pred; samples ~step px apart (resolution independent-ish)
        private static double Frac(Img im, Rectangle r, Func<int, int, bool> pred, int maxCols = 320, int maxRows = 60)
        {
            int sx = Math.Max(1, r.Width / maxCols), sy = Math.Max(1, r.Height / maxRows);
            int hit = 0, tot = 0;
            for (int y = r.Top; y < r.Bottom; y += sy)
                for (int x = r.Left; x < r.Right; x += sx) { tot++; if (pred(x, y)) hit++; }
            return tot == 0 ? 0 : (double)hit / tot;
        }

        private static double Light(Img im, Rectangle r)
        {
            return Frac(im, r, (x, y) => im.Luma(x, y) >= 190 && im.Sat(x, y) < 45);
        }

        private static double DarkBox(Img im, Rectangle r)
        {
            return Frac(im, r, (x, y) => { int l = im.Luma(x, y); return l >= 10 && l <= 85 && im.Sat(x, y) <= 40; });
        }

        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 200 || frame.Height < 150) return snap;
            int stride;
            var im = new Img { B = FastBitmapUtil.ExtractBgraBytes(frame, out stride), W = frame.Width, H = frame.Height };
            im.Stride = stride;
            int W = im.W, H = im.H;
            long now = _clock.ElapsedMilliseconds;

            // ---------- 1) story gate: Q and X round buttons ----------
            Rectangle q = R(p, "btn_q", 0.8906, 0.0451, 0.9172, 0.0938).Px(W, H);
            Rectangle xb = R(p, "btn_x", 0.9406, 0.0451, 0.9672, 0.0938).Px(W, H);
            double minBtnLight = p.Cfg("btn_min_light", 0.45), minBtnNavy = p.Cfg("btn_min_navy", 0.12);
            Func<int, int, bool> navy = (x, y) => im.Blue(x, y) - im.Red(x, y) > 40 && im.Luma(x, y) < 150;
            bool story = Light(im, q) >= minBtnLight && Frac(im, q, navy) >= minBtnNavy
                      && Light(im, xb) >= minBtnLight && Frac(im, xb, navy) >= minBtnNavy;

            // ---------- 2) choices (dimmed overlay gate) ----------
            double dimBody = Frac(im, q, (x, y) => { int l = im.Luma(x, y); return l >= 90 && l <= 150 && im.Sat(x, y) < 30; });
            double dimIcon = Frac(im, q, (x, y) => im.Luma(x, y) < 60);
            if (dimBody >= p.Cfg("dim_min_body", 0.40) && dimIcon >= p.Cfg("dim_min_icon", 0.12))
            {
                var bars = new List<Rectangle>();
                bars.AddRange(FindBars(im, p, "center"));
                bars.AddRange(FindBars(im, p, "right"));
                bars.Sort((a, b) => a.Top != b.Top ? a.Top.CompareTo(b.Top) : a.Left.CompareTo(b.Left));
                if (bars.Count > 0 && bars.Count <= (int)p.Cfg("choice_max_count", 5))
                {
                    snap.HasChoices = true;
                    snap.ChoiceRects = bars;
                    snap.ChoicesSignature = FastBitmapUtil.ComputeDarkTextSignature(im.B, im.Stride, W, H, bars);
                }
            }

            if (!story) { _candSig = ""; _centerLockSig = ""; return snap; }

            // ---------- 3) dialogue layout ----------
            string layout = null;
            Rectangle dlg = Rectangle.Empty, spk = Rectangle.Empty;
            string spkText = null;
            bool darkText = true;       // text polarity for the change signature
            bool ready = false;         // line finished typing (pin seen)

            double boxTh = p.Cfg("box_min_light", 0.85);
            Rectangle boxTop = R(p, "box_top", 0.43, 0.7535, 0.82, 0.7675).Px(W, H);
            Rectangle boxBot = R(p, "box_bot", 0.39, 0.948, 0.80, 0.964).Px(W, H);
            Rectangle cineBottom = R(p, "cine_bottom", 0.0, 0.986, 1.0, 0.998).Px(W, H);
            Rectangle cineTop = R(p, "cine_top", 0.0, 0.882, 1.0, 0.896).Px(W, H);

            if (Light(im, boxTop) >= boxTh && Light(im, boxBot) >= boxTh)
            {
                layout = "box";
                Rectangle pin = R(p, "pin", 0.8125, 0.889, 0.84, 0.952).Px(W, H);
                ready = Frac(im, pin, (x, y) => im.Green(x, y) > 150 && im.Blue(x, y) > 150 && im.Red(x, y) < 90) >= p.Cfg("pin_min_frac", 0.004);
                double tabTh = p.Cfg("tab_min_light", 0.85);
                bool hasTab = Light(im, R(p, "tab_a", 0.203, 0.7265, 0.387, 0.736).Px(W, H)) >= tabTh
                           && Light(im, R(p, "tab_b", 0.203, 0.7725, 0.387, 0.778).Px(W, H)) >= tabTh;
                bool portrait = !hasTab && Frac(im, R(p, "portrait", 0.168, 0.833, 0.32, 0.958).Px(W, H), (x, y) => im.Sat(x, y) > 60) >= p.Cfg("portrait_min_sat", 0.12);
                if (hasTab) spk = R(p, "box_speaker", 0.190, 0.726, 0.392, 0.778).Px(W, H);
                else spkText = portrait ? CfgStr(p, "protagonist_speaker", "") : "";
                dlg = portrait ? R(p, "box_text_portrait", 0.335, 0.785, 0.81, 0.958).Px(W, H)
                               : R(p, "box_text", 0.18, 0.785, 0.81, 0.958).Px(W, H);
            }
            else
            {
                // 1) "cg" layout: dark bottom band + full-width horizontal divider at y≈0.788 (supports 1..3 lines + white pin)
                double cgBotDark = Frac(im, cineBottom, (x, y) => im.Luma(x, y) < 30);
                if (cgBotDark >= p.Cfg("cg_min_bot_dark", 0.95) && HasCgDivider(im, p))
                {
                    Rectangle cgDlg = R(p, "cg_text", 0.10, 0.795, 0.80, 0.975).Px(W, H);
                    if (Frac(im, cgDlg, (x, y) => im.Luma(x, y) >= 175 && im.Sat(x, y) < 50) >= p.Cfg("cg_min_text", 0.004))
                    {
                        layout = "cg";
                        darkText = false;
                        spk = R(p, "cg_speaker", 0.10, 0.735, 0.50, 0.784).Px(W, H);
                        dlg = cgDlg;
                        Rectangle pin = R(p, "pin", 0.8125, 0.889, 0.84, 0.952).Px(W, H);
                        ready = Frac(im, pin, (x, y) => im.Luma(x, y) >= 200 && im.Sat(x, y) <= 35) >= p.Cfg("pin_min_frac", 0.004);
                    }
                }
                // 2) "thought" layout: dark charcoal cloud/thought box at the bottom, white text + optional portrait
                if (layout == null)
                {
                    double thoughtTh = p.Cfg("thought_min_dark", 0.85);
                    if (DarkBox(im, boxTop) >= thoughtTh && DarkBox(im, boxBot) >= thoughtTh)
                    {
                        // Check the bottom edge below text lines (y 0.945..0.965) or portrait saturation so white text
                        // on a portrait-less thought box never triggers portrait=true and clips the left half.
                        Rectangle pBot = R(p, "thought_portrait_bot", 0.18, 0.945, 0.32, 0.965).Px(W, H);
                        bool portrait = (1.0 - DarkBox(im, pBot)) >= p.Cfg("thought_portrait_min_non_dark", 0.25)
                                     || Frac(im, R(p, "portrait", 0.168, 0.833, 0.32, 0.958).Px(W, H), (x, y) => im.Sat(x, y) > 60) >= p.Cfg("portrait_min_sat", 0.12);
                        Rectangle td = portrait ? R(p, "thought_text_portrait", 0.342, 0.785, 0.81, 0.945).Px(W, H)
                                                : R(p, "thought_text", 0.18, 0.785, 0.81, 0.945).Px(W, H);
                        double wFrac = Frac(im, td, (x, y) => im.Luma(x, y) >= 175 && im.Sat(x, y) <= 45);
                        if (wFrac >= p.Cfg("thought_min_text", 0.004) && wFrac <= p.Cfg("thought_max_text", 0.35))
                        {
                            layout = "thought";
                            darkText = false;
                            Rectangle pin = R(p, "pin", 0.8125, 0.889, 0.84, 0.952).Px(W, H);
                            ready = Frac(im, pin, (x, y) => im.Green(x, y) > 150 && im.Blue(x, y) > 150 && im.Red(x, y) < 90) >= p.Cfg("pin_min_frac", 0.004);
                            spkText = "";
                            dlg = td;
                        }
                    }
                }
                // 3) "cinema" layout: letterbox black band at the bottom with centred "名前：台詞"
                if (layout == null)
                {
                    double cineDark = Math.Min(Frac(im, cineBottom, (x, y) => im.Luma(x, y) < 25), Frac(im, cineTop, (x, y) => im.Luma(x, y) < 25));
                    if (cineDark >= p.Cfg("cine_min_dark", 0.97))
                    {
                        Rectangle ct = R(p, "cine_text", 0.12, 0.885, 0.88, 0.985).Px(W, H);
                        if (Frac(im, R(p, "cine_probe", 0.20, 0.90, 0.80, 0.975).Px(W, H), (x, y) => im.Luma(x, y) > 170) >= p.Cfg("cine_min_text", 0.004))
                        {
                            layout = "cinema";
                            darkText = false;
                            dlg = ct;
                            spkText = "";   // the name is inline: 「エリナ：……」
                        }
                    }
                }
                // 4) "center" layout: plain-backdrop narration in the middle of the screen
                if (layout == null)
                {
                    bool dark;
                    if (CenterNarration(im, p, out dark))
                    {
                        layout = "center";
                        darkText = dark;
                        dlg = R(p, "center", 0.03, 0.29, 0.97, 0.71).Px(W, H);
                        spkText = "";
                    }
                }
            }

            if (layout == null) { _candSig = ""; _centerLockSig = ""; return snap; }

            string spkSig = spk.IsEmpty ? "-" : MaskSig(im, spk, true, 16, 3);
            string dlgSig = MaskSig(im, dlg, darkText, 48, 8);
            string sig = layout + ":" + spkSig + "|" + dlgSig;

            // The bilingual overlay (capturable) draws its translation above the box, i.e. across the middle of the
            // screen where "center" narration lives. Once a center page has settled, ignore changes that happen only
            // inside that overlay band, otherwise the translation itself would re-trigger OCR.
            if (layout == "center")
            {
                string outside = MaskSig(im, dlg, darkText, 48, 8, OverlayBand(p, W, H));
                if (_centerLockSig.Length > 0 && outside == _centerLockOutside && outside.Trim('0').Length > 0)
                    sig = _centerLockSig;
                else if (sig == _candSig && now - _candSinceMs >= (long)p.Cfg("nopin_settle_ms", 650))
                {
                    _centerLockSig = sig;
                    _centerLockOutside = outside;
                }
            }
            else { _centerLockSig = ""; _centerLockOutside = ""; }

            // typing / fade debounce independent of the watcher's settle_ms
            if (sig != _candSig) { _candSig = sig; _candSinceMs = now; }
            // Not finished yet (still typing / fading): report nothing, so the watcher never OCRs half a line.
            // A finished line keeps its signature, so a brief pin flicker never re-emits it.
            if (!ready && now - _candSinceMs < (long)p.Cfg("nopin_settle_ms", 650)) return snap;

            snap.HasDialogue = true;
            snap.DialogueSignature = sig;
            snap.DialogueWhiteCount = 1;
            snap.DialogueRoi = dlg;
            snap.SpeakerRoi = spk;
            snap.SpeakerText = spkText;
            return snap;
        }

        // Faint full-width divider between the white name and the white line in the "cg" close-up layout.
        // Requires a dark gradient backdrop (bg <= cg_divider_max_bg) and a single isolated horizontal line
        // (rejects bright CGs and periodic CRT scanline filters that would otherwise hijack "cinema" subtitles).
        private static bool HasCgDivider(Img im, GameProfile p)
        {
            int W = im.W, H = im.H;
            int cy = (int)Math.Round(H * p.Cfg("cg_divider_y", 0.788));
            int half = Math.Max(3, (int)Math.Round(H * 0.006));
            int off = Math.Max(3, (int)Math.Round(H * 0.004));
            int x0 = (int)(W * 0.15), x1 = (int)(W * 0.85), sx = Math.Max(2, (x1 - x0) / 300);
            double jump = p.Cfg("cg_divider_min_jump", 10), cov = p.Cfg("cg_divider_min_coverage", 0.40);
            double maxBg = p.Cfg("cg_divider_max_bg", 125);
            int peaks = 0;
            bool inPeak = false;
            for (int y = Math.Max(off, cy - half); y <= Math.Min(H - 1 - off, cy + half); y++)
            {
                int hit = 0, tot = 0;
                for (int x = x0; x < x1; x += sx)
                {
                    tot++;
                    double bg = (im.Luma(x, y - off) + im.Luma(x, y + off)) * 0.5;
                    if (bg <= maxBg && im.Luma(x, y) - bg >= jump) hit++;
                }
                double frac = tot > 0 ? (double)hit / tot : 0.0;
                if (frac >= cov)
                {
                    if (!inPeak) { peaks++; inPeak = true; }
                }
                else if (frac < cov * 0.35)
                {
                    inPeak = false;
                }
            }
            return peaks == 1;
        }

        // Plain-backdrop narration: some glyph pixels, and almost no strong edges away from the glyphs.
        private static bool CenterNarration(Img im, GameProfile p, out bool darkText)
        {
            Rectangle c = R(p, "center", 0.03, 0.29, 0.97, 0.71).Px(im.W, im.H);
            int step = Math.Max(1, (int)Math.Round(im.W / 640.0));
            int cols = c.Width / step, rows = c.Height / step;
            darkText = true;
            if (cols < 8 || rows < 8) return false;
            var L = new int[rows, cols];
            var hist = new int[256];
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    int l = im.Luma(c.Left + i * step, c.Top + j * step);
                    L[j, i] = l; hist[l]++;
                }
            int half = rows * cols / 2, acc = 0, med = 0;
            for (; med < 256; med++) { acc += hist[med]; if (acc >= half) break; }
            darkText = med >= 100;
            var txt = new bool[rows, cols];
            int nTxt = 0;
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols; i++)
                {
                    bool t = darkText ? L[j, i] < 70 : (L[j, i] > 110 || im.Red(c.Left + i * step, c.Top + j * step) > 150);
                    txt[j, i] = t; if (t) nTxt++;
                }
            double txtFrac = (double)nTxt / (rows * cols);
            if (txtFrac < p.Cfg("center_min_text", 0.003) || txtFrac > p.Cfg("center_max_text", 0.20)) return false;
            // glyphs sit on text lines: most glyph pixels must be in rows with a fair number of them
            // (rejects star fields / sparkles: ~0.2 vs ~1.0 for real narration)
            int inRows = 0, rowMin = Math.Max(3, cols / 100);
            for (int j = 0; j < rows; j++)
            {
                int rc = 0;
                for (int i = 0; i < cols; i++) if (txt[j, i]) rc++;
                if (rc >= rowMin) inRows += rc;
            }
            if ((double)inRows / nTxt < p.Cfg("center_min_row_conc", 0.70)) return false;
            int busy = 0, tot = 0;
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < cols - 1; i++)
                {
                    tot++;
                    if (Math.Abs(L[j, i + 1] - L[j, i]) <= 18) continue;
                    bool near = false;
                    for (int dj = -2; dj <= 2 && !near; dj++)
                        for (int di = -2; di <= 3 && !near; di++)
                        {
                            int jj = j + dj, ii = i + di;
                            if (jj >= 0 && jj < rows && ii >= 0 && ii < cols && txt[jj, ii]) near = true;
                        }
                    if (!near) busy++;
                }
            return tot > 0 && (double)busy / tot <= p.Cfg("center_max_busy", 0.015);
        }

        // Where SubtitleOverlayWindow draws the bilingual dialogue translation (same formula, from profile.rois).
        private static Rectangle OverlayBand(GameProfile p, int W, int H)
        {
            if (p.rois == null || p.rois.speaker == null || p.rois.dialogue == null) return Rectangle.Empty;
            double bottom = Math.Max(0.10, p.rois.speaker.y - 0.012);
            double top = Math.Max(0.08, bottom - 0.24);
            double m = 0.01;
            return new RectF(p.rois.dialogue.x - m, top - m, p.rois.dialogue.x + p.rois.dialogue.w + m, bottom + m).Px(W, H);
        }

        private static string MaskSig(Img im, Rectangle r, bool dark, int cols, int rows)
        {
            return MaskSig(im, r, dark, cols, rows, Rectangle.Empty);
        }

        // Quantised text mask over a grid; dark = navy/black glyphs on light, else white/red glyphs on dark.
        // Pixels inside 'exclude' are ignored.
        private static string MaskSig(Img im, Rectangle r, bool dark, int cols, int rows, Rectangle exclude)
        {
            if (r.Width <= 0 || r.Height <= 0) return "";
            var hit = new int[cols * rows];
            var tot = new int[cols * rows];
            int sx = Math.Max(1, r.Width / 480), sy = Math.Max(1, r.Height / 100);
            for (int y = r.Top; y < r.Bottom; y += sy)
            {
                int gy = Math.Min(rows - 1, (y - r.Top) * rows / r.Height);
                for (int x = r.Left; x < r.Right; x += sx)
                {
                    if (!exclude.IsEmpty && exclude.Contains(x, y)) continue;
                    int gx = Math.Min(cols - 1, (x - r.Left) * cols / r.Width);
                    int ci = gy * cols + gx;
                    tot[ci]++;
                    int l = im.Luma(x, y);
                    if (dark ? l < 140 : (l >= 170 || im.Red(x, y) > 150)) hit[ci]++;
                }
            }
            var s = new char[cols * rows];
            for (int i = 0; i < s.Length; i++)
            {
                double f = tot[i] == 0 ? 0 : (double)hit[i] / tot[i];
                s[i] = f < 0.02 ? '0' : (f < 0.10 ? '1' : (f < 0.25 ? '2' : '3'));
            }
            return new string(s);
        }

        // Light pill buttons with navy text. style "center": centred; style "right": right edge near right_edge.
        private static List<Rectangle> FindBars(Img im, GameProfile p, string style)
        {
            var res = new List<Rectangle>();
            int W = im.W, H = im.H;
            bool right = style == "right";
            string k = "choice_" + style + "_";
            RectF sr = right ? R(p, k + "search", 0.45, 0.15, 0.995, 0.74) : R(p, k + "search", 0.15, 0.15, 0.85, 0.74);
            Rectangle s = sr.Px(W, H);
            int cx0 = (int)(W * p.Cfg(k + "core_x0", right ? 0.80 : 0.42));
            int cx1 = (int)(W * p.Cfg(k + "core_x1", right ? 0.92 : 0.58));
            int minL = (int)p.Cfg("choice_min_luma", 185), maxS = (int)p.Cfg("choice_max_sat", 45);
            Func<int, int, bool> lightPx = (x, y) => im.Luma(x, y) >= minL && im.Sat(x, y) <= maxS;
            double strongTh = p.Cfg("choice_row_strong", 0.65), weakTh = p.Cfg("choice_row_weak", 0.30);
            int n = s.Height;
            var strong = new bool[n];
            var weak = new bool[n];
            int sx = Math.Max(2, (cx1 - cx0) / 120);
            for (int j = 0; j < n; j++)
            {
                int y = s.Top + j, hit = 0, tot = 0;
                for (int x = cx0; x < cx1; x += sx) { tot++; if (lightPx(x, y)) hit++; }
                double cov = tot == 0 ? 0 : (double)hit / tot;
                strong[j] = cov >= strongTh; weak[j] = cov >= weakTh;
            }
            int gapMax = Math.Max(3, H / 260);
            double minH = H * p.Cfg("choice_min_h", 0.045), maxH = H * p.Cfg("choice_max_h", 0.095);
            double minW = W * p.Cfg("choice_min_w", 0.22), maxW = W * p.Cfg("choice_max_w", 0.70);
            int i = 0;
            while (i < n)
            {
                if (!strong[i]) { i++; continue; }
                int st = i, last = i, gap = 0;
                while (i < n)
                {
                    if (strong[i]) { last = i; gap = 0; }
                    else if (weak[i]) gap = 0;
                    else if (++gap > gapMax) break;
                    i++;
                }
                int top = s.Top + st, bot = s.Top + last + 1, bh = bot - top;
                if (bh < minH || bh > maxH) continue;

                // horizontal extent on two text-free rows near the pill's top/bottom edge
                int ya = top + Math.Max(2, bh / 8), yb = bot - 1 - Math.Max(2, bh / 8);
                int gx = Math.Max(4, W / 400);
                int l = (cx0 + cx1) / 2, miss = 0;
                while (l > s.Left && miss <= gx) { miss = (lightPx(l - 1, ya) || lightPx(l - 1, yb)) ? 0 : miss + 1; l--; }
                l += miss;
                int r = (cx0 + cx1) / 2; miss = 0;
                while (r < s.Right - 1 && miss <= gx) { miss = (lightPx(r + 1, ya) || lightPx(r + 1, yb)) ? 0 : miss + 1; r++; }
                r -= miss;
                int bw = r - l;
                if (bw < minW || bw > maxW) continue;
                if (right) { if (Math.Abs(r - W * p.Cfg(k + "right_edge", 0.969)) > W * p.Cfg(k + "max_edge_off", 0.03)) continue; }
                else if (Math.Abs((l + r) / 2.0 - W / 2.0) > W * p.Cfg(k + "max_center_off", 0.06)) continue;

                // navy text inside (chat icon of the right style is cut off: text_left)
                int tx0 = l + (int)(bw * p.Cfg(k + "text_left", right ? 0.09 : 0.0)), tx1 = r - bw / 20;
                double darkFrac = Frac(im, Rectangle.FromLTRB(tx0, top + bh / 4, tx1, bot - bh / 4), (x, y) => im.Luma(x, y) < 120, 240, 30);
                if (darkFrac < p.Cfg("choice_min_text", 0.01)) continue;

                // dimmed backdrop right above/below the pill
                int pad = Math.Max(6, bh / 6);
                double barL = 0, above = 0, below = 0; int cnt = 0;
                for (int x = l; x < r; x += 4)
                {
                    cnt++;
                    barL += im.Luma(x, ya); above += im.Luma(x, Math.Max(0, top - pad)); below += im.Luma(x, Math.Min(H - 1, bot + pad));
                }
                if (cnt == 0 || (barL - Math.Max(above, below)) / cnt < p.Cfg("choice_min_contrast", 50)) continue;

                res.Add(Rectangle.FromLTRB(tx0, top, r, bot));
            }
            return res;
        }
    }
}
