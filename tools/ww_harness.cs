// Offline harness for WutheringWavesDetector: runs the real detector + Windows OCR on saved screenshots.
// Built and run by tools/ww_test.ps1 (never touches bin\GameTranslator.exe).
using System;
using System.Drawing;
using System.IO;
using System.Text;

namespace GameTranslator
{
    public static class WwHarness
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length < 2) { Console.WriteLine("usage: ww_harness <profile.json> <png...> [-dump dir]"); return 2; }
            var profile = JsonUtil.LoadFile<GameProfile>(args[0]);
            string dump = null;
            var ocr = new OcrEngineService(profile.source_lang);
            var det = new WutheringWavesDetector();
            for (int a = 1; a < args.Length; a++)
            {
                if (string.Equals(args[a], "-dump", StringComparison.OrdinalIgnoreCase) && a + 1 < args.Length) { dump = args[++a]; Directory.CreateDirectory(dump); continue; }
                string path = args[a];
                using (var src = new Bitmap(path))
                using (var frame = src.Clone(new Rectangle(0, 0, src.Width, src.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var snap = det.Analyze(frame, profile);
                    long ms = sw.ElapsedMilliseconds;
                    string name = Path.GetFileNameWithoutExtension(path);
                    Console.WriteLine("== {0}  ({1} ms)  dialogue={2} choices={3}", name, ms, snap.HasDialogue, snap.HasChoices ? snap.ChoiceRects.Count : 0);
                    var client = new Rectangle(0, 0, frame.Width, frame.Height);
                    if (snap.HasDialogue)
                    {
                        string spk;
                        if (snap.SpeakerText != null) spk = "(narration)";
                        else using (var b = frame.Clone(Rectangle.Intersect(snap.SpeakerRoi, client), frame.PixelFormat))
                                spk = ocr.RecognizeText(b, Math.Max(140, profile.ocr_target_height / 2), " ");
                        string body;
                        using (var b = frame.Clone(Rectangle.Intersect(snap.DialogueRoi, client), frame.PixelFormat))
                            body = ocr.RecognizeText(b, profile.ocr_target_height, "\n");
                        Console.WriteLine("  speaker: {0}   roi={1}", spk, snap.SpeakerRoi);
                        Console.WriteLine("  text   : {0}", body.Replace("\n", " / "));
                        Console.WriteLine("  dlgRoi : {0} sig={1}", snap.DialogueRoi, snap.DialogueSignature.Length > 40 ? snap.DialogueSignature.Substring(0, 40) + "..." : snap.DialogueSignature);
                        if (dump != null)
                        {
                            using (var b = frame.Clone(Rectangle.Intersect(snap.DialogueRoi, client), frame.PixelFormat)) b.Save(Path.Combine(dump, name + "_dlg.png"));
                            if (snap.SpeakerText == null)
                                using (var b = frame.Clone(Rectangle.Intersect(snap.SpeakerRoi, client), frame.PixelFormat)) b.Save(Path.Combine(dump, name + "_spk.png"));
                        }
                    }
                    if (snap.HasChoices)
                    {
                        Console.WriteLine("  choiceSig: {0}", snap.ChoicesSignature);
                        int i = 0;
                        foreach (var r in snap.ChoiceRects)
                        {
                            using (var b = frame.Clone(Rectangle.Intersect(r, client), frame.PixelFormat))
                            {
                                Console.WriteLine("  choice{0}: {1}  {2}", ++i, ocr.RecognizeText(b, 160, " "), r);
                                if (dump != null) b.Save(Path.Combine(dump, name + "_ch" + i + ".png"));
                            }
                        }
                    }
                }
            }
            return 0;
        }
    }
}
