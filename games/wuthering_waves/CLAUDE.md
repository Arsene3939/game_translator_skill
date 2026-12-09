# 鳴潮 (Wuthering Waves) — 主線劇情 Profile

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)。

## UI 分離與共用術語架構
鳴潮本體（`Client-Win64-Shipping`）內不同玩法的對話 UI 差異極大，因此拆成獨立 Profile（各自獨立偵測器、ROI 與紀錄檔），透過 `"glossary_extends": "wuthering_waves"` 共用本資料夾的 `glossary.json`：
- **`wuthering_waves`（本資料夾）**：預留給主線／伴星任務開放世界劇情（底部無框字幕，待日後實機校準專屬偵測器）。
- **`wuthering_waves_nameless_dream`**：3.8 視覺小說活動「第二索拉：未名之夢」（見 [../wuthering_waves_nameless_dream/CLAUDE.md](../wuthering_waves_nameless_dream/CLAUDE.md)）。

## 術語分工
- 角色名與共通世界觀詞彙放本資料夾 `glossary.json`；活動限定詞彙放子活動 `glossary.json`（系統自動合併、子活動優先覆寫且即時熱重載）。
