# 停車場車牌辨識系統 ParkingPlateSystem

以 Blazor Server（.NET 11 + EF + SQLite）結合 USB 攝影機的停車場車牌辨識系統，自動記錄車輛進出場並計時計費。

![即時辨識畫面](docs/screenshot.png)

## 功能

- USB 攝影機即時畫面（MJPEG 串流 + Canvas 偵測框疊加）
- 車牌偵測：D-FINE 模型（ONNX）框選車牌，輪廓偵測備援
- 車牌辨識：Tesseract OCR，連續畫面投票確認，模糊比對（差一字/易混字元）
- 進出場規則：進場後 60 秒鎖定（同車牌不得觸發出場），冷卻防重複，車牌離開畫面 5 秒清除冷卻
- 計費：費率、免費分鐘、每日上限可設定
- 在場管理、歷史紀錄、手動修正放行、進出場截圖
- SQLite 資料庫，繁體中文介面
- 安全標頭、TLS 1.2/1.3、Antiforgery Cookie Secure

## 需求

- .NET 11 SDK
- USB 攝影機
- Windows（攝影機以 DirectShow 擷取）

## NuGet 套件
- Microsoft.AspNetCore.Internal.Assets 11.0.1
- Microsoft.EntityFrameworkCore.Sqlite 11.0.1
- Microsoft.ML.OnnxRuntime 1.32.0
- OpenCvSharp4 4.14.0.20261127
- OpenCvSharp4.runtime.win 4.14.0.20261127
- Tesseract 5.2.0
- 以上套件若要使用，請記得更新至最新版本，以確保安全性與穩定性

## 執行

```
dotnet run
```

瀏覽器開 https://localhost:5001

## 設定

`appsettings.json` 的 `Parking` 區段：攝影機索引、解析度、投票次數、冷卻秒數、進場鎖定秒數等。

## 授權

- 車牌偵測模型 tinylens/license-plate-detector-base（D-FINE small int8 ONNX），Apache-2.0 授權
- 訓練資料 Open Images V7（CC BY）
- 使用或散布時請保留模型授權檔

## 建置心得

- 車牌偵測模型是用 tinylens 的開源模型，所以辨識率不會太高，對於車牌的角度、光線、模糊、遮蔽都很敏感
- 建議使用者自行購買商用模型(高辨識率)或自行建置訓練模型