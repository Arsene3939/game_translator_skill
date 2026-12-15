using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Wuthering Waves (鳴潮) Main Story / Open-World Dialogue Detector.
    // Supports:
    //   1) Normal story & overworld dialogue: centered gold speaker name (y ~0.66..0.85, handles both 1.x & 2.x UI)
    //      plus crisp white centered subtitle text immediately below it.
    //   2) Right-side choice pills (1-4 options): dark translucent boxes with white speech-bubble icon on left.
    //   3) Cinematic letterbox CG subtitles (top & bottom black bars with white centered subtitle).
    //   4) Black-screen centered chapter / narration text.
    // All coordinates are relative (0..1); tunables live in games/wuthering_waves/profile.json "detector_config".
    public class WutheringWavesMainDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 1) Center black-screen / chapter narration
            if (p.Cfg("center_enabled", 1) >= 0.5 && DetectCenterNarration(buf, stride, W, H, p, snap, edits))
            {
                foreach (var e in edits) FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
                return snap;
            }

            // 2) Letterbox CG subtitle (top & bottom black bars)
            if (p.Cfg("letterbox_enabled", 1) >= 0.5 && DetectLetterboxSubtitle(buf, stride, W, H, p, snap, edits))
            {
                foreach (var e in edits) FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
                return snap;
            }

            // 3) Standard main-story / overworld dialogue (anchored on centered gold speaker name)
            DetectMainDialogue(buf, stride, W, H, p, snap, edits);

            // 4) Right-side choice pills (only when dialogue is active unless configured otherwise)
            if (snap.HasDialogue || p.Cfg("choice_require_dialogue", 1) < 0.5)
                DetectChoices(buf, stride, W, H, p, snap, edits);

            foreach (var e in edits) FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
            return snap;
        }

        private static bool IsGoldSpeakerPx(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            // Strict gold/yellow speaker font (excludes warm skin/hair tones which have lower r-b)
            return r >= 185 && g >= 145 && (r - b) >= 62 && (g - b) >= 35 && l >= 150;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 45);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.88)) return false;

            int zx0 = (int)(W * p.Cfg("center_x0", 0.12));
            int zx1 = (int)(W * p.Cfg("center_x1", 0.88));
            int zy0 = (int)(H * p.Cfg("center_y0", 0.24));
            int zy1 = (int)(H * p.Cfg("center_y1", 0.76));
            var roi = Rectangle.FromLTRB(zx0, zy0, zx1, zy1);
            int minL = (int)p.Cfg("center_text_min_luma", 165);
            int maxS = (int)p.Cfg("center_text_max_sat", 55);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => FastBitmapUtil.Luma(buf, stride, x, y) >= minL && FastBitmapUtil.Sat(buf, stride, x, y) <= maxS, out cnt);
            double area = Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            double cov = cnt / area;
            if (cov < p.Cfg("center_text_min_cov", 0.002) || cov > p.Cfg("center_text_max_cov", 0.22)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static bool DetectLetterboxSubtitle(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int barMaxL = (int)p.Cfg("letterbox_max_luma", 22);
            double topBar = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, 0, 0, W, (int)(H * 0.07), barMaxL);
            double botBar = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, 0, (int)(H * 0.92), W, H, barMaxL);
            if (topBar < p.Cfg("letterbox_min_cov", 0.85) || botBar < p.Cfg("letterbox_min_cov", 0.85)) return false;

            int dx0 = (int)(W * p.Cfg("cg_x0", 0.14));
            int dx1 = (int)(W * p.Cfg("cg_x1", 0.86));
            int dy0 = (int)(H * p.Cfg("cg_y0", 0.83));
            int dy1 = (int)(H * p.Cfg("cg_y1", 0.985));
            var roi = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int minL = (int)p.Cfg("text_min_luma", 175);
            int maxS = (int)p.Cfg("text_max_sat", 55);
            int cnt;
            bool[] mask = FastBitmapUtil.BuildMask(roi, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, minL, maxS, 100, rad), out cnt);
            double area = Math.Max(1.0, (roi.Width * roi.Height) / 4.0);
            if (cnt / area < p.Cfg("cg_min_cov", 0.002)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "cg:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static void DetectMainDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            // Dynamically locate centered gold speaker name in y = [spk_search_y0 .. spk_search_y1]
            // (1.x UI sits at ~0.78-0.83H, 2.x UI at ~0.71-0.77H, walking cutscenes at ~0.67-0.74H)
            int sy0 = (int)(H * p.Cfg("spk_search_y0", 0.66));
            int sy1 = (int)(H * p.Cfg("spk_search_y1", 0.855));
            int sx0 = (int)(W * p.Cfg("spk_search_x0", 0.28));
            int sx1 = (int)(W * p.Cfg("spk_search_x1", 0.72));
            int stepX = Math.Max(1, (sx1 - sx0) / 360);

            int nRows = sy1 - sy0;
            if (nRows <= 4) return;
            var rowGold = new int[nRows];
            var rowTrans = new int[nRows];
            var rowMinX = new int[nRows];
            var rowMaxX = new int[nRows];

            for (int r = 0; r < nRows; r++)
            {
                int y = sy0 + r;
                int gCnt = 0, trans = 0, lx = sx1, rx = sx0;
                bool prev = false;
                for (int x = sx0; x < sx1; x += stepX)
                {
                    bool g = IsGoldSpeakerPx(buf, stride, x, y);
                    if (g)
                    {
                        gCnt++;
                        if (x < lx) lx = x;
                        if (x > rx) rx = x;
                    }
                    if (g != prev) { trans++; prev = g; }
                }
                rowGold[r] = gCnt;
                rowTrans[r] = trans;
                rowMinX[r] = lx;
                rowMaxX[r] = rx;
            }

            // Find best centered gold text band; if warm scene lighting merges above the name, slice the bottom 0.055H
            int bestY0 = -1, bestY1 = -1, bestScore = 0, bestLx = sx1, bestRx = sx0;
            int minBandH = Math.Max(6, (int)(H * 0.012));
            int maxSpkH = Math.Max(minBandH + 6, (int)(H * 0.058));
            int i = 0;
            while (i < nRows)
            {
                if (rowTrans[i] < 4 || rowGold[i] < 3) { i++; continue; }
                int s = i, e = i, gap = 0;
                int score = 0, maxT = 0;
                while (i < nRows)
                {
                    if (rowTrans[i] >= 4 && rowGold[i] >= 3)
                    {
                        gap = 0; e = i;
                        score += rowTrans[i];
                        if (rowTrans[i] > maxT) maxT = rowTrans[i];
                    }
                    else
                    {
                        gap++;
                        if (gap > Math.Max(3, H / 180)) break;
                    }
                    i++;
                }
                int bh = e - s + 1;
                if (bh < minBandH || maxT < 6) continue;
                int effS = bh > maxSpkH ? (e - maxSpkH + 1) : s;
                int lx = sx1, rx = sx0;
                for (int r = effS; r <= e; r++)
                {
                    if (rowGold[r] >= 3)
                    {
                        if (rowMinX[r] < lx) lx = rowMinX[r];
                        if (rowMaxX[r] > rx) rx = rowMaxX[r];
                    }
                }
                int bw = rx - lx;
                if (bw < W * 0.015 || bw > W * 0.44) continue;
                int cx = (lx + rx) / 2;
                if (Math.Abs(cx - W / 2) > W * 0.16) continue;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestY0 = sy0 + effS;
                    bestY1 = sy0 + e + 1;
                    bestLx = lx;
                    bestRx = rx;
                }
            }

            if (bestY0 < 0) return;

            // Dialogue text sits immediately below the gold speaker name
            int dlgY0 = FastBitmapUtil.Clamp(bestY1 + (int)(H * 0.006), 0, H - 10);
            int dlgY1 = FastBitmapUtil.Clamp(bestY1 + (int)(H * p.Cfg("dlg_height_below_spk", 0.175)), dlgY0 + 16, (int)(H * 0.992));
            int dlgX0 = (int)(W * p.Cfg("text_x0", 0.14));
            int dlgX1 = (int)(W * p.Cfg("text_x1", 0.86));
            var dlgRect = Rectangle.FromLTRB(dlgX0, dlgY0, dlgX1, dlgY1);

            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int minL = (int)p.Cfg("text_min_luma", 172);
            int maxS = (int)p.Cfg("text_max_sat", 60);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 125);
            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildEdgedWhiteMask(buf, stride, W, H, dlgRect, minL, maxS, darkNb, rad, out dlgCnt);

            // Count horizontal stroke transitions in dialogue mask to reject flat glow/UI noise
            int transRows = 0, maxRowTrans = 0;
            int rw = dlgRect.Width, rh = dlgRect.Height;
            for (int y = 0; y < rh; y++)
            {
                int rowOff = y * rw;
                int tr = 0;
                bool prev = false;
                for (int x = 0; x < rw; x += 2)
                {
                    bool v = dlgMask[rowOff + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 6) transRows++;
            }

            if (maxRowTrans < (int)p.Cfg("text_min_max_trans", 12) || transRows < (int)p.Cfg("text_min_trans_rows", 5))
                return;

            // Build normalized speaker ROI with slight horizontal padding
            int padX = Math.Max(6, (int)(W * 0.012));
            int padY = Math.Max(3, (int)(H * 0.006));
            var spkRect = Rectangle.FromLTRB(
                FastBitmapUtil.Clamp(bestLx - padX, 0, W),
                FastBitmapUtil.Clamp(bestY0 - padY, 0, H),
                FastBitmapUtil.Clamp(bestRx + padX, 0, W),
                FastBitmapUtil.Clamp(bestY1 + padY, 0, H));
            int spkCnt;
            bool[] spkMask = FastBitmapUtil.BuildMask(spkRect, (x, y) => IsGoldSpeakerPx(buf, stride, x, y), out spkCnt);

            int cleanCnt;
            Rectangle tightLocal = FastBitmapUtil.IsolateSubtitleText(dlgMask, rw, rh, 6, out cleanCnt);
            var tightRoi = new Rectangle(dlgRect.Left + tightLocal.Left, dlgRect.Top + tightLocal.Top, tightLocal.Width, tightLocal.Height);
            bool[] tightMask = FastBitmapUtil.CropMask(dlgMask, rw, tightLocal);

            snap.HasDialogue = true;
            snap.SpeakerRoi = spkRect;
            snap.DialogueRoi = tightRoi;
            snap.DialogueWhiteCount = cleanCnt;
            string spkSig = FastBitmapUtil.StableGridSig(spkMask, spkRect.Width, spkRect.Height, 8, 1);
            string dlgSig = FastBitmapUtil.StableGridSig(dlgMask, rw, rh, 32, 6);
            snap.DialogueSignature = spkSig + "|" + dlgSig;
            edits.Add(new KeyValuePair<Rectangle, bool[]>(spkRect, spkMask));
            edits.Add(new KeyValuePair<Rectangle, bool[]>(tightRoi, tightMask));
        }

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.42));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.775));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.665));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.728));
            int bgX0 = (int)(W * p.Cfg("choice_bg_x0", 0.72));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.96));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.985));
            int darkMax = (int)p.Cfg("choice_dark_max", 105);

            int nRows = y1 - y0;
            if (nRows <= 10) return;

            var isPillRow = new bool[nRows];
            int bgStep = Math.Max(2, (bgX1 - bgX0) / 80);
            for (int r = 0; r < nRows; r++)
            {
                int y = y0 + r;
                int dark = 0, tot = 0;
                for (int x = bgX0; x < bgX1; x += bgStep)
                {
                    tot++;
                    if (FastBitmapUtil.Luma(buf, stride, x, y) <= darkMax) dark++;
                }
                if (tot > 0 && (double)dark / tot >= 0.52) isPillRow[r] = true;
            }

            var iconRow = new bool[nRows];
            var iconRight = new int[nRows];
            for (int r = 0; r < nRows; r++)
            {
                if (!isPillRow[r]) continue;
                int y = y0 + r;
                int wCnt = 0, firstX = -1, lastX = iconX0, gapX = 0;
                for (int x = iconX0; x < iconX1; x++)
                {
                    bool isW = FastBitmapUtil.Luma(buf, stride, x, y) >= 185 && FastBitmapUtil.Sat(buf, stride, x, y) <= 50;
                    if (isW)
                    {
                        if (firstX < 0) firstX = x;
                        wCnt++; lastX = x; gapX = 0;
                    }
                    else if (firstX >= 0)
                    {
                        gapX++;
                        if (gapX > Math.Max(8, W / 90)) break; // allow 3-dot speech bubble interior gaps
                    }
                }
                if (wCnt >= Math.Max(4, (iconX1 - iconX0) / 14))
                {
                    iconRow[r] = true;
                    iconRight[r] = lastX;
                }
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            int minIconH = Math.Max(6, (int)(H * 0.014));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.055));
            int rad = Math.Max(2, (int)Math.Round(H / 270.0));
            int i = 0;
            while (i < nRows)
            {
                if (!iconRow[i]) { i++; continue; }
                int s = i, e = i, gap = 0, maxR = iconX0;
                while (i < nRows)
                {
                    if (iconRow[i]) { gap = 0; e = i; if (iconRight[i] > maxR) maxR = iconRight[i]; }
                    else { gap++; if (gap > Math.Max(3, H / 180)) break; }
                    i++;
                }
                int ih = e - s + 1;
                if (ih < minIconH || ih > maxIconH) continue;

                int cy = (s + e) / 2;
                int maxHalf = (int)(H * p.Cfg("choice_max_half", 0.045));
                int topR = s, botR = e;
                while (topR > 0 && cy - topR < maxHalf && isPillRow[topR - 1]) topR--;
                while (botR < nRows - 1 && botR - cy < maxHalf && isPillRow[botR + 1]) botR++;
                int bandTop = y0 + Math.Max(topR, s - (int)(H * 0.018));
                int bandBot = y0 + Math.Min(botR, e + (int)(H * 0.032)) + 1;

                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minIconH) continue;

                int textX0 = FastBitmapUtil.Clamp(maxR + (int)(W * 0.006), iconX0, cropX1 - 20);
                var rect = Rectangle.FromLTRB(textX0, bandTop, cropX1, bandBot);

                int tCnt;
                bool[] mask = FastBitmapUtil.BuildMask(rect, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 175, 55, 115, rad), out tCnt);
                int trRows = 0, maxTr = 0;
                for (int yy = 0; yy < rect.Height; yy++)
                {
                    int tr = 0; bool prev = false; int off = yy * rect.Width;
                    for (int xx = 0; xx < rect.Width; xx++)
                    {
                        bool v = mask[off + xx];
                        if (v != prev) { tr++; prev = v; }
                    }
                    if (tr > maxTr) maxTr = tr;
                    if (tr >= 4) trRows++;
                }
                if (maxTr < 6 || trRows < 3) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 50 / H, (bandBot - bandTop) * 50 / H));
                edits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            if (rects.Count > 0 && rects.Count <= (int)p.Cfg("choice_max_count", 5))
            {
                snap.HasChoices = true;
                snap.ChoiceRects = rects;
                snap.ChoicesSignature = string.Join("|", sigParts.ToArray());
            }
        }
    }
}
