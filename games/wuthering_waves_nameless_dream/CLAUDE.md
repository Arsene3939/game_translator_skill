# 鳴潮「第二索拉：未名之夢」操作備忘

通用偵測器設計原則見 [DETECTORS.md](../../DETECTORS.md)；實作在 [Detectors.WutheringWaves.cs](../../src/Detectors.WutheringWaves.cs)（`wuthering_waves_vn`），參數與譯名見 `profile.json`、`glossary.json`（並繼承 `games\wuthering_waves\glossary.json`）。

## 範圍與啟動前提
- **僅支援 3.8 視覺小說活動「第二ソラリス：題なき夢」**（含米白紙張對話框、右側選項、黑底置中旁白）；不適用於主線開放世界劇情。
- **遊戲文字語言須設為日文**（語音不限）；校準於 2560×1440 全螢幕。
- 程序 `Client-Win64-Shipping`（啟動器標題也叫「鳴潮」，須以程序名比對）。

## 遊戲特有注意（踩坑備忘）
- 框右下 `▼` 在**打字期間就會出現**，不可拿來當「整句已打完」的訊號。
- 部分場景（管理畫面上疊對話）**沒有右上 HUD**，不可用 HUD 當劇情閘門。
- 主角名字為玩家自訂名，說話時左下有主角立繪壓過框左緣（`x < 0.234`）。
- 淺藍名牌下方有一排藍色裝飾小字，文字遮罩必須以偏藍色排除。

## 離線除錯
- `powershell -File tools\ww_test.ps1 <2560x1440 截圖...> [-Dump <資料夾>]`
- 代表性樣本位於 `state\debug\ww_samples\`。
