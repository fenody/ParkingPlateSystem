namespace ParkingPlateSystem.Models;

public class ParkingRecord
{
    public int Id { get; set; }
    public string Plate { get; set; } = "";
    public DateTime EntryTime { get; set; }
    public DateTime? ExitTime { get; set; }
    public decimal? Fee { get; set; }
    public string? EntryImage { get; set; }
    public string? ExitImage { get; set; }
    public bool IsManual { get; set; }
    public string? Note { get; set; }
    public bool IsInYard => ExitTime is null;
    public TimeSpan Duration => (ExitTime ?? DateTime.Now) - EntryTime;
}

public enum RoundingMode { CeilHour, HalfHour, PerMinute }
public enum GateMode { Auto, EntryOnly, ExitOnly }

public class ParkingSettings
{
    public int Id { get; set; } = 1;
    public decimal HourlyRate { get; set; } = 30m;       // 每小時費率（元）
    public int FreeMinutes { get; set; } = 15;           // 免費分鐘
    public decimal DailyCap { get; set; } = 300m;        // 每日上限（0 = 不限）
    public RoundingMode Rounding { get; set; } = RoundingMode.CeilHour;
    public GateMode Mode { get; set; } = GateMode.Auto;  // 自動：不在場→進場，在場→出場
    public int CameraIndex { get; set; } = 0;
}
