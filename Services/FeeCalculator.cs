using ParkingPlateSystem.Models;

namespace ParkingPlateSystem.Services;

public static class FeeCalculator
{
    /// <summary>依設定計算費用。免費分鐘內 0 元；每日上限以 24 小時為一期套用。</summary>
    public static decimal Calculate(DateTime entry, DateTime exit, ParkingSettings s)
    {
        var minutes = (decimal)(exit - entry).TotalMinutes;
        if (minutes <= s.FreeMinutes) return 0m;

        var billable = minutes - s.FreeMinutes;
        decimal hours = s.Rounding switch
        {
            RoundingMode.CeilHour => Math.Ceiling(billable / 60m),
            RoundingMode.HalfHour => Math.Ceiling(billable / 30m) / 2m,
            _ => billable / 60m
        };
        var fee = hours * s.HourlyRate;

        if (s.DailyCap > 0)
        {
            var days = Math.Max(1m, Math.Ceiling(minutes / (24m * 60m)));
            fee = Math.Min(fee, s.DailyCap * days);
        }
        return Math.Round(fee, 0, MidpointRounding.AwayFromZero);
    }
}
