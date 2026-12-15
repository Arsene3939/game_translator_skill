using System;
using System.Collections.Generic;
using System.Drawing;

namespace GameTranslator
{
    // Genshin Impact (原神) Story & Cutscene Detector.
    // Supports:
    //   1) Normal dialogue: bright gold centered speaker name (#FFC300, y ~0.745..0.802) + white centered subtitle (y ~0.805..0.95).
    //   2) Cutscene / CG subtitles without speaker name (SpeakerText = "").
    //   3) Right-side rounded dark choice pills (1-4 options) with white circular speech-bubble icon on left.
    //   4) Black-screen centered narration text.
    // Works on both PC keyboard/mouse and controller UI layouts without relying on top-left HUD buttons.
    public class GenshinImpactDetector : IGameDetector
    {
        public DetectionSnapshot Analyze(Bitmap frame, GameProfile p)
        {
            var snap = new DetectionSnapshot();
            if (frame == null || frame.Width < 320 || frame.Height < 180) return snap;

            int W = frame.Width, H = frame.Height;
            int stride;
            byte[] buf = FastBitmapUtil.ExtractBgraBytes(frame, out stride);
            var edits = new List<KeyValuePair<Rectangle, bool[]>>();

            // 1) Black-screen centered narration
            if (p.Cfg("center_enabled", 1) >= 0.5 && DetectCenterNarration(buf, stride, W, H, p, snap, edits))
            {
                foreach (var e in edits) FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
                return snap;
            }

            // 2) Bottom dialogue / CG subtitle
            DetectBottomDialogue(buf, stride, W, H, p, snap, edits);

            // 3) Right-side choice pills
            if (snap.HasDialogue || p.Cfg("choice_require_dialogue", 1) < 0.5)
                DetectChoices(buf, stride, W, H, p, snap, edits);

            foreach (var e in edits) FastBitmapUtil.WriteMask(frame, e.Key, e.Value);
            return snap;
        }

        private static bool IsGenshinGold(byte[] buf, int stride, int x, int y)
        {
            int i = y * stride + x * 4;
            int b = buf[i], g = buf[i + 1], r = buf[i + 2];
            int l = (r * 77 + g * 150 + b * 29) >> 8;
            return r >= 190 && g >= 140 && (r - b) >= 60 && l >= 150;
        }

        private static bool DetectCenterNarration(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int bgMaxL = (int)p.Cfg("center_bg_max_luma", 30);
            double dTop = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.08), (int)(W * 0.92), (int)(H * 0.24), bgMaxL);
            double dBot = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.08), (int)(H * 0.78), (int)(W * 0.92), (int)(H * 0.92), bgMaxL);
            double dLft = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.03), (int)(H * 0.24), (int)(W * 0.14), (int)(H * 0.78), bgMaxL);
            double dRgt = FastBitmapUtil.SampleDarkFrac(buf, stride, W, H, (int)(W * 0.86), (int)(H * 0.24), (int)(W * 0.97), (int)(H * 0.78), bgMaxL);
            double outerDark = (dTop + dBot + dLft + dRgt) * 0.25;
            if (outerDark < p.Cfg("center_dark_cov", 0.94)) return false;

            double botLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, (int)(W * 0.14), (int)(H * 0.81), (int)(W * 0.86), (int)(H * 0.95));
            if (botLuma > 18) return false;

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
            if (cov < p.Cfg("center_text_min_cov", 0.002) || cov > p.Cfg("center_text_max_cov", 0.20)) return false;

            snap.HasDialogue = true;
            snap.DialogueRoi = roi;
            snap.SpeakerText = "";
            snap.DialogueWhiteCount = cnt;
            snap.DialogueSignature = "center:N|" + FastBitmapUtil.GridSig(mask, roi.Width, roi.Height, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(roi, mask));
            return true;
        }

        private static void DetectBottomDialogue(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int dx0 = (int)(W * p.Cfg("text_x0", 0.14));
            int dx1 = (int)(W * p.Cfg("text_x1", 0.86));
            int dy0 = (int)(H * p.Cfg("text_y0", 0.805));
            int dy1 = (int)(H * p.Cfg("text_y1", 0.922));
            var dlgRect = Rectangle.FromLTRB(dx0, dy0, dx1, dy1);

            double avgLuma = FastBitmapUtil.SampleAvgLuma(buf, stride, W, H, dx0, dy0, dx1, dy1);
            if (avgLuma > p.Cfg("bottom_max_avg_luma", 118)) return;

            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int minL = (int)p.Cfg("text_min_luma", 185);
            int maxS = (int)p.Cfg("text_max_sat", 52);
            int darkNb = (int)p.Cfg("text_edge_dark_max", 120);
            int dlgCnt;
            bool[] dlgMask = FastBitmapUtil.BuildMask(dlgRect, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, minL, maxS, darkNb, rad), out dlgCnt);

            int rw = dlgRect.Width, rh = dlgRect.Height;
            double area = Math.Max(1.0, (rw * rh) / 4.0);
            double edgCov = dlgCnt / area;
            if (edgCov < p.Cfg("text_min_cov", 0.008) || edgCov > p.Cfg("text_max_cov", 0.22)) return;

            int transRows = 0, maxRowTrans = 0;
            for (int y = 0; y < rh; y++)
            {
                int off = y * rw;
                int tr = 0; bool prev = false;
                for (int x = 0; x < rw; x += 2)
                {
                    bool v = dlgMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr > maxRowTrans) maxRowTrans = tr;
                if (tr >= 8) transRows++;
            }

            if (maxRowTrans < (int)p.Cfg("text_min_max_trans", 40) || transRows < (int)p.Cfg("text_min_trans_rows", 10)) return;

            // Optional centered gold speaker name (#FFC300)
            int sy0 = (int)(H * p.Cfg("spk_y0", 0.745));
            int sy1 = (int)(H * p.Cfg("spk_y1", 0.802));
            int sx0 = (int)(W * p.Cfg("spk_x0", 0.28));
            int sx1 = (int)(W * p.Cfg("spk_x1", 0.72));
            var spkRect = Rectangle.FromLTRB(sx0, sy0, sx1, sy1);
            int spkCnt;
            bool[] spkMask = FastBitmapUtil.BuildMask(spkRect, (x, y) => IsGenshinGold(buf, stride, x, y), out spkCnt);
            double spkCov = spkCnt / Math.Max(1.0, (spkRect.Width * spkRect.Height) / 4.0);

            int spkTrRows = 0;
            for (int y = 0; y < spkRect.Height; y++)
            {
                int off = y * spkRect.Width;
                int tr = 0; bool prev = false;
                for (int x = 0; x < spkRect.Width; x += 2)
                {
                    bool v = spkMask[off + x];
                    if (v != prev) { tr++; prev = v; }
                }
                if (tr >= 6) spkTrRows++;
            }

            string spkSig = "N";
            if (spkCov >= p.Cfg("spk_min_cov", 0.006) && spkCov <= 0.25 && spkTrRows >= 4)
            {
                snap.SpeakerRoi = spkRect;
                spkSig = FastBitmapUtil.GridSig(spkMask, spkRect.Width, spkRect.Height, 16, 3);
                edits.Add(new KeyValuePair<Rectangle, bool[]>(spkRect, spkMask));
            }
            else
            {
                snap.SpeakerText = "";
            }

            snap.HasDialogue = true;
            snap.DialogueRoi = dlgRect;
            snap.DialogueWhiteCount = dlgCnt + (snap.SpeakerText == null ? spkCnt : 0);
            snap.DialogueSignature = spkSig + "|" + FastBitmapUtil.GridSig(dlgMask, rw, rh, 48, 10);
            edits.Add(new KeyValuePair<Rectangle, bool[]>(dlgRect, dlgMask));
        }

        private static void DetectChoices(byte[] buf, int stride, int W, int H, GameProfile p,
            DetectionSnapshot snap, List<KeyValuePair<Rectangle, bool[]>> edits)
        {
            int y0 = (int)(H * p.Cfg("choice_y0", 0.44));
            int y1 = (int)(H * p.Cfg("choice_y1", 0.765));
            int iconX0 = (int)(W * p.Cfg("choice_icon_x0", 0.635));
            int iconX1 = (int)(W * p.Cfg("choice_icon_x1", 0.698));
            int bgX0 = (int)(W * p.Cfg("choice_bg_x0", 0.70));
            int bgX1 = (int)(W * p.Cfg("choice_bg_x1", 0.915));
            int cropX0 = (int)(W * p.Cfg("choice_crop_x0", 0.695));
            int cropX1 = (int)(W * p.Cfg("choice_crop_x1", 0.945));
            int darkMax = (int)p.Cfg("choice_dark_max", 108);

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
                if (tot > 0 && (double)dark / tot >= 0.48) isPillRow[r] = true;
            }

            var iconRow = new bool[nRows];
            for (int r = 0; r < nRows; r++)
            {
                if (!isPillRow[r]) continue;
                int y = y0 + r;
                int wCnt = 0;
                for (int x = iconX0; x < iconX1; x++)
                {
                    if (FastBitmapUtil.Luma(buf, stride, x, y) >= 182 && FastBitmapUtil.Sat(buf, stride, x, y) <= 58)
                        wCnt++;
                }
                if (wCnt >= Math.Max(3, (iconX1 - iconX0) / 16)) iconRow[r] = true;
            }

            var rects = new List<Rectangle>();
            var sigParts = new List<string>();
            int minIconH = Math.Max(5, (int)(H * 0.012));
            int maxIconH = Math.Max(minIconH + 8, (int)(H * 0.044));
            int rad = Math.Max(2, (int)Math.Round(H / 260.0));
            int i = 0;
            while (i < nRows)
            {
                if (!iconRow[i]) { i++; continue; }
                int s = i, e = i, gap = 0;
                while (i < nRows)
                {
                    if (iconRow[i]) { gap = 0; e = i; }
                    else { gap++; if (gap > Math.Max(2, H / 180)) break; }
                    i++;
                }
                int ih = e - s + 1;
                if (ih < minIconH || ih > maxIconH) continue;

                int bandTop = y0 + Math.Max(0, s - (int)(H * 0.012));
                int bandBot = y0 + Math.Min(nRows - 1, e + (int)(H * 0.014)) + 1;
                if (rects.Count > 0 && bandTop < rects[rects.Count - 1].Bottom + 2)
                    bandTop = rects[rects.Count - 1].Bottom + 2;
                if (bandBot - bandTop < minIconH) continue;

                var rect = Rectangle.FromLTRB(cropX0, bandTop, cropX1, bandBot);
                int tCnt;
                bool[] mask = FastBitmapUtil.BuildMask(rect, (x, y) => FastBitmapUtil.IsEdgedWhite(buf, stride, W, H, x, y, 175, 58, 122, rad), out tCnt);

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
                    if (tr >= 6) trRows++;
                }
                if (maxTr < 8 || trRows < 4) continue;

                rects.Add(rect);
                sigParts.Add(string.Format("{0}:{1}", bandTop * 100 / H, (bandBot - bandTop) * 100 / H));
                edits.Add(new KeyValuePair<Rectangle, bool[]>(rect, mask));
            }

            // Keep only choices forming a contiguous bottom-anchored stack (Genshin options stack upward from y ~0.70-0.75)
            if (rects.Count > 1)
            {
                int keepFrom = rects.Count - 1;
                while (keepFrom > 0 && (rects[keepFrom].Top - rects[keepFrom - 1].Bottom) <= (int)(H * 0.085))
                    keepFrom--;
                if (keepFrom > 0)
                {
                    rects.RemoveRange(0, keepFrom);
                    sigParts.RemoveRange(0, keepFrom);
                }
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
