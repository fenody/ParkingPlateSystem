using Microsoft.EntityFrameworkCore;
using ParkingPlateSystem.Data;
using ParkingPlateSystem.Models;

namespace ParkingPlateSystem.Services;

public record GateResult(bool Success, string Message, ParkingRecord? Record);

/// <summary>進場鎖定資訊：同車牌（含模糊相似）在鎖定期內不得自動觸發出場。</summary>
public record EntryLockInfo(string Plate, int RemainingSeconds, DateTime UnlockAt);

public class ParkingService(IDbContextFactory<AppDbContext> dbFactory, IConfiguration config)
{
    /// <summary>進場鎖定秒數（appsettings Parking:EntryLockSeconds，預設 60；&lt;=0 表示停用）。以進場時間為準。</summary>
    private int EntryLockSeconds => config.GetValue("Parking:EntryLockSeconds", 60);

    public async Task<ParkingSettings> GetSettingsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Settings.FirstAsync();
    }

    public async Task SaveSettingsAsync(ParkingSettings s)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.Settings.Update(s);
        await db.SaveChangesAsync();
    }

    public async Task<List<ParkingRecord>> InYardAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Records.Where(r => r.ExitTime == null)
            .OrderBy(r => r.EntryTime).AsNoTracking().ToListAsync();
    }

    public async Task<List<ParkingRecord>> HistoryAsync(string? plate, DateTime? from, DateTime? to)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var q = db.Records.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(plate)) q = q.Where(r => r.Plate.Contains(plate.Trim().ToUpper()));
        if (from.HasValue) q = q.Where(r => r.EntryTime >= from.Value);
        if (to.HasValue) q = q.Where(r => r.EntryTime < to.Value.AddDays(1));
        return await q.OrderByDescending(r => r.EntryTime).Take(500).ToListAsync();
    }

    /// <summary>
    /// 查同車牌（含模糊相似比對）是否在進場鎖定期內。鎖定以資料庫進場時間為準，
    /// 車牌離開畫面清除冷卻的機制無法繞過；只進模式不適用（本來就不出場）。
    /// </summary>
    public async Task<EntryLockInfo?> GetEntryLockAsync(string plate)
    {
        int lockSec = EntryLockSeconds;
        if (lockSec <= 0) return null;
        await using var db = await dbFactory.CreateDbContextAsync();
        var settings = await db.Settings.FirstAsync();
        if (settings.Mode == GateMode.EntryOnly) return null;
        var now = DateTime.Now;
        var locked = (await db.Records.Where(r => r.ExitTime == null).ToListAsync())
            .Where(r => (r.Plate == plate || PlateFormat.Similar(r.Plate, plate))
                        && r.EntryTime.AddSeconds(lockSec) > now)
            .OrderByDescending(r => r.EntryTime)
            .FirstOrDefault();
        if (locked is null) return null;
        var unlockAt = locked.EntryTime.AddSeconds(lockSec);
        int remaining = Math.Max(1, (int)Math.Ceiling((unlockAt - now).TotalSeconds));
        return new EntryLockInfo(locked.Plate, remaining, unlockAt);
    }

    /// <summary>自動模式：不在場→進場，在場→出場計費。EntryOnly/ExitOnly 依設定強制。</summary>
    public async Task<GateResult> ProcessPlateAsync(string plate, string? snapshotPath, bool manual = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var settings = await db.Settings.FirstAsync();
        var open = await db.Records.FirstOrDefaultAsync(r => r.Plate == plate && r.ExitTime == null);
        // OCR 兩次讀值差一字時精確比對不到在場紀錄，會被當新車進場或擋下出場；
        // 在場清單有唯一高度相似車牌時，視為同一台車（出場比對），並記錄修正。
        string? fuzzyFrom = null;
        if (open is null && settings.Mode != GateMode.EntryOnly)
        {
            var candidates = (await db.Records.Where(r => r.ExitTime == null).ToListAsync())
                .Where(r => PlateFormat.Similar(r.Plate, plate)).ToList();
            if (candidates.Count == 1) { open = candidates[0]; fuzzyFrom = plate; plate = open.Plate; }
        }

        bool doEntry = settings.Mode switch
        {
            GateMode.EntryOnly => true,
            GateMode.ExitOnly => false,
            _ => open is null
        };

        if (doEntry)
        {
            if (open is not null) return new(false, $"{plate} 已在場內（{open.EntryTime:MM/dd HH:mm} 進場），不重複記錄。", open);
            var rec = new ParkingRecord
            {
                Plate = plate, EntryTime = DateTime.Now,
                EntryImage = snapshotPath, IsManual = manual
            };
            db.Records.Add(rec);
            await db.SaveChangesAsync();
            return new(true, $"{plate} 進場 {rec.EntryTime:HH:mm:ss}", rec);
        }
        else
        {
            if (open is null) return new(false, $"{plate} 查無進場紀錄，無法出場計費，請人工確認。", null);
            // 進場鎖定：以進場時間為準，鎖定期內自動辨識不得觸發出場（人工操作不受鎖定）。
            if (!manual && EntryLockSeconds > 0)
            {
                var unlockAt = open.EntryTime.AddSeconds(EntryLockSeconds);
                if (DateTime.Now < unlockAt)
                {
                    int remaining = Math.Max(1, (int)Math.Ceiling((unlockAt - DateTime.Now).TotalSeconds));
                    return new(false, $"{plate} 進場鎖定中，剩 {remaining} 秒可出場", open);
                }
            }
            if (fuzzyFrom is not null)
                open.Note = ((open.Note ?? "") + $" 出場辨識為 {fuzzyFrom}，與在場車牌 {plate} 高度相似，視為同一台車出場").Trim();
            open.ExitTime = DateTime.Now;
            open.ExitImage = snapshotPath;
            open.Fee = FeeCalculator.Calculate(open.EntryTime, open.ExitTime.Value, settings);
            await db.SaveChangesAsync();
            return new(true,
                $"{plate} 出場 {open.ExitTime:HH:mm:ss}，停車 {open.Duration.TotalHours:F1} 小時，費用 {open.Fee:0} 元", open);
        }
    }

    public async Task CorrectPlateAsync(int recordId, string newPlate)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rec = await db.Records.FindAsync(recordId);
        if (rec is null) return;
        rec.Note = $"車牌由 {rec.Plate} 人工修正";
        rec.Plate = newPlate;
        rec.IsManual = true;
        await db.SaveChangesAsync();
    }

    /// <summary>手動放行出場（不收費或自訂費用）。</summary>
    public async Task ManualExitAsync(int recordId, decimal fee)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rec = await db.Records.FindAsync(recordId);
        if (rec is null || rec.ExitTime is not null) return;
        rec.ExitTime = DateTime.Now;
        rec.Fee = fee;
        rec.IsManual = true;
        rec.Note = (rec.Note ?? "") + " 手動放行";
        await db.SaveChangesAsync();
    }
}
