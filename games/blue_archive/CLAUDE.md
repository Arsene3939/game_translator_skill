# ブルーアーカイブ (Blue Archive JP) 操作備忘

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)；實作在 [Detectors.cs](../../src/Detectors.cs)（`BlueArchiveDetector`），參數與譯名見 `profile.json`、`glossary.json`。

## 視窗與前提
- **程序 / 標題**：`BlueArchive` / 含 `ブルーアーカイブ`，支援全螢幕與視窗模式（1080p / 1440p 比例座標）。

## 遊戲特有注意
- 說話者欄右側偶爾附帶淡藍色學園／社團名（如 `シロコ アビドス対策委員会`），OCR 會接在同一行，翻譯時可自然拆開。
- 劇情背景常含霓虹招牌英文字（`WAR`、`PACHINKO`、`DVD`），選項偵測必須保留寬幅低飽和橫條篩選。
- 若活動出現深色或非置中選項而未被抓到，可調 `profile.json` 的 `blue_archive.choice_*` 或改用 `Win+Shift+Q` 框選提問。

## 離線除錯
- `python tools/sim_choices.py <2560x1440 截圖> [weak]`：列出每個候選選項被保留／丟棄原因。
- 實機選項除錯縮圖存於 `state\debug\choices_*_{emitted|rejected}.png`（最多保留 30 張）。
