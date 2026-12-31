# 車牌偵測模型來源與授權

## 附帶模型

- 檔案：`plate-yolo.onnx`（檔名沿用本專案既有設定，內容不是 YOLO）
- 原始模型：`tinylens/license-plate-detector-base`
- 原始檔案：`onnx/model_quantized.onnx`（D-FINE small、int8 動態量化）
- 來源：https://huggingface.co/tinylens/license-plate-detector-base
- 下載版本（Hugging Face revision）：`ed709402b28728add4d6a39d64850ad4ba4b4865`
- SHA-256：`dfd649c807cb7502e309ccc22fa2fe7a4913a87cbe0ac8313560f88b7ca37c34`
- 檔案大小：29,617,926 bytes
- 修改：僅重新命名為 `plate-yolo.onnx`，權重未修改。
- 輸入：`pixel_values`，float32 `[1,3,640,640]`，RGB、0~1、直接縮放至 640×640
- 輸出：`scores` float32 `[1,300,1]`；`boxes` float32 `[1,300,4]`（cx、cy、w、h 正規化座標）

## 授權與歸屬

- 模型權重與模型作者程式碼：Apache License 2.0；全文見同目錄 `LICENSE-APACHE-2.0.txt`。
- 起始權重：`ustc-community/dfine-small-coco`（D-FINE，Apache-2.0）
  https://huggingface.co/ustc-community/dfine-small-coco
- 訓練／測試資料：Open Images V7。標註與標籤由 Google LLC 以 CC BY 4.0 授權；影像依 Open Images 說明列為 CC BY 2.0（Flickr 原作者授權）。本專案未附訓練影像。
  https://openimages.storage.googleapis.com/web/factsfigures_v7.html

Apache-2.0 允許商業使用、修改與再散布，但再散布時須保留授權與歸屬通知。若將本系統交付或販售，請一併保留本檔與 `LICENSE-APACHE-2.0.txt`。

## 已知限制

模型作者以 Open Images 日常照片評估；固定停車場攝影機、夜間紅外線、機車正面與少見地區車牌未分別量測。模型只定位車牌，不讀取字元；本系統後續仍以 Tesseract OCR 讀牌。正式使用前應以現場攝影機角度、光線與台灣車牌實測。
