# ステラソラ（星塔旅人 Stella Sora，日服）操作備忘

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)；實作在 [Detectors.StellaSora.cs](../../src/Detectors.StellaSora.cs)（`stella_sora`），參數與譯名見 `profile.json`、`glossary.json`。

## 視窗與啟動前提
- **執行環境**：雷電模擬器 LDPlayer 9（`F:\LDPlayer\LDPlayer9\dnplayer.exe`，程序 `dnplayer`），實例名「日」（日服日文；另有台服實例「台」）。若日服未開且有其他標題含「日」的視窗，可能抓錯目標（閘門嚴格不會誤觸）。
- **必須全螢幕**（F11／模擬器右上全螢幕鈕，主螢幕 2560×1440、內部 1920×1080）：視窗模式含模擬器標題列與右側工具列，ROI 會偏掉，**不支援**。
- `CopyFromScreen` 抓螢幕畫素，模擬器須保持在主螢幕最上層。

## 支援範圍與特有注意（踩坑備忘）
- 支援主線劇情 5 種版面（`box` / `thought` 深色心聲雲朵框 / `cinema` / `cg` / `center`）與 2 種選項（`center` / `right`）；**不支援**「学園」活動（另一套 UI，右上 E/Tab/C/Esc/R 圓鈕）及疊在場景圖上的地點字卡。
- 右上工具列 Z/Tab/Ctrl 可被 Q 收合，劇情閘門只能依賴 Q、X 兩顆圓鈕。
- `box` 名牌右側緊鄰青色裝飾與動態背景，`box_speaker` ROI 必須嚴格內縮於白牌內，避免角色呼吸造成重複 OCR。
- 少數跳過打字的句子不會出現定位針，靠 `nopin_settle_ms` 備援；多選項尚未大量實機驗證。
- `cinema` 版面說話者在台詞行內（「名前：台詞」），由翻譯代理拆成「說話者｜譯文」。

## 離線工具與樣本
- `powershell -File tools\ss_detect.ps1 <png...>`：編譯並執行實際偵測器＋OCR（`$env:SS_NOOCR='1'` 僅看分類）。
- `python tools\ss_sim.py <png...>`：印出各閘門特徵值與候選選項留棄原因；`python tools\ss_observe.py <dir> <分鐘>`：唯讀觀察自動播放截圖。
- 樣本位於 `tools\ss_samples\`。
