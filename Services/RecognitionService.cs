using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using Tesseract;
// OpenCvSharp 與 Tesseract 都有 Rect 型別，明確指定用 OpenCvSharp 的，避免模稜兩可
// ASP.NET Core 全域 using 引入的 Microsoft.AspNetCore.Builder.SessionOptions
// 與 ONNX Runtime 的同名型別衝突（CS0104），明確指定用 ONNX 的
using SessionOptions = Microsoft.ML.OnnxRuntime.SessionOptions;
using Rect = OpenCvSharp.Rect;
using Size = OpenCvSharp.Size;
using Point = OpenCvSharp.Point;

namespace ParkingPlateSystem.Services;

/// <summary>偵測框與信心。Confidence 為模型實際分數；輪廓備援無信心概念，為 null（不造假數字）。</summary>
public record Detection(Rect Box, float? Confidence);

/// <summary>
/// 車牌偵測 + OCR。
/// 偵測：有 ONNX 模型（models/plate-yolo.onnx，附 D-FINE 車牌模型）用模型；沒有則用 OpenCV 輪廓備援。
/// OCR：Tesseract（需 tessdata/eng.traineddata），白名單限定英數字。
/// </summary>
public class RecognitionService : IDisposable
{
    private readonly InferenceSession? _session;
    private readonly float _modelThreshold;
    private readonly string _tessData;
    private TesseractEngine? _ocrEngine;
    private readonly object _ocrLock = new();
    /// <summary>最近一次模型最高信心分數（診斷用，無模型時為 null）。</summary>
    public float? LastModelScore { get; private set; }
    private readonly ILogger<RecognitionService> _log;
    public bool HasModel => _session is not null;
    public bool HasOcr => File.Exists(Path.Combine(_tessData, "eng.traineddata"));

    public RecognitionService(IConfiguration config, ILogger<RecognitionService> log)
    {
        _log = log;
        _tessData = config["Parking:TessDataPath"] ?? "tessdata";
        // D-FINE 對螢幕翻拍、台灣車牌等非訓練場景信心偏低（實測正確框僅 0.19），
        // 門檻預設 0.15，靠後續 OCR 格式驗證 + 連續投票擋誤判，可在 appsettings 調整。
        _modelThreshold = config.GetValue("Parking:ModelThreshold", 0.15f);
        var modelPath = config["Parking:ModelPath"] ?? "models/plate-yolo.onnx";
        if (File.Exists(modelPath))
        {
            try
            {
                using var options = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount),
                    InterOpNumThreads = 1,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
                };
                _session = new InferenceSession(modelPath, options);
                _log.LogInformation("已載入車牌模型 {Path}，信心門檻 {Threshold}", modelPath, _modelThreshold);
            }
            catch (Exception ex) { _log.LogError(ex, "車牌模型載入失敗，改用輪廓偵測備援"); }
        }
        else _log.LogWarning("找不到車牌模型 {Path}，使用 OpenCV 輪廓偵測備援（準確率較低）", modelPath);
        if (!HasOcr) _log.LogWarning("找不到 {Path}/eng.traineddata，OCR 無法運作，請依 README 下載", _tessData);
    }

    /// <summary>
    /// 辨識一幀畫面，回傳校正後車牌、偵測框與 OCR 信心（Tesseract 平均信心，0–100%）。
    /// OCR 無結果時 OcrConfidence 為 null，顯示端應顯示 --，不造假數字。
    /// </summary>
    public (string? Plate, Detection? Det, float? OcrConfidence) Recognize(Mat frame)
    {
        (string? Plate, Detection? Det, float? OcrConfidence) TryCandidates(List<Detection> candidates)
        {
            float? bestOcrConf = null;
            foreach (var det in candidates.Take(5))
            {
                using var crop = CropPlate(frame, det.Box);
                var (raw, ocrConf) = Ocr(crop);
                if (ocrConf is not null)
                    bestOcrConf = bestOcrConf is null ? ocrConf : Math.Max(bestOcrConf.Value, ocrConf.Value);
                var plate = raw is null ? null : PlateFormat.TryCorrect(raw);
                if (plate is not null) return (plate, det, ocrConf);
            }
            return (null, candidates.FirstOrDefault(), bestOcrConf);
        }

        if (_session is not null)
        {
            var modelResult = TryCandidates(DetectYolo(frame));
            if (modelResult.Plate is not null) return modelResult;
            // 模型沒框到或 OCR 讀不出時，輪廓偵測備援再試（之前備援能抓到此車牌）
            var contourResult = TryCandidates(DetectContour(frame));
            if (contourResult.Plate is not null) return contourResult;
            // 都讀不出號碼時，優先顯示模型框（綠框），沒有才顯示輪廓框
            return (null, modelResult.Det ?? contourResult.Det,
                    modelResult.OcrConfidence ?? contourResult.OcrConfidence);
        }
        return TryCandidates(DetectContour(frame));
    }

    // ---------- ONNX 車牌模型 ----------
    // 附模型：D-FINE scores [1,300,1] + boxes [1,300,4]（cx,cy,w,h 正規化座標）。
    // 相容舊 YOLOv8 [1,5,N] 與 [1,N,6] 單一輸出，方便自行替換模型。
    private List<Detection> DetectYolo(Mat frame)
    {
        const int size = 640;
        var tensor = BuildInputTensor(frame, size);
        var inputName = _session!.InputMetadata.Keys.First();
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
        var outputs = results.ToDictionary(r => r.Name, r => r.AsTensor<float>());

        var candidates = new List<Detection>();
        // 附 D-FINE 模型：scores [1,300,1]（sigmoid 機率）+ boxes [1,300,4]（cx,cy,w,h）
        if (TryParseDFine(outputs, candidates, frame, size))
            return SortedCandidates(candidates);
        ParseYolo(outputs, candidates, frame, size);
        return SortedCandidates(candidates);
    }

    private static DenseTensor<float> BuildInputTensor(Mat frame, int size)
    {
        using var resized = new Mat();
        Cv2.Resize(frame, resized, new Size(size, size));
        Cv2.CvtColor(resized, resized, ColorConversionCodes.BGR2RGB);
        var tensor = new DenseTensor<float>(new[] { 1, 3, size, size });
        var span = tensor.Buffer.Span;
        int plane = size * size;
        var rows = resized.AsRows<Vec3b>();
        for (int y = 0; y < size; y++)
        {
            var row = rows[y];
            int offset = y * size;
            for (int x = 0; x < size; x++)
            {
                var px = row[x];
                span[offset + x] = px.Item0 / 255f;
                span[plane + offset + x] = px.Item1 / 255f;
                span[plane * 2 + offset + x] = px.Item2 / 255f;
            }
        }
        return tensor;
    }

    private static void ConsiderCandidate(List<Detection> candidates, Mat frame, int size,
        float cx, float cy, float w, float h, float conf,
        float threshold = 0.45f, bool normalized = false)
    {
        if (conf < threshold) return;
        // YOLO 座標可能是 0~1 或 0~640；D-FINE boxes 固定為 0~1 正規化座標
        float scale = normalized || cx <= 1.5f ? 1f : 1f / size;
        int x = (int)((cx * scale - w * scale / 2) * frame.Width);
        int y = (int)((cy * scale - h * scale / 2) * frame.Height);
        int bw = (int)(w * scale * frame.Width), bh = (int)(h * scale * frame.Height);
        var box = new Rect(x, y, bw, bh).Intersect(new Rect(0, 0, frame.Width, frame.Height));
        // 合理車牌框過濾：擋掉低門檻下整幅畫面或過窄的誤框
        double aspect = (double)box.Width / Math.Max(1, box.Height);
        if (box.Width > 40 && box.Height > 12 &&
            box.Width < frame.Width * 0.85 && box.Height < frame.Height * 0.7 &&
            aspect is >= 1.0 and <= 6.0)
            candidates.Add(new Detection(box, conf));
    }

    private static List<Detection> SortedCandidates(List<Detection> candidates) => candidates
        .OrderByDescending(c => c.Confidence)
        .GroupBy(c => (c.Box.X / 10, c.Box.Y / 10, c.Box.Width / 10, c.Box.Height / 10))
        .Select(g => g.First())
        .Take(5).ToList();

    private bool TryParseDFine(IReadOnlyDictionary<string, Tensor<float>> outputs,
        List<Detection> candidates, Mat frame, int size)
    {
        if (!outputs.TryGetValue("scores", out var scores) ||
            !outputs.TryGetValue("boxes", out var boxes))
            return false;
        var scoreDims = scores.Dimensions.ToArray();
        var boxDims = boxes.Dimensions.ToArray();
        if (scoreDims.Length != 3 || boxDims.Length != 3 ||
            scoreDims[1] != boxDims[1] || scoreDims[2] != 1 || boxDims[2] != 4)
            return false;
        float maxScore = float.MinValue;
        for (int i = 0; i < scoreDims[1]; i++)
        {
            maxScore = Math.Max(maxScore, scores[0, i, 0]);
            ConsiderCandidate(candidates, frame, size,
                boxes[0, i, 0], boxes[0, i, 1], boxes[0, i, 2], boxes[0, i, 3],
                scores[0, i, 0], threshold: _modelThreshold, normalized: true);
        }
        LastModelScore = maxScore;
        _log.LogDebug("D-FINE 最高信心 {Score:F3}，候選框 {Count} 個", maxScore, candidates.Count);
        return true;
    }

    private static void ParseYolo(IReadOnlyDictionary<string, Tensor<float>> outputs,
        List<Detection> candidates, Mat frame, int size)
    {
        var output = outputs.Values.First();
        var dims = output.Dimensions.ToArray();
        if (dims.Length == 3 && dims[1] <= 10) // YOLO [1, 5, N]
            for (int i = 0; i < dims[2]; i++)
                ConsiderCandidate(candidates, frame, size,
                    output[0, 0, i], output[0, 1, i], output[0, 2, i], output[0, 3, i], output[0, 4, i]);
        else if (dims.Length == 3) // YOLO [1, N, 6]
            for (int i = 0; i < dims[1]; i++)
                ConsiderCandidate(candidates, frame, size,
                    output[0, i, 0], output[0, i, 1], output[0, i, 2], output[0, i, 3], output[0, i, 4]);
    }

    // ---------- OpenCV 輪廓備援（無模型時） ----------
    private static List<Detection> DetectContour(Mat frame)
    {
        using var gray = new Mat();
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);
        using var edges = new Mat();
        Cv2.Canny(gray, edges, 60, 180);
        Cv2.FindContours(edges, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var found = new List<Detection>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            double aspect = (double)r.Width / Math.Max(1, r.Height);
            if (r.Width < frame.Width * 0.08 || r.Width > frame.Width * 0.7) continue;
            if (aspect is < 1.4 or > 5.5) continue;
            found.Add(new Detection(r, null)); // 輪廓備援沒有模型信心，不填假數字
        }
        return found.OrderByDescending(d => d.Box.Width * d.Box.Height).Take(5).ToList();
    }

    private static Mat CropPlate(Mat frame, Rect box)
    {
        var pad = new Rect(
            Math.Max(0, box.X - box.Width / 20), Math.Max(0, box.Y - box.Height / 10),
            Math.Min(frame.Width - Math.Max(0, box.X - box.Width / 20), box.Width + box.Width / 10),
            Math.Min(frame.Height - Math.Max(0, box.Y - box.Height / 10), box.Height + box.Height / 5));
        return new Mat(frame, pad).Clone();
    }

    /// <summary>OCR 回傳文字與 Tesseract 平均信心（GetMeanConfidence，正規化為 0–100%）；無文字時信心為 null。</summary>
    private (string? Text, float? ConfidencePercent) Ocr(Mat crop)
    {
        if (!HasOcr) return (null, null);
        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, gray, new Size(gray.Width * 3, gray.Height * 3), interpolation: InterpolationFlags.Cubic);
        Cv2.Threshold(gray, gray, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        var bytes = gray.ImEncode(".png");
        lock (_ocrLock)
        {
            _ocrEngine ??= new TesseractEngine(_tessData, "eng", EngineMode.Default);
            _ocrEngine.SetVariable("tessedit_char_whitelist", "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
            using var img = Pix.LoadFromMemory(bytes);
            using var page = _ocrEngine.Process(img, PageSegMode.SingleLine);
            var text = page.GetText();
            if (string.IsNullOrWhiteSpace(text)) return (text, null);
            // charlesw/tesseract 的 GetMeanConfidence 回傳 0–1（原生 0–100 除以 100）；
            // 防禦性正規化：<=1 視為比例乘 100，>1 視為已是百分比。
            float raw = page.GetMeanConfidence();
            float percent = raw <= 1f ? raw * 100f : raw;
            return (text, Math.Clamp(percent, 0f, 100f));
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _ocrEngine?.Dispose();
    }
}
