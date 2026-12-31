using System.Security.Authentication;
using Microsoft.EntityFrameworkCore;
using ParkingPlateSystem.Components;
using ParkingPlateSystem.Data;
using ParkingPlateSystem.Services;

var builder = WebApplication.CreateBuilder(args);

// TLS 只允許 1.2 以上（夜鴞黑箱掃描發現接受 TLS 1.0/1.1 交握）
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false; // 不洩漏伺服器種類（Server: Kestrel）
    options.ConfigureHttpsDefaults(https =>
        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
});

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// Antiforgery Cookie 強制 Secure（夜鴞黑箱掃描發現缺 Secure 屬性）
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
});
builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseSqlite("Data Source=parking.db"));
builder.Services.AddSingleton<RecognitionService>();
builder.Services.AddSingleton<ParkingService>();
builder.Services.AddSingleton<CameraService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraService>());

var app = builder.Build();

// 建立 SQLite 資料庫（不存在時自動建立，含預設費率）
{
    var factory = app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
}

if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/Error");

// 安全標頭（夜鴞黑箱掃描發現缺 HSTS / X-Frame-Options 等）
app.Use(async (ctx, next) =>
{
    var headers = ctx.Response.Headers;
    if (ctx.Request.IsHttps)
        headers.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
    headers.XFrameOptions = "SAMEORIGIN";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});
app.UseStaticFiles();
app.UseAntiforgery();

// 即時畫面：單張 JPEG（頁面輪詢）與 MJPEG 串流
app.MapGet("/camera/frame.jpg", (CameraService cam) =>
    cam.LatestJpeg is { } jpg
        ? Results.File(jpg, "image/jpeg")
        : Results.NotFound("尚無畫面"));

app.MapGet("/camera/box.json", (CameraService cam) =>
    cam.LastBox is { } b
        ? Results.Json(new { x = b.X, y = b.Y, w = b.W, h = b.H, plate = b.Plate,
            confidence = b.Confidence, frameW = cam.FrameWidth, frameH = cam.FrameHeight })
        : Results.Json(new { plate = (string?)null }));

app.MapGet("/camera/stream", async (HttpContext ctx, CameraService cam) =>
{
    ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
    while (!ctx.RequestAborted.IsCancellationRequested)
    {
        if (cam.LatestJpeg is { } jpg)
        {
            await ctx.Response.WriteAsync("--frame\r\nContent-Type: image/jpeg\r\n\r\n");
            await ctx.Response.Body.WriteAsync(jpg);
            await ctx.Response.WriteAsync("\r\n");
            await ctx.Response.Body.FlushAsync();
        }
        await Task.Delay(200);
    }
});

// 進出場截圖
app.MapGet("/snapshots/{file}", (string file, IConfiguration config) =>
{
    var folder = config["Parking:SnapshotFolder"] ?? "snapshots";
    var path = Path.Combine(folder, Path.GetFileName(file));
    return File.Exists(path) ? Results.File(Path.GetFullPath(path), "image/jpeg") : Results.NotFound();
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
