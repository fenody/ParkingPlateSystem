using OpenCvSharp;

namespace ParkingPlateSystem.Services;

/// <summary>
/// USB 攝影機背景擷取：即時畫面、車牌辨識、連續畫面投票、冷卻防重複、自動進出場。
/// </summary>
public class CameraService(
    RecognitionService recognition,
    ParkingService parking,
    IConfiguration config,
    ILogger<CameraService> log) : BackgroundService
{
    private readonly object _lock = new();
    private byte[]? _latestJpeg;
    private readonly Queue<(string Plate, DateTime At)> _votes = new();
    private readonly Dictionary<string, DateTime> _cooldown = new();
    private readonly Dictionary<string, DateTime> _lastSeen = new();

    public bool CameraOk { get; private set; }
    public string Status { get; private set; } = "攝影機啟動中…";
    /// <summary>目前畫面解析度（實際擷取到的寬×高），攝影機未運作時為 0。</summary>
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }
    /// <summary>攝影機擷取影格率（近 2 秒滑動平均；辨識在背景執行不拖慢畫面），攝影機未運作時為 0。</summary>
    public double Fps { get; private set; }
    /// <summary>畫面平均亮度百分比 0–100（灰階平均/255×100，約每秒取樣更新），無畫面時為 null。</summary>
    public double? BrightnessPercent { get; private set; }
    private readonly Queue<DateTime> _frameTimes = new();
    private Detection? _lastDet;
    private string? _lastPlateText;
    private Task? _recogTask;
    private DateTime _lastBrightnessAt = DateTime.MinValue;
    public string? LastPlate { get; private set; }
    /// <summary>最近一次讀到的車牌與偵測信心（診斷顯示）。</summary>
    public string? LastSeenPlate { get; private set; }
    public float? LastSeenConfidence { get; private set; }
    /// <summary>最近一次 OCR 信心（Tesseract 平均信心，0–100%）；OCR 無結果時為 null，顯示 --。</summary>
    public float? LastSeenOcrConfidence { get; private set; }
    /// <summary>最近辨識診斷：投票中/冷卻中/已觸發進出場/OCR 讀不出等，讓使用者看得出卡在哪。</summary>
    public string? LastDiag { get; private set; }
    public DateTime? LastDiagAt { get; private set; }
    public string? LastMessage { get; private set; }
    public DateTime? LastEventAt { get; private set; }
    public event Action? Changed;

    public byte[]? LatestJpeg { get { lock (_lock) return _latestJpeg; } }
    /// <summary>最近偵測框（原圖座標）與車牌文字，供前端 Canvas 疊框；無偵測時為 null。</summary>
    public (int X, int Y, int W, int H, string? Plate, float? Confidence)? LastBox =>
        _lastDet is null ? null
        : (_lastDet.Box.X, _lastDet.Box.Y, _lastDet.Box.Width, _lastDet.Box.Height,
           _lastPlateText, _lastDet.Confidence);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        int index = config.GetValue("Parking:CameraIndex", 0);
        int width = config.GetValue("Parking:CameraWidth", 1280);
        int height = config.GetValue("Parking:CameraHeight", 720);
        int voteRequired = config.GetValue("Parking:VoteRequired", 3);
        int voteWindow = config.GetValue("Parking:VoteWindowSeconds", 6);
        int cooldownSec = config.GetValue("Parking:CooldownSeconds", 60);
        // 車牌離開畫面超過此秒數後再出現，視為重新到達（出場），清除冷卻不擋出場
        int absentResetSec = config.GetValue("Parking:PlateAbsentResetSeconds", 5);
        var snapshotFolder = config["Parking:SnapshotFolder"] ?? "snapshots";
        Directory.CreateDirectory(snapshotFolder);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var capture = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
                capture.Set(VideoCaptureProperties.FrameWidth, width);
                capture.Set(VideoCaptureProperties.FrameHeight, height);
                if (!capture.IsOpened())
                {
                    CameraOk = false;
                    ResetStats();
                    Status = $"無法開啟 USB 攝影機（索引 {index}），請檢查連接與 appsettings 的 CameraIndex。5 秒後重試…";
                    Changed?.Invoke();
                    await Task.Delay(5000, ct);
                    continue;
                }
                CameraOk = true;
                Status = $"攝影機運作中（索引 {index}）" +
                         (recognition.HasModel ? "，D-FINE 車牌模型辨識" : "，輪廓偵測備援（未放模型）") +
                         (recognition.HasOcr ? "" : "，⚠ 缺 tessdata OCR 資料");
                Changed?.Invoke();

                await CaptureLoopAsync(capture, snapshotFolder, voteRequired, voteWindow,
                    cooldownSec, absentResetSec, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                CameraOk = false;
                ResetStats();
                Status = $"攝影機錯誤：{ex.Message}，5 秒後重試…";
                log.LogError(ex, "攝影機擷取錯誤");
                Changed?.Invoke();
                await Task.Delay(5000, ct);
            }
        }
    }

    private async Task CaptureLoopAsync(VideoCapture capture, string snapshotFolder,
        int voteRequired, int voteWindow, int cooldownSec, int absentResetSec,
        CancellationToken ct)
    {
        using var frame = new Mat();
        while (!ct.IsCancellationRequested && capture.Read(frame) && !frame.Empty())
        {
            UpdateStats(frame);
            // 辨識在背景跑（模型推論約 0.3–0.5 秒），擷取與畫面更新不被拖慢；
            // 上一輪辨識完成才送下一幀，永遠用最新畫面。
            if (_recogTask is null || _recogTask.IsCompleted)
            {
                var clone = frame.Clone();
                _recogTask = Task.Run(() => RecognizeInBackgroundAsync(clone, snapshotFolder,
                    voteRequired, voteWindow, cooldownSec, absentResetSec), ct);
            }
            // 框線改由前端 Canvas 疊加，串流畫面保持原圖（截圖仍在辨識副本上畫框）
            lock (_lock) _latestJpeg = frame.ImEncode(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 80));
            await Task.Delay(30, ct); // 畫面約 30 fps 上限，辨識速度由背景任務決定
        }
    }

    private async Task RecognizeInBackgroundAsync(Mat clone, string snapshotFolder,
        int voteRequired, int voteWindow, int cooldownSec, int absentResetSec)
    {
        try
        {
            using (clone)
            {
                var (plate, det, ocrConf) = recognition.Recognize(clone);
                _lastDet = det;
                _lastPlateText = plate;
                // 偵測信心只在首頁診斷列顯示一次；OCR 失敗時清掉舊車牌，避免新舊資訊混在一起
                LastSeenPlate = plate;
                LastSeenConfidence = det?.Confidence;
                LastSeenOcrConfidence = ocrConf;
                if (plate is null && det is not null)
                    SetDiag("框到車牌，但 OCR 讀不出號碼或格式不符，未觸發");
                else
                    SetDiag("未偵測到車牌");
                if (plate is not null && det is not null)
                {
                    DrawDetection(clone, det, plate);
                    await HandleVoteAsync(plate, clone, snapshotFolder, voteRequired, voteWindow, cooldownSec, absentResetSec, det.Confidence, ocrConf);
                }
            }
        }
        catch (Exception ex) { log.LogError(ex, "車牌辨識錯誤"); }
    }

    private static void DrawDetection(Mat frame, Detection det, string? plateText)
    {
        Cv2.Rectangle(frame, det.Box, Scalar.LimeGreen, 3);
        if (plateText is not null)
            Cv2.PutText(frame, plateText, new Point(det.Box.X, Math.Max(30, det.Box.Y - 10)),
                HersheyFonts.HersheySimplex, 1.2, Scalar.LimeGreen, 3);
    }

    private void ResetStats()
    {
        FrameWidth = 0;
        FrameHeight = 0;
        Fps = 0;
        BrightnessPercent = null;
        _frameTimes.Clear();
    }

    private void UpdateStats(Mat frame)
    {
        var now = DateTime.Now;
        FrameWidth = frame.Width;
        FrameHeight = frame.Height;

        // 影格率：近 2 秒內幀數的滑動平均
        _frameTimes.Enqueue(now);
        while (_frameTimes.Count > 0 && (now - _frameTimes.Peek()).TotalSeconds > 2)
            _frameTimes.Dequeue();
        if (_frameTimes.Count >= 2)
        {
            var span = (now - _frameTimes.Peek()).TotalSeconds;
            Fps = span > 0 ? (_frameTimes.Count - 1) / span : 0;
        }

        // 亮度：約每秒取樣一次，縮小到 64×36 灰階取平均，避免耗效能
        if ((now - _lastBrightnessAt).TotalSeconds >= 1)
        {
            _lastBrightnessAt = now;
            using var small = new Mat();
            using var gray = new Mat();
            Cv2.Resize(frame, small, new Size(64, 36));
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            BrightnessPercent = Cv2.Mean(gray).Val0 / 255.0 * 100.0;
        }
    }

    private void SetDiag(string msg)
    {
        LastDiag = msg;
        LastDiagAt = DateTime.Now;
    }

    private async Task HandleVoteAsync(string plate, Mat frame, string folder,
        int voteRequired, int voteWindow, int cooldownSec, int absentResetSec,
        float? detConfidence = null, float? ocrConfidence = null)
    {
        var now = DateTime.Now;
        // 進場鎖定優先於一切：鎖定期內同車牌（含模糊相似）不得觸發出場，
        // 車牌離開畫面清除冷卻的機制不得繞過（鎖定以進場時間為準，查資料庫）。
        var entryLock = await parking.GetEntryLockAsync(plate);
        if (entryLock is not null)
        {
            _lastSeen[plate] = now;
            // 清掉相似車牌的票，避免鎖定一結束就用鎖定期內的舊票立刻觸發
            var kept = _votes.Where(v => !PlateFormat.Similar(v.Plate, plate)).ToList();
            _votes.Clear();
            foreach (var v in kept) _votes.Enqueue(v);
            SetDiag($"讀到 {plate}，進場鎖定中，剩 {entryLock.RemainingSeconds} 秒可出場");
            return;
        }
        // 車牌曾離開畫面一段時間再出現＝重新到達（多半是出場），清除冷卻，
        // 避免進場後短時間出場被冷卻擋下、看起來「只進不出」。
        if (_lastSeen.TryGetValue(plate, out var seenAt) && (now - seenAt).TotalSeconds > absentResetSec)
            foreach (var key in _cooldown.Keys.Where(k => PlateFormat.Similar(k, plate)).ToList())
                _cooldown.Remove(key);
        _lastSeen[plate] = now;

        _votes.Enqueue((plate, now));
        while (_votes.Count > 0 && (now - _votes.Peek().At).TotalSeconds > voteWindow) _votes.Dequeue();
        // OCR 讀值在差一字的兩種寫法間跳動時，相似車牌合併計票，避免永遠湊不滿
        int votes = _votes.Count(v => PlateFormat.Similar(v.Plate, plate));
        if (votes < voteRequired)
        {
            SetDiag($"讀到 {plate}，投票確認中（{votes}/{voteRequired}），請讓車牌停留在畫面中");
            return;
        }
        // 冷卻也涵蓋相似車牌，避免 OCR 差一字的變體繞過冷卻、進場後立刻誤觸出場
        var until = _cooldown.Where(kv => PlateFormat.Similar(kv.Key, plate))
            .Select(kv => kv.Value).DefaultIfEmpty(DateTime.MinValue).Max();
        if (now < until)
        {
            SetDiag($"讀到 {plate}，但冷卻中（剩 {(until - now).TotalSeconds:F0} 秒），未觸發。" +
                    "把車牌移出畫面 5 秒以上再出現，或等冷卻結束，即可觸發出場（進場鎖定期內除外）");
            return;
        }

        _cooldown[plate] = now.AddSeconds(cooldownSec);
        _votes.Clear();
        var file = $"{now:yyyyMMdd_HHmmss}_{plate}.jpg";
        Cv2.ImWrite(Path.Combine(folder, file), frame);
        var result = await parking.ProcessPlateAsync(plate, file);
        LastPlate = plate;
        LastMessage = result.Message +
            $"（偵測信心 {(detConfidence is null ? "--" : detConfidence.Value.ToString("F2"))}" +
            $"｜OCR 信心 {(ocrConfidence is null ? "--" : ocrConfidence.Value.ToString("F0") + "%")}）";
        SetDiag(result.Success ? $"已觸發：{result.Message}" : $"已辨識 {plate} 但未觸發：{result.Message}");
        LastEventAt = now;
        log.LogInformation("{Message}", result.Message);
        Changed?.Invoke();
    }
}
