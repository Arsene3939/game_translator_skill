using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace GameTranslator
{
    // Wuthering Waves (鳴潮) "第二ソラリス：題なき夢" visual-novel event, calibrated at 2560x1440 fullscreen (JP text).
    // All coordinates are relative (0..1) to the captured client area; tunables live in profile.json "detector_config"
    // (profile.Cfg("key", fallback)). Offline check: tools/ww_test.ps1 <png...> (compiles this file into a harness).
    // Notes / calibration log: games/wuthering_waves/CLAUDE.md.
    //
    // Dialogue box : off-white paper box, bottom edge fixed at ~0.974H, x 0.205..0.794W. It grows UPWARD with the line
    //                count (top ~0.802H for 1-2 lines, ~0.763H for 3, ~0.734H for 4), so its top is found per frame. Faint ruled lines
    //                (~18 luma darker) run across it every 0.0347H; they are checked in the text-free strip at
    //                x 0.745..0.785W. Gate = solid bright low-saturation bottom band + a chain of >= 3 evenly spaced rules
    //                ending near the bottom; box top = strongest dark->bright edge in that strip (fallback: first rule).
    //                The map / location view / popups / letters / fading box all fail this gate.
    // Text         : dark grey, keywords orange; the blue decorative glyph row under the name tag is excluded by colour.
    //                The text rect is normalised in place to black-on-white before the watcher OCRs it.
    // Speaker      : light-blue name tag with white text straddling the box top-left. Present -> SpeakerRoi = name band
    //                (normalised: white text -> black); absent -> SpeakerText = "" (narration).
    // Choices      : only while the dialogue gate passes (the question stays in the box). Right side, one button per
    //                option with a speech-bubble icon at x ~0.709..0.734W. Buttons are anchored on that icon (dark+light
    //                rows, >= 6 dot transitions) because the bilingual overlay draws translations in the gaps between
    //                buttons. The highlighted (hover / F) button is light with dark text, the others dark translucent
    //                with white text: each is normalised to black-on-white by its own polarity, OCR crop = icon centre
    //                +-0.022H. The signature only encodes button positions, so moving the highlight never re-sends.
    public class WutheringWavesDetector : IGameDetector
    {
        private sealed class Img
        {
            public byte[] B; public int Stride, W, H;
            public int Luma(int x, int y) { int i = y * Stride + x * 4; return (B[i + 2] * 77 + B[i + 1] * 150 + B[i] * 29) >> 8; }
            public int Sat(int x, int y) { int i = y * Stride + x * 4; int b = B[i], g = B[i + 1], r = B[i + 2]; return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)); }
            public int R(int x, int y) { return B[y * Stride + x * 4 + 2]; }
            public int G(int x, int y) { return B[y * Stride + x * 4 + 1]; }
            public int Bl(int x, int y) { return B[y * Stride + x * 4]; }
        }

        private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var im = new Img { B = buf, Stride = stride, W = frame.Width, H = frame.Height };

            var edits = new List<KeyValuePair<Rectangle, bool[]>>();
            DetectDialogue(im, p, snap, edits);
            bool hasBoxDialogue = snap.HasDialogue;
            if (!hasBoxDialogue && p.Cfg("center_enabled", 1) >= 0.5)
                DetectCenterNarration(im, p, snap, edits);
            // Choices are always shown together with the question line in the dialogue box; requiring the box keeps
            // the "好感度アップ" / item popups (light banners with icons) from passing as choices.
            if (hasBoxDialogue || p.Cfg("choice_require_dialogue", 1) < 0.5) DetectChoices(im, p, snap, edits);

            // Write the normalised (black text on white) crops back so the watcher's OCR sees clean input
            foreach (var e in edits) WriteMask(frame, e.Key, e.Value);
            return snap;
        }

        // ------------------------------------------------------------------ dialogue

        private static bool IsBoxBg(Img im, int x, int y, int minL, int maxSat)
        {
            return im.Luma(x, y) >= minL && im.Sat(x, y) <= maxSat;
        }

        // Dialogue text pixel: dark neutral grey, or the orange keyword colour. Blue (tag glyphs) never counts.
        private static bool IsTextPx(Img im, int x, int y, int darkMax)
        {
            int r = im.R(x, y), g = im.G(x, y), b = im.Bl(x, y);
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            if (b - r > 30) return false;
            if (l < darkMax) return true;
            return r - b >= 70 && l < 225 && r >= 150;
        }

        private void DetectDialogue(Img im, GameProfile p, DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int W = im.W, H = im.H;
            double s = H / 1440.0;
            int bgMinL = (int)p.Cfg("box_min_luma", 172);
            int bgMaxSat = (int)p.Cfg("box_max_sat", 36);

            // (a) solid bright, low-saturation bottom band (rows without text / triangle)
            int bx0 = (int)(W * p.Cfg("box_probe_x0", 0.40)), bx1 = (int)(W * p.Cfg("box_probe_x1", 0.73));
            int by0 = (int)(H * p.Cfg("box_band_y0", 0.950)), by1 = (int)(H * p.Cfg("box_band_y1", 0.968));
            int stepX = Math.Max(2, (bx1 - bx0) / 120);
            int hit = 0, tot = 0;
            for (int y = by0; y <= by1; y += Math.Max(1, (by1 - by0) / 6))
                for (int x = bx0; x < bx1; x += stepX) { tot++; if (IsBoxBg(im, x, y, bgMinL, bgMaxSat)) hit++; }
            if (tot == 0 || (double)hit / tot < p.Cfg("box_band_min_cov", 0.85)) return;

            // (b) luma profile of the text-free right strip of the box (median per row)
            int darkMax = (int)p.Cfg("text_dark_max", 165);
            int rx0 = (int)(W * p.Cfg("rule_x0", 0.745)), rx1 = (int)(W * p.Cfg("rule_x1", 0.785));
            int py0 = (int)(H * p.Cfg("box_top_min", 0.69)) - 8, py1 = by0;
            if (py0 < 8) return;
            var prof = new int[py1 - py0];
            int rstep = Math.Max(1, (rx1 - rx0) / 40);
            var vals = new List<int>(64);
            for (int i = 0; i < prof.Length; i++)
            {
                vals.Clear();
                for (int x = rx0; x < rx1; x += rstep) vals.Add(im.Luma(x, py0 + i));
                vals.Sort();
                prof[i] = vals[vals.Count / 2];
            }

            // (c) faint ruled lines: a chain of >= rule_min_count dips spaced rule_spacing apart, the last one close to the
            //     box bottom. This is the gate; the map, popups, letters and the location-view bubble have no such chain.
            int topMin = (int)(H * p.Cfg("box_top_min", 0.69)), topMax = (int)(H * p.Cfg("box_top_max", 0.83));
            int d = Math.Max(3, (int)Math.Round(4 * s));
            int minDip = (int)p.Cfg("rule_min_dip", 7);
            var dips = new List<int>();
            for (int y = topMin + (int)(H * 0.02); y < by0 - d; y++)
            {
                int i = y - py0;
                if (i - d < 0 || i + d >= prof.Length) continue;
                if (prof[i] >= 140 && prof[i] <= prof[i - d] - minDip && prof[i] <= prof[i + d] - minDip)
                {
                    if (dips.Count > 0 && y - dips[dips.Count - 1] <= d) continue; // same 2px line
                    dips.Add(y);
                }
            }
            double spacing = H * p.Cfg("rule_spacing", 0.0347);
            int tol = Math.Max(2, (int)Math.Round(3 * s));
            int bestStart = -1, bestLen = 0, bestEnd = -1;
            for (int a = 0; a < dips.Count; a++)
            {
                int len = 1, cur = dips[a];
                for (int b = a + 1; b < dips.Count; b++)
                {
                    double diff = dips[b] - cur;
                    if (Math.Abs(diff - spacing) <= tol) { len++; cur = dips[b]; }
                    else if (diff > spacing + tol) break;
                }
                if (len > bestLen) { bestLen = len; bestStart = dips[a]; bestEnd = cur; }
            }
            if (bestLen < (int)p.Cfg("rule_min_count", 3)) return;
            if (by0 - bestEnd > H * p.Cfg("rule_last_max_gap", 0.06)) return;
            // Box top = strongest dark->bright edge in the strip above the first rule (1-2 lines: ~0.802H, 3: ~0.763H,
            // 4+: ~0.734H). If the scenery right above is just as bright there is no edge: fall back to the first rule.
            int e = Math.Max(2, (int)Math.Round(2 * s));
            int top = -1, bestJump = (int)p.Cfg("box_top_min_jump", 25);
            for (int y = topMin; y <= Math.Min(topMax, bestStart - d); y++)
            {
                int i = y - py0;
                if (i - e < 0 || i + 3 * e >= prof.Length) continue;
                int jump = prof[i + e] - prof[i - e];
                if (jump > bestJump && prof[i + 3 * e] >= bgMinL) { bestJump = jump; top = y; }
            }
            if (top < 0) top = bestStart - (int)Math.Round(H * p.Cfg("rule_first_dy", 0.0365));
            if (top < topMin || top > topMax) return;

            // (d) text rect + mask
            int tx0 = (int)(W * p.Cfg("text_x0", 0.258)), tx1 = (int)(W * p.Cfg("text_x1", 0.737));
            int ty0 = top + (int)Math.Round(H * p.Cfg("text_top_pad", 0.017));
            int ty1 = (int)(H * p.Cfg("text_y1", 0.950));
            if (ty1 - ty0 < 20) return;
            var textRect = Rectangle.FromLTRB(tx0, ty0, tx1, ty1);
            int textCount;
            bool[] mask = BuildMask(textRect, (x, y) => IsTextPx(im, x, y, darkMax), out textCount);
            if (textCount < (int)(p.Cfg("text_min_px", 10) * s * s)) return;

            // (e) speaker name tag (light blue, white text) straddling the box top
            string spkSig = "N";
            // Probe one row inside the tag but above the name glyphs; the tag spans ~0.227..0.388W
            int tagProbe = top - (int)Math.Round(H * p.Cfg("tag_probe_dy", 0.019));
            int tagL = -1, tagR = -1, blueCnt = 0;
            if (tagProbe > 0)
            {
                for (int x = (int)(W * 0.19); x < (int)(W * 0.48); x++)
                {
                    if (!IsTagBlue(im, x, tagProbe)) continue;
                    blueCnt++;
                    if (tagL < 0) tagL = x;
                    tagR = x;
                }
            }
            double tagMinW = W * p.Cfg("tag_min_w", 0.08);
            bool hasTag = tagL >= 0 && (tagR - tagL) >= tagMinW && blueCnt >= 0.6 * (tagR - tagL);
            if (hasTag)
            {
                int pad = (int)(W * 0.008);
                var spk = Rectangle.FromLTRB(tagL + pad, top - (int)Math.Round(H * p.Cfg("name_dy0", 0.019)),
                                             tagR - pad, top + (int)Math.Round(H * p.Cfg("name_dy1", 0.011)));
                int nameMinL = (int)p.Cfg("name_min_luma", 190), nameMaxSat = (int)p.Cfg("name_max_sat", 80);
                int nameCount;
                bool[] nm = BuildMask(spk, (x, y) => im.Luma(x, y) >= nameMinL && im.Sat(x, y) <= nameMaxSat, out nameCount);
                nameCount = KeepMainRun(nm, spk.Width, spk.Height, (int)(W * p.Cfg("name_gap", 0.012)), 0.25);
                if (nameCount >= (int)(20 * s * s))
                {
                    snap.SpeakerRoi = spk;
                    edits.Add(new KeyValuePair<Rectangle, bool[]>(spk, nm));
                    spkSig = GridSig(nm, spk.Width, spk.Height, 16, 3);
                }
                else hasTag = false;
            }
            if (!hasTag) snap.SpeakerText = "";

            snap.HasDialogue = true;
            snap.DialogueRoi = textRect;
            snap.DialogueWhiteCount = textCount;
            snap.DialogueSignature = spkSig + "|" + GridSig(mask, textRect.Width, textRect.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(textRect, mask));
        }

        private static bool IsTagBlue(Img im, int x, int y)
        {
            int r = im.R(x, y), g = im.G(x, y), b = im.Bl(x, y);
            return b >= 190 && b - r >= 45 && g >= 140;
        }

        // ------------------------------------------------------------------ center narration (black screen)

        private void DetectCenterNarration(Img im, GameProfile p, DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int W = im.W, H = im.H;
            double s = H / 1440.0;
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 35);

            // (a) Dark backdrop across outer border bands (top, bottom, left, right around the center text zone)
            int darkHit = 0, darkTot = 0;
            SampleDarkBand(im, (int)(W * 0.05), (int)(W * 0.90), (int)(H * 0.12), (int)(H * 0.26), bgMaxL, ref darkHit, ref darkTot);
            SampleDarkBand(im, (int)(W * 0.05), (int)(W * 0.90), (int)(H * 0.76), (int)(H * 0.90), bgMaxL, ref darkHit, ref darkTot);
            SampleDarkBand(im, (int)(W * 0.03), (int)(W * 0.13), (int)(H * 0.26), (int)(H * 0.76), bgMaxL, ref darkHit, ref darkTot);
            SampleDarkBand(im, (int)(W * 0.87), (int)(W * 0.97), (int)(H * 0.26), (int)(H * 0.76), bgMaxL, ref darkHit, ref darkTot);
            if (darkTot == 0 || (double)darkHit / darkTot < p.Cfg("center_dark_cov", 0.90)) return;

            // (b) Story-screen anchor: top-right skip icon (R >|) OR bottom-center 4-point continue star on dark bg.
            //     Keeps black loading screens, fades, or blank windows from triggering.
            bool hasSkip = HasWhiteIconOnDark(im,
                (int)(W * 0.925), (int)(W * 0.968), (int)(H * 0.045), (int)(H * 0.095),
                175, 45, 45, 0.05, 0.45, 0.50);
            bool hasStar = HasWhiteIconOnDark(im,
                (int)(W * 0.485), (int)(W * 0.515), (int)(H * 0.945), (int)(H * 0.990),
                175, 45, 45, 0.015, 0.35, 0.55);
            if (!hasSkip && !hasStar) return;

            // (c) Locate white neutral text inside the centered narration zone
            int zx0 = (int)(W * p.Cfg("center_x0", 0.12)), zx1 = (int)(W * p.Cfg("center_x1", 0.88));
            int zy0 = (int)(H * p.Cfg("center_y0", 0.26)), zy1 = (int)(H * p.Cfg("center_y1", 0.74));
            int txtMinL = (int)p.Cfg("center_text_min_luma", 155);
            int txtMaxSat = (int)p.Cfg("center_text_max_sat", 50);

            int minX = zx1, maxX = zx0, minY = zy1, maxY = zy0;
            int sampledWhite = 0, sampledTot = 0;
            for (int y = zy0; y < zy1; y += 2)
            {
                int rowWhite = 0, rowMinX = zx1, rowMaxX = zx0;
                for (int x = zx0; x < zx1; x += 2)
                {
                    sampledTot++;
                    if (im.Luma(x, y) >= txtMinL && im.Sat(x, y) <= txtMaxSat)
                    {
                        sampledWhite++;
                        rowWhite++;
                        if (x < rowMinX) rowMinX = x;
                        if (x > rowMaxX) rowMaxX = x;
                    }
                }
                if (rowWhite >= 2)
                {
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    if (rowMinX < minX) minX = rowMinX;
                    if (rowMaxX > maxX) maxX = rowMaxX;
                }
            }

            if (sampledTot == 0) return;
            if (sampledWhite < (int)(p.Cfg("center_text_min_px", 60) * s * s)) return;
            if ((double)sampledWhite / sampledTot > p.Cfg("center_text_max_cov", 0.22)) return;
            if (maxY - minY < (int)(12 * s) || maxX - minX < (int)(20 * s)) return;

            // (d) Tight padded crop around the text lines so ocr_target_height upscales cleanly instead of shrinking
            int padX = (int)(W * 0.025), padY = (int)(H * 0.025);
            var textRect = Rectangle.FromLTRB(
                Clamp(minX - padX, zx0, zx1 - 1),
                Clamp(minY - padY, zy0, zy1 - 1),
                Clamp(maxX + padX, zx0 + 1, zx1),
                Clamp(maxY + padY, zy0 + 1, zy1));

            int textCount;
            bool[] mask = BuildMask(textRect, (x, y) => im.Luma(x, y) >= txtMinL && im.Sat(x, y) <= txtMaxSat, out textCount);
            if (textCount < (int)(p.Cfg("center_text_min_px", 60) * s * s)) return;

            snap.HasDialogue = true;
            snap.SpeakerText = "";
            snap.DialogueRoi = textRect;
            snap.DialogueWhiteCount = textCount;
            string geomTag = string.Format("C{0}x{1}", textRect.Width * 100 / W, textRect.Height * 100 / H);
            snap.DialogueSignature = geomTag + "|" + GridSig(mask, textRect.Width, textRect.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(textRect, mask));
        }

        private static void SampleDarkBand(Img im, int x0, int x1, int y0, int y1, int bgMaxL, ref int hit, ref int tot)
        {
            if (x1 <= x0 || y1 <= y0) return;
            int sx = Math.Max(2, (x1 - x0) / 36);
            int sy = Math.Max(2, (y1 - y0) / 10);
            for (int y = y0; y < y1; y += sy)
                for (int x = x0; x < x1; x += sx)
                {
                    tot++;
                    if (im.Luma(x, y) <= bgMaxL) hit++;
                }
        }

        private static bool HasWhiteIconOnDark(Img im, int x0, int x1, int y0, int y1,
            int whiteMinL, int whiteMaxSat, int darkMaxL, double minWhite, double maxWhite, double minDark)
        {
            if (x1 <= x0 || y1 <= y0) return false;
            int w = 0, d = 0, t = 0;
            for (int y = y0; y < y1; y += 2)
                for (int x = x0; x < x1; x += 2)
                {
                    t++;
                    int l = im.Luma(x, y);
                    if (l >= whiteMinL && im.Sat(x, y) <= whiteMaxSat) w++;
                    else if (l <= darkMaxL) d++;
                }
            if (t == 0) return false;
            double fw = (double)w / t, fd = (double)d / t;
            return fw >= minWhite && fw <= maxWhite && fd >= minDark;
        }

        // ------------------------------------------------------------------ choices

        private void DetectChoices(Img im, GameProfile p, DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int W = im.W, H = im.H;
            double s = H / 1440.0;
            var roi = p.rois != null ? p.rois.choices_search : null;
            int sy0 = roi != null ? (int)(H * roi.y) : (int)(H * 0.20);
            int sy1 = roi != null ? (int)(H * (roi.y + roi.h)) : (int)(H * 0.74);
            int zx0 = (int)(W * p.Cfg("choice_text_x0", 0.745)), zx1 = (int)(W * p.Cfg("choice_text_x1", 0.90));
            int ix0 = (int)(W * p.Cfg("choice_icon_x0", 0.703)), ix1 = (int)(W * p.Cfg("choice_icon_x1", 0.737));
            int lightMin = (int)p.Cfg("choice_light_min", 200), darkMax = (int)p.Cfg("choice_dark_max", 90);
            int valDarkMax = (int)p.Cfg("choice_val_dark_max", 128);
            double rowCov = p.Cfg("choice_row_cov", 0.62), rowDom = p.Cfg("choice_row_dom", 0.33);
            if (sy1 - sy0 <= 0) return;

            // 1) Speech-bubble icons anchor the buttons. They sit at a fixed x left of the text, so the bilingual
            //    overlay (translation drawn just above each button, capturable) never touches them, while a
            //    row-coverage band search would merge buttons through the overlay text in the gaps.
            int iconDark = (int)p.Cfg("choice_icon_dark_max", 105); // unselected buttons' dark bg is only ~80-100
            int istep = Math.Max(1, (ix1 - ix0) / 45);
            int iconMinPx = Math.Max(6, (int)Math.Round(12 * s / istep));
            int n = sy1 - sy0;
            var iconRow = new bool[n];
            for (int i = 0; i < n; i++)
            {
                int y = sy0 + i, dk = 0, lt = 0;
                for (int x = ix0; x < ix1; x += istep)
                {
                    int l = im.Luma(x, y);
                    if (l < iconDark) dk++;
                    else if (l > 210 && im.Sat(x, y) <= 45) lt++;
                }
                iconRow[i] = dk >= iconMinPx && lt >= iconMinPx;
            }
            int iconMin = (int)(H * p.Cfg("choice_icon_min_h", 0.015)), iconMax = (int)(H * p.Cfg("choice_icon_max_h", 0.042));
            int halfBand = (int)Math.Round(H * p.Cfg("choice_band_half", 0.0295));
            int halfCrop = (int)Math.Round(H * p.Cfg("choice_crop_half", 0.022));
            int cx0 = (int)(W * p.Cfg("choice_crop_x0", 0.737)), cx1 = (int)(W * p.Cfg("choice_crop_x1", 0.955));
            int step = Math.Max(2, (zx1 - zx0) / 130);

            var rects = new List<Rectangle>();
            var sig = new StringBuilder();
            int k = 0, lastBot = -1;
            while (k < n)
            {
                if (!iconRow[k]) { k++; continue; }
                int start = k, last = k, gap = 0;
                while (k < n)
                {
                    if (iconRow[k]) { last = k; gap = 0; }
                    else if (++gap > Math.Max(2, (int)(3 * s))) break;
                    k++;
                }
                int ih = last - start + 1;
                if (ih < iconMin || ih > iconMax) continue;
                // The bubble has three dots: some row through it alternates bubble/dot colour >= 6 times
                int maxTr = 0;
                for (int y = sy0 + start; y <= sy0 + last; y++)
                {
                    int tr = 0, prev = 0;
                    for (int x = ix0; x < ix1; x++)
                    {
                        int l = im.Luma(x, y);
                        int cls = l < iconDark ? -1 : ((l > 210 && im.Sat(x, y) <= 45) ? 1 : 0);
                        if (cls == 0) continue;
                        if (prev != 0 && cls != prev) tr++;
                        prev = cls;
                    }
                    if (tr > maxTr) maxTr = tr;
                }
                if (maxTr < (int)p.Cfg("choice_icon_min_transitions", 6)) continue;
                int c = sy0 + (start + last) / 2;
                int top = c - halfBand, bot = c + halfBand;
                if (top <= lastBot) continue; // overlapping candidate
                if (top < 0 || bot > H) continue;

                // 2) The rows around the icon must look like a button: light+dark cover the text zone.
                //    Unselected buttons are semi-transparent dark grey: over bright sky/white shirts their bg
                //    rises to ~105-125, so validation allows up to valDarkMax and records local dark bg luma.
                int good = 0, rows = 0;
                double bal = 0;
                var darkSamples = new List<int>(256);
                for (int y = c - halfCrop; y <= c + halfCrop; y++)
                {
                    int a = 0, b = 0, t = 0;
                    for (int x = zx0; x < zx1; x += step)
                    {
                        t++;
                        int l = im.Luma(x, y);
                        if (l >= lightMin) a++;
                        else if (l <= valDarkMax) { b++; darkSamples.Add(l); }
                    }
                    double fa = (double)a / t, fb = (double)b / t;
                    rows++;
                    bal += fa - fb;
                    if (fa + fb >= rowCov && Math.Max(fa, fb) >= rowDom) good++;
                }
                if ((double)good / rows < p.Cfg("choice_min_button_rows", 0.8)) continue;

                // 3) Per-button polarity (highlighted = light bg / dark text, others = dark bg / white text) -> mask.
                //    Expand the vertical crop dynamically inside the button (up to choice_crop_max_half) so 2-line
                //    choices are captured cleanly while 1-line buttons stay clear of borders and bilingual overlay text.
                bool light = bal > 0;
                int expDarkMax = darkMax;
                int leftEdgeX0 = ix0 + Math.Max(1, (ix1 - ix0) / 10);
                int leftEdgeX1 = ix0 + Math.Max(3, (ix1 - ix0) / 4);
                int leftBgRef = 0;
                int iconClearHalf = (last - start) / 2 + Math.Max(2, (int)Math.Round(3 * s));
                if (!light && darkSamples.Count > 0)
                {
                    darkSamples.Sort();
                    int localDarkBg = darkSamples[darkSamples.Count / 2];
                    expDarkMax = Math.Min(valDarkMax, Math.Max(darkMax, localDarkBg + 24));
                    leftBgRef = RowMedianLuma(im, c, leftEdgeX0, leftEdgeX1);
                }
                int maxHalfCrop = Math.Max(halfCrop, (int)Math.Round(H * p.Cfg("choice_crop_max_half", 0.060)));
                int inset = Math.Max(1, (int)Math.Round(2 * s));
                int limTop = Math.Max(0, c - maxHalfCrop);
                int limBot = Math.Min(H - 1, c + maxHalfCrop);
                int cropTop = c - halfCrop;
                int cropBot = c + halfCrop;
                int expLightMin = Math.Max(140, lightMin - 45);
                for (int y = cropTop - 1; y >= limTop; y--)
                {
                    if (!light && (c - y) > iconClearHalf && RowMedianLuma(im, y, ix0, ix1) > leftBgRef + 22) break;
                    if (!RowMatchesChoicePolarity(im, y, zx0, zx1, step, expLightMin, expDarkMax, rowCov * 0.80, rowDom * 0.80, light)) break;
                    cropTop = y;
                }
                for (int y = cropBot + 1; y <= limBot; y++)
                {
                    if (!light && (y - c) > iconClearHalf && RowMedianLuma(im, y, ix0, ix1) > leftBgRef + 22) break;
                    if (!RowMatchesChoicePolarity(im, y, zx0, zx1, step, expLightMin, expDarkMax, rowCov * 0.80, rowDom * 0.80, light)) break;
                    cropBot = y;
                }
                if (cropTop > limTop) cropTop = Math.Min(c - halfCrop, cropTop + inset);
                if (cropBot < limBot) cropBot = Math.Max(c + halfCrop, cropBot - inset);

                var r = Rectangle.FromLTRB(cx0, cropTop, cx1, cropBot);
                int[] colBg;
                int bgEnd = ButtonBgEnd(im, r, light, (int)(W * 0.012), out colBg);
                int cnt;
                bool[] m = light
                    ? BuildMask(r, (x, y) => x < bgEnd && im.Luma(x, y) < Math.Min(130, colBg[x - r.Left] - 45), out cnt)
                    : BuildMask(r, (x, y) => x < bgEnd && im.Luma(x, y) > Math.Max(175, colBg[x - r.Left] + 45) && im.Sat(x, y) < 70, out cnt);
                if (cnt < (int)(15 * s * s)) continue;
                // keep only the text block: drops the faded right end of light buttons and stray scenery pixels
                if (KeepMainRun(m, r.Width, r.Height, (int)(W * p.Cfg("choice_text_gap", 0.025)), 0.3) < (int)(15 * s * s)) continue;
                rects.Add(r);
                edits.Add(new KeyValuePair<Rectangle, bool[]>(r, m));
                lastBot = bot;
                sig.Append(c * 200 / H).Append(';');
            }

            if (rects.Count == 0 || rects.Count > (int)p.Cfg("choice_max_count", 5)) return;
            snap.HasChoices = true;
            snap.ChoiceRects = rects;
            // Positions only: moving the highlight (mouse / F) flips button polarity but never re-triggers OCR
            snap.ChoicesSignature = rects.Count + ":" + sig;
        }

        // ------------------------------------------------------------------ helpers

        private static int RowMedianLuma(Img im, int y, int x0, int x1)
        {
            if (x1 <= x0) return 0;
            var v = new List<int>(x1 - x0);
            for (int x = x0; x < x1; x++) v.Add(im.Luma(x, y));
            v.Sort();
            return v[v.Count / 2];
        }

        private static bool RowMatchesChoicePolarity(Img im, int y, int zx0, int zx1, int step, int lightMin, int darkMax, double rowCov, double rowDom, bool light)
        {
            int a = 0, b = 0, t = 0;
            for (int x = zx0; x < zx1; x += step)
            {
                t++;
                int l = im.Luma(x, y);
                if (l >= lightMin) a++; else if (l <= darkMax) b++;
            }
            if (t == 0) return false;
            double fa = (double)a / t, fb = (double)b / t;
            return fa + fb >= rowCov && (light ? fa >= rowDom : fb >= rowDom);
        }

        // Full-resolution boolean mask over r (row-major), plus a count of sampled hits (every 2px) for thresholds
        private static bool[] BuildMask(Rectangle r, Func<int, int, bool> pred, out int count)
        {
            var m = new bool[r.Width * r.Height];
            count = 0;
            for (int y = 0; y < r.Height; y++)
            {
                int row = y * r.Width;
                for (int x = 0; x < r.Width; x++)
                {
                    if (pred(r.Left + x, r.Top + y))
                    {
                        m[row + x] = true;
                        if (((x | y) & 1) == 0) count++;
                    }
                }
            }
            return m;
        }

        // Per-column background level of a button band (light: 75th percentile luma, dark: 25th) and the first x after
        // which the button background is gone for minRun columns. Light buttons fade from ~240 to the scenery on the
        // right, so their text is judged against the local column background instead of a fixed threshold.
        private static int ButtonBgEnd(Img im, Rectangle r, bool light, int minRun, out int[] colBg)
        {
            colBg = new int[r.Width];
            int miss = 0, sy = Math.Max(1, r.Height / 24), end = r.Right;
            var v = new List<int>(32);
            for (int x = r.Left; x < r.Right; x++)
            {
                v.Clear();
                for (int y = r.Top; y < r.Bottom; y += sy) v.Add(im.Luma(x, y));
                v.Sort();
                int bg = light ? v[v.Count * 3 / 4] : v[v.Count / 4];
                colBg[x - r.Left] = bg;
                if (end < r.Right) continue;
                bool ok = light ? bg >= 95 : bg <= 165;
                if (!ok) { if (++miss >= minRun) end = x - miss + 1; }
                else miss = 0;
            }
            return end;
        }

        // Group mask columns into runs separated by > maxGap empty columns; clear every run whose pixel mass is below
        // keepFrac of the heaviest one (name-tag specks, scenery behind the faded end of a choice button).
        // Returns the remaining (full-resolution) pixel count / 4, comparable with BuildMask's sampled count.
        private static int KeepMainRun(bool[] m, int w, int h, int maxGap, double keepFrac)
        {
            var col = new int[w];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (m[y * w + x]) col[x]++;
            var runs = new List<int[]>(); // start, end, mass
            int rs = -1, last = -1, mass = 0;
            for (int x = 0; x < w; x++)
            {
                if (col[x] == 0) continue;
                if (rs >= 0 && x - last > maxGap) { runs.Add(new[] { rs, last, mass }); rs = -1; }
                if (rs < 0) { rs = x; mass = 0; }
                last = x; mass += col[x];
            }
            if (rs >= 0) runs.Add(new[] { rs, last, mass });
            int best = 0;
            foreach (var r in runs) best = Math.Max(best, r[2]);
            int kept = 0;
            foreach (var r in runs)
            {
                if (r[2] >= best * keepFrac) { kept += r[2]; continue; }
                for (int y = 0; y < h; y++) for (int x = r[0]; x <= r[1]; x++) m[y * w + x] = false;
            }
            return kept / 4;
        }

        private static string GridSig(bool[] m, int w, int h, int cols, int rows)
        {
            if (w <= 0 || h <= 0) return "";
            var hitc = new int[cols * rows];
            var totc = new int[cols * rows];
            for (int y = 0; y < h; y += 2)
            {
                int gy = Math.Min(rows - 1, y * rows / h);
                for (int x = 0; x < w; x += 2)
                {
                    int gx = Math.Min(cols - 1, x * cols / w);
                    totc[gy * cols + gx]++;
                    if (m[y * w + x]) hitc[gy * cols + gx]++;
                }
            }
            var c = new char[cols * rows];
            for (int i = 0; i < c.Length; i++)
            {
                double f = totc[i] == 0 ? 0 : (double)hitc[i] / totc[i];
                c[i] = f < 0.02 ? '0' : (f < 0.10 ? '1' : (f < 0.22 ? '2' : '3'));
            }
            return new string(c);
        }

        // Paint r as black (mask) on white so Windows OCR gets clean glyphs regardless of art showing through
        private static void WriteMask(Bitmap frame, Rectangle r, bool[] m)
        {
            r = Rectangle.Intersect(r, new Rectangle(0, 0, frame.Width, frame.Height));
            if (r.Width <= 0 || r.Height <= 0) return;
            var data = frame.LockBits(r, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[r.Width * 4];
                for (int y = 0; y < r.Height; y++)
                {
                    for (int x = 0; x < r.Width; x++)
                    {
                        byte v = m[y * r.Width + x] ? (byte)0 : (byte)255;
                        int i = x * 4;
                        row[i] = v; row[i + 1] = v; row[i + 2] = v; row[i + 3] = 255;
                    }
                    Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
                }
            }
            finally { frame.UnlockBits(data); }
        }
    }
}
