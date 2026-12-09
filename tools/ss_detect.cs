// Offline harness: runs the real StellaSoraDetector (+ Windows OCR) on screenshots of the game client area.
// Build & run via tools/ss_detect.ps1 <png...>
using System;
using System.Drawing;
using System.IO;
using System.Text;

namespace GameTranslator
{
    public static class SsDetectMain
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            string root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
            string profPath = Environment.GetEnvironmentVariable("SS_PROFILE");
            if (string.IsNullOrEmpty(profPath)) profPath = @"D:\Agent\game_translator_skill\games\stella_sora\profile.json";
            var prof = JsonUtil.LoadFile<GameProfile>(profPath);
            prof.detector_config["nopin_settle_ms"] = 0;   // single frames: no temporal debounce
            bool ocr = Environment.GetEnvironmentVariable("SS_NOOCR") != "1";
            var eng = ocr ? new OcrEngineService(prof.source_lang) : null;
            foreach (var path in args)
            {
                var det = new StellaSoraDetector();
                using (var src = new Bitmap(path))
                using (var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    var s = det.Analyze(bmp, prof);
                    string layout = s.HasDialogue && s.DialogueSignature != null ? s.DialogueSignature.Split(':')[0] : "-";
                    Console.WriteLine("{0}: dialogue={1} layout={2} choices={3}", Path.GetFileName(path), s.HasDialogue, layout, s.HasChoices ? s.ChoiceRects.Count : 0);
                    if (s.HasDialogue && ocr)
                    {
                        string spk = s.SpeakerText;
                        if (spk == null && !s.SpeakerRoi.IsEmpty)
                            using (var c = bmp.Clone(s.SpeakerRoi, bmp.PixelFormat)) spk = "[ocr] " + eng.RecognizeText(c, 190, " ");
                        string body;
                        using (var c = bmp.Clone(s.DialogueRoi, bmp.PixelFormat)) body = eng.RecognizeText(c, prof.ocr_target_height, " / ");
                        Console.WriteLine("    speaker: {0}\n    body   : {1}", spk, body);
                    }
                    foreach (var r in s.ChoiceRects)
                    {
                        string t = "";
                        if (ocr) using (var c = bmp.Clone(r, bmp.PixelFormat)) t = eng.RecognizeText(c, 160, " ");
                        Console.WriteLine("    choice {0}: {1}", r, t);
                    }
                }
            }
            return 0;
        }
    }
}
