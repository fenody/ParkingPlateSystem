using Microsoft.EntityFrameworkCore;
using ParkingPlateSystem.Models;

namespace ParkingPlateSystem.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<ParkingRecord> Records => Set<ParkingRecord>();
    public DbSet<ParkingSettings> Settings => Set<ParkingSettings>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ParkingRecord>().HasIndex(r => new { r.Plate, r.ExitTime });
        b.Entity<ParkingSettings>().HasData(new ParkingSettings());
    }
}
