using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileProviders;
using SkiaSharp;
using StorageDb;
using StorageDb.Data;
using StorageDb.Printing;

var builder = WebApplication.CreateBuilder(args);

// Data lives next to the exe unless --DataDir=... is given
var dataDir = builder.Configuration["DataDir"] ?? AppContext.BaseDirectory;
Directory.CreateDirectory(dataDir);
int httpPort = builder.Configuration.GetValue("HttpPort", 8180);
int httpsPort = builder.Configuration.GetValue("HttpsPort", 8443);

// Desktop shortcut: --open shows the app window; if the server already runs, only the window opens.
bool openWindow = args.Contains("--open");
var localUrl = $"http://localhost:{httpPort}/";
if (openWindow && await IsRunning(localUrl))
{
    OpenAppWindow(localUrl);
    return;
}

var ca = SelfSignedCert.LoadOrCreateCa(Path.Combine(dataDir, "ca.pfx"));
var cert = SelfSignedCert.LoadOrCreateServer(Path.Combine(dataDir, "https.pfx"), ca);
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(httpPort);
    k.ListenAnyIP(httpsPort, l => l.UseHttps(cert));
    k.Limits.MaxRequestBodySize = 20 * 1024 * 1024;
});

var db = new Db(Path.Combine(dataDir, "storage.db"));
db.Migrate();
builder.Services.AddSingleton(db);
// MCP for AI agents (Claude Code) at /mcp, see McpTools.cs
builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<McpTools>();

var app = builder.Build();

// diagnostics: page loads from other devices and script errors they report show in the server window
app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ctx.Request.Path == "/" && ip is not null && !System.Net.IPAddress.IsLoopback(ip))
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} page load from {ip} ({ctx.Request.Scheme}) {ctx.Request.Headers.UserAgent}");
    await next();
});
// the MCP endpoint can change the inventory: only from this PC, not from the LAN
app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ctx.Request.Path.StartsWithSegments("/mcp") && (ip is null || !System.Net.IPAddress.IsLoopback(ip)))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.MapMcp("/mcp");

app.MapPost("/api/client-log", async (HttpContext ctx) =>
{
    var buf = new char[4000];
    using var reader = new StreamReader(ctx.Request.Body);
    var n = await reader.ReadBlockAsync(buf, 0, buf.Length);
    Console.WriteLine($"{DateTime.Now:HH:mm:ss} CLIENT ERROR from {ctx.Connection.RemoteIpAddress}: {new string(buf, 0, n)}");
    return Results.NoContent();
});

var web = new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "wwwroot");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = web });
app.UseStaticFiles(new StaticFileOptions { FileProvider = web });

// ---- settings ----
Settings LoadSettings()
{
    var s = db.GetSettings();
    static bool Num(string? text, out double v) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
    double D(string key, double fallback) => Num(s.GetValueOrDefault(key), out var v) ? v : fallback;
    double Pos(string key, double fallback) => Num(s.GetValueOrDefault(key), out var v) && v > 0 ? v : fallback;
    double NonNeg(string key, double fallback) => Num(s.GetValueOrDefault(key), out var v) && v >= 0 ? v : fallback;
    // > 40 means someone typed the dpi (203/300) into the dots-per-mm setting
    double Dpm(string key, double fallback) => Num(s.GetValueOrDefault(key), out var v) && v > 0 ? (v > 40 ? v / 25.4 : v) : fallback;
    return new Settings(
        s.GetValueOrDefault("printer", "Sewoo"),
        Num(s.GetValueOrDefault("cutterOffsetMm"), out var mm) ? mm : null,
        s.GetValueOrDefault("idPrefix", "SDB-"),
        int.TryParse(s.GetValueOrDefault("idDigits"), out var d) ? d : 6,
        Pos("labelWidthMm", 45),
        Pos("labelHeightMm", 45),
        NonNeg("labelSideMm", 1.5),
        NonNeg("labelGapMm", 2),
        Dpm("dotsPerMm", 8),
        D("labelLeftMm", 13.5),   // 45 mm label centred in the 72 mm printable area
        D("labelTopMm", 0),   // may be negative: the label's top edge is already past the head
        s.GetValueOrDefault("cutMode", "each"),
        s.GetValueOrDefault("stickerMode", "classic"));
}

// "classic" = the original stickers on a continuous roll; "label" = die-cut / tear labels (LabelSpec, experimental)
bool Classic(Settings s) => s.StickerMode != "label";

LabelSpec Spec(Settings s) =>
    LabelSpec.FromMm(s.LabelWidthMm, s.LabelHeightMm, s.LabelSideMm, s.LabelGapMm, s.DotsPerMm, s.LabelLeftMm);

// negative labelTopMm means the label's top edge is already past the head: crop that part of the content
int TopCropDots(Settings s) => Math.Max(0, -(int)Math.Round(s.LabelTopMm * s.DotsPerMm));

CutMode Mode(Settings s) => s.CutMode switch
{
    "end" => CutMode.EndOfJob,
    "none" => CutMode.None,
    _ => CutMode.EachLabel,
};

string Code(long id, Settings s) => s.IdPrefix + id.ToString(new string('0', Math.Max(1, s.IdDigits)));

object ItemDto(Item i, Settings s) => new
{
    i.Id, Code = Code(i.Id, s), i.ParentId, i.Name, i.Description,
    i.CreatedAt, i.UpdatedAt, i.PrintedAt, i.ChildCount, i.PhotoId, i.Quantity, i.MaxQuantity, i.Materials, i.Codes, i.Tags, i.TypeId, i.TypeCount, i.Occupancy, i.Size, i.SizeManual, i.MissingAt, i.SeenIn, i.SeenInName, i.RelSize, i.RelLearned, i.Capacity, i.Observations, i.UnitPrice,
};

app.MapGet("/api/settings", () => LoadSettings());
app.MapPut("/api/settings", (Settings s) =>
{
    static string N(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static double Positive(double v, double fallback) => v > 0 ? v : fallback;
    static double NonNegative(double v, double fallback) => v >= 0 ? v : fallback;
    static double DpmValue(double v, double fallback) => v <= 0 ? fallback : v > 40 ? v / 25.4 : v;
    db.SetSetting("printer", (s.Printer ?? "Sewoo").Trim());
    db.SetSetting("cutterOffsetMm", s.CutterOffsetMm?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "");
    db.SetSetting("idPrefix", s.IdPrefix ?? "SDB-");
    db.SetSetting("idDigits", (s.IdDigits > 0 ? s.IdDigits : 6).ToString());
    db.SetSetting("labelWidthMm", N(Positive(s.LabelWidthMm, 45)));
    db.SetSetting("labelHeightMm", N(Positive(s.LabelHeightMm, 45)));
    db.SetSetting("labelSideMm", N(NonNegative(s.LabelSideMm, 1.5)));
    db.SetSetting("labelGapMm", N(NonNegative(s.LabelGapMm, 2)));
    db.SetSetting("dotsPerMm", N(DpmValue(s.DotsPerMm, 8)));
    db.SetSetting("labelLeftMm", N(s.LabelLeftMm));
    db.SetSetting("labelTopMm", N(s.LabelTopMm));
    db.SetSetting("cutMode", string.IsNullOrWhiteSpace(s.CutMode) ? "each" : s.CutMode);
    db.SetSetting("stickerMode", s.StickerMode == "label" ? "label" : "classic");
    return LoadSettings();
});
app.MapGet("/api/server", () => new
{
    Addresses = SelfSignedCert.LanAddresses().Select(a => $"https://{a}:{httpsPort}/"),
    HttpAddresses = SelfSignedCert.LanAddresses().Select(a => $"http://{a}:{httpPort}/"),
});

// CA certificate to install on phones (makes HTTPS trusted -> camera + add to home screen work)
app.MapGet("/ca.crt", () => Results.File(ca.Export(X509ContentType.Cert), "application/x-x509-ca-cert", "storage-db-ca.crt"));

// QR code of a URL, for opening the app on the phone from the PC screen
app.MapGet("/api/qr.png", (string text) =>
{
    var m = new ZXing.QrCode.QRCodeWriter().encode(text, ZXing.BarcodeFormat.QR_CODE, 0, 0,
        new Dictionary<ZXing.EncodeHintType, object> { [ZXing.EncodeHintType.MARGIN] = 2 });
    const int px = 6;
    using var bmp = new SKBitmap(m.Width * px, m.Height * px);
    using (var canvas = new SKCanvas(bmp))
    {
        canvas.Clear(SKColors.White);
        using var black = new SKPaint { Color = SKColors.Black };
        for (int y = 0; y < m.Height; y++)
            for (int x = 0; x < m.Width; x++)
                if (m[x, y]) canvas.DrawRect(x * px, y * px, px, px, black);
    }
    return Results.File(bmp.Encode(SKEncodedImageFormat.Png, 100).ToArray(), "image/png");
});

// ---- items ----
app.MapGet("/api/items", (long? parent, string? q, string? material, string? tag, long? type) =>
{
    var s = LoadSettings();
    var items = type is long t ? db.ByType(t)
        : !string.IsNullOrWhiteSpace(material) ? db.ByLabel(LabelKind.Material, material.Trim())
        : !string.IsNullOrWhiteSpace(tag) ? db.ByLabel(LabelKind.Tag, tag.Trim())
        : !string.IsNullOrWhiteSpace(q) ? db.Search(q.Trim())
        : db.Children(parent);
    return items.Select(i => ItemDto(i, s));
});

app.MapGet("/api/items/similar", (string name, long? exclude) =>
{
    var s = LoadSettings();
    return db.Similar(name, exclude).Select(i => new { Item = ItemDto(i, s), Path = db.Path(i.Id) });
});

app.MapGet("/api/materials", () => db.Labels(LabelKind.Material));
app.MapGet("/api/tags", () => db.Labels(LabelKind.Tag));

// EAN -> name / picture suggestions (DuckDuckGo HTML search + preview images of result pages)
app.MapGet("/api/ean/lookup", async (string code, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(code)) return Results.BadRequest("No code.");
    try { return Results.Ok(await EanLookup.Find(code.Trim(), ct)); }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return Results.Problem($"Search failed: {e.Message}", statusCode: 502);
    }
});
app.MapGet("/api/ean/image", async (string url, CancellationToken ct) =>
{
    try
    {
        return await EanLookup.FetchImage(url, ct) is { } jpg ? Results.File(jpg, "image/jpeg") : Results.NotFound("Not an image.");
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return Results.Problem($"Download failed: {e.Message}", statusCode: 502);
    }
});

// suggestions for the "Inside" picker when creating / editing an item
app.MapGet("/api/parents/suggest", () =>
{
    var s = LoadSettings();
    return new
    {
        Recent = db.RecentParents(6).Select(i => ItemDto(i, s)),
        Frequent = db.FrequentParents(6).Select(i => ItemDto(i, s)),
    };
});

app.MapGet("/api/items/unprinted", () =>
{
    var s = LoadSettings();
    return db.Unprinted().Select(i => ItemDto(i, s));
});

// missing items: mark (inventura, item page) or clear when found again
app.MapPost("/api/items/missing", (MissingInput input) =>
{
    db.SetMissing(input.Ids ?? [], input.Missing, input.SeenIn);
    return Results.NoContent();
});
app.MapGet("/api/items/missing", () =>
{
    var s = LoadSettings();
    return db.Missing().Select(i => ItemDto(i, s));
});

app.MapGet("/api/items/{id:long}", (long id) =>
{
    var item = db.Get(id);
    if (item is null) return Results.NotFound();
    var s = LoadSettings();
    return Results.Ok(new
    {
        Item = ItemDto(item, s),
        Path = db.Path(id),
        Children = db.Children(id).Select(c => ItemDto(c, s)),
        Photos = db.PhotoIds(id),
    });
});

app.MapPost("/api/items", (ItemInput input) =>
{
    if (string.IsNullOrWhiteSpace(input.Name)) return Results.BadRequest("Name is required.");
    if (input.Quantity < 0 || input.MaxQuantity < 0) return Results.BadRequest("Amount cannot be negative.");
    if (input.UnitPrice < 0) return Results.BadRequest("Price cannot be negative.");
    if (input.Occupancy < 0 || input.Size < 0) return Results.BadRequest("Occupancy and size cannot be negative.");
    if (input.RelSize <= 0) return Results.BadRequest("Relative size must be more than 0.");
    if (input.ParentId is long p && db.Get(p) is null) return Results.BadRequest("Parent not found.");
    var id = db.Create(input.Name.Trim(), input.Description?.Trim() ?? "", input.ParentId, input.Quantity, input.MaxQuantity, input.Occupancy, input.Size, input.RelSize, input.Materials ?? [], input.Codes ?? [], input.Tags ?? [], input.UnitPrice);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

app.MapPut("/api/items/{id:long}", (long id, ItemInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    if (string.IsNullOrWhiteSpace(input.Name)) return Results.BadRequest("Name is required.");
    if (input.Quantity < 0 || input.MaxQuantity < 0) return Results.BadRequest("Amount cannot be negative.");
    if (input.UnitPrice < 0) return Results.BadRequest("Price cannot be negative.");
    if (input.Occupancy < 0 || input.Size < 0) return Results.BadRequest("Occupancy and size cannot be negative.");
    if (input.RelSize <= 0) return Results.BadRequest("Relative size must be more than 0.");
    if (CheckParent(id, input.ParentId) is { } err) return Results.BadRequest(err);
    db.Update(id, input.Name.Trim(), input.Description?.Trim() ?? "", input.ParentId, input.Quantity, input.MaxQuantity, input.Occupancy, input.Size, input.RelSize, input.Materials ?? [], input.Codes ?? [], input.Tags ?? [], input.UnitPrice);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

// how full a box is (%, over 100 = overfilled); re-estimates the sizes of the items inside
app.MapPut("/api/items/{id:long}/occupancy", (long id, OccupancyInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    if (input.Occupancy < 0) return Results.BadRequest("Occupancy cannot be negative.");
    db.SetOccupancy(id, input.Occupancy is double o ? Math.Round(o, 2) : null);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

// rename one item or all items of its type (duplicates); the client reprints the stickers
app.MapPost("/api/items/{id:long}/rename", (long id, RenameInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    if (string.IsNullOrWhiteSpace(input.Name)) return Results.BadRequest("Name is required.");
    var s = LoadSettings();
    var ids = db.Rename(id, input.Name.Trim(), input.All);
    return Results.Ok(ids.Select(db.Get).OfType<Item>().Select(i => ItemDto(i, s)));
});
app.MapPost("/api/items/{id:long}/unlink", (long id) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    db.Unlink(id);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

// "vysypat": move all contents of one item into another
app.MapPost("/api/items/{id:long}/empty-into", (long id, EmptyInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    if (db.Get(input.TargetId) is not { } target) return Results.BadRequest("Target not found.");
    if (db.IsSelfOrDescendant(id, input.TargetId))
        return Results.BadRequest("Cannot empty an item into itself or into something inside it.");
    return Results.Ok(new { Moved = db.EmptyInto(id, input.TargetId), Target = ItemDto(target, LoadSettings()) });
});

app.MapPost("/api/items/{id:long}/duplicate", (long id) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    return Results.Ok(ItemDto(db.Get(db.Duplicate(id))!, LoadSettings()));
});

// +/- buttons: relative change, so two phones adjusting at once don't overwrite each other
app.MapPost("/api/items/{id:long}/quantity", (long id, QuantityInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    db.AdjustQuantity(id, input.Delta);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

app.MapPut("/api/items/{id:long}/parent", (long id, ParentInput input) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    if (CheckParent(id, input.ParentId) is { } err) return Results.BadRequest(err);
    db.SetParent(id, input.ParentId);
    return Results.Ok(ItemDto(db.Get(id)!, LoadSettings()));
});

app.MapDelete("/api/items/{id:long}", (long id) =>
{
    var item = db.Get(id);
    if (item is null) return Results.NotFound();
    if (item.ChildCount > 0) return Results.BadRequest("Item still contains other items. Move or delete them first.");
    db.Delete(id);
    return Results.NoContent();
});

string? CheckParent(long id, long? parentId)
{
    if (parentId is not long p) return null;
    if (db.Get(p) is null) return "Parent not found.";
    if (db.IsSelfOrDescendant(id, p)) return "An item cannot be placed inside itself.";
    return null;
}

// Resolve a scanned code (or typed number) to an item
// Resolve a scanned code: alternate code (EAN, UPC, …) first, then our own sticker ID
app.MapGet("/api/lookup", (string code) =>
{
    var s = LoadSettings();
    code = code.Trim();

    // UPC-A (12 digits) and the same code read as EAN-13 (leading 0) are one product
    var variants = new List<string> { code };
    if (Regex.IsMatch(code, @"^\d{12}$")) variants.Add("0" + code);
    if (Regex.IsMatch(code, @"^0\d{12}$")) variants.Add(code[1..]);
    var byCode = db.ByCode(variants);
    if (byCode.Count == 1) return Results.Ok(ItemDto(byCode[0], s));
    if (byCode.Count > 1)
        return Results.Json(new { Code = code, Matches = byCode.Select(i => ItemDto(i, s)) }, statusCode: 409);

    // own sticker "SDB-000123", or a typed ID number
    long? id = null;
    if (s.IdPrefix.Length > 0 && code.StartsWith(s.IdPrefix, StringComparison.OrdinalIgnoreCase)
        && long.TryParse(code[s.IdPrefix.Length..], out var p)) id = p;
    else if (Regex.IsMatch(code, @"^\d{1,9}$")) id = long.Parse(code);
    if (id is long i && db.Get(i) is { } item) return Results.Ok(ItemDto(item, s));

    return Results.NotFound(new { Code = code, Message = $"No item for code '{code}'." });
});

// ---- remote scanning: scans are broadcast to other open browsers ----
var scanHub = new ScanHub();
app.MapGet("/api/events", (HttpContext ctx) => scanHub.Stream(ctx, app.Lifetime.ApplicationStopping));
app.MapPost("/api/scan-event", (ScanEvent e) =>
{
    // ItemId: what followers should open (null for a code not tied to one item); Code: the raw scanned text
    Item? item = null;
    if (e.ItemId is long id && (item = db.Get(id)) is null) return Results.NotFound();
    if (item is null && string.IsNullOrWhiteSpace(e.Code)) return Results.BadRequest();
    // a plain scan is "claimed" when another browser waits for it (PC form, move / into / empty mode)
    var claimed = !e.FromMode && scanHub.IsClaimedByOther(e.Client);
    scanHub.Publish(new { Type = "scan", e.ItemId, e.ScannedId, e.Code, item?.Name, e.Client, e.FromMode });
    return Results.Ok(new { Claimed = claimed, scanHub.Listeners });
});
app.MapPost("/api/scan-claim", (ScanClaim c) =>
{
    if (string.IsNullOrEmpty(c.Client)) return Results.BadRequest();
    scanHub.Claim(c.Client, c.Active);
    return Results.NoContent();
});

// ---- photos ----
app.MapPost("/api/items/{id:long}/photos", async (long id, HttpRequest req) =>
{
    if (db.Get(id) is null) return Results.NotFound();
    var mime = req.ContentType ?? "image/jpeg";
    if (!mime.StartsWith("image/")) return Results.BadRequest("Not an image.");
    using var ms = new MemoryStream();
    await req.Body.CopyToAsync(ms);
    return Results.Ok(new { Id = db.AddPhoto(id, mime, ms.ToArray()) });
});

app.MapGet("/api/photos/{id:long}", (long id) =>
    db.GetPhoto(id) is { } p
        ? Results.File(p.Data, p.Mime, enableRangeProcessing: false)
        : Results.NotFound());

app.MapDelete("/api/photos/{id:long}", (long id) =>
{
    db.DeletePhoto(id);
    return Results.NoContent();
});

// ---- printing ----
var printLock = new Lock();

app.MapGet("/api/items/{id:long}/sticker.png", (long id, HttpContext ctx) =>
{
    var item = db.Get(id);
    if (item is null) return Results.NotFound();
    var s = LoadSettings();
    using var bmp = Classic(s) ? ClassicSticker.Render(Code(id, s), item.Name)
        : Sticker.Render(Code(id, s), item.Name, Spec(s), topCropDots: TopCropDots(s));
    ctx.Response.Headers.CacheControl = "no-store";   // preview must follow the label settings
    return Results.File(bmp.Encode(SKEncodedImageFormat.Png, 100).ToArray(), "image/png");
});

app.MapPost("/api/print", (PrintInput input) =>
{
    var s = LoadSettings();
    var items = input.Ids.Distinct().Select(db.Get).OfType<Item>().ToList();
    if (items.Count == 0) return Results.BadRequest("Nothing to print.");
    var spec = Spec(s);
    var bitmaps = items.Select(i => Classic(s) ? ClassicSticker.Render(Code(i.Id, s), i.Name)
        : Sticker.Render(Code(i.Id, s), i.Name, spec, topCropDots: TopCropDots(s))).ToList();
    try
    {
        var job = Classic(s) ? ClassicSticker.BuildJob(bitmaps, s.CutterOffsetMm, Mode(s))
            : Sticker.BuildJob(bitmaps, spec, Mode(s), s.CutterOffsetMm, s.DotsPerMm, s.LabelTopMm);
        lock (printLock) RawPrinter.Send(s.Printer, job, "stickers");
    }
    catch (Exception e)
    {
        return Results.Problem($"Printing failed: {e.Message}");
    }
    finally
    {
        bitmaps.ForEach(b => b.Dispose());
    }
    db.MarkPrinted(items.Select(i => i.Id));
    return Results.Ok(new { Printed = items.Count });
});

// Prints one sample sticker without marking anything as printed (settings check).
app.MapPost("/api/print/test", () =>
{
    var s = LoadSettings();
    var spec = Spec(s);
    using var bmp = Classic(s) ? ClassicSticker.Render(Code(1, s), "Test sticker")
        : Sticker.Render(Code(1, s), "Test sticker", spec, topCropDots: TopCropDots(s));
    try
    {
        var job = Classic(s) ? ClassicSticker.BuildJob([bmp], s.CutterOffsetMm, Mode(s))
            : Sticker.BuildJob(new List<SKBitmap> { bmp }, spec, Mode(s), s.CutterOffsetMm, s.DotsPerMm, s.LabelTopMm);
        lock (printLock) RawPrinter.Send(s.Printer, job, "test");
        return Results.Ok();
    }
    catch (Exception e)
    {
        return Results.Problem($"Printing failed: {e.Message}");
    }
});

app.MapPost("/api/print/calibrate", () =>
{
    var s = LoadSettings();
    try
    {
        lock (printLock) RawPrinter.Send(s.Printer, Classic(s) ? ClassicSticker.CalibrationJob() : Sticker.CalibrationJob(Spec(s), s.DotsPerMm), "calibrate");
        return Results.Ok();
    }
    catch (Exception e)
    {
        return Results.Problem($"Printing failed: {e.Message}");
    }
});

app.MapPost("/api/print/feed", (FeedInput input) =>
{
    var s = LoadSettings();
    try
    {
        lock (printLock) RawPrinter.Send(s.Printer, Sticker.FeedJob(Math.Clamp(input.Mm, 0, 200), s.DotsPerMm), "feed");
        return Results.Ok();
    }
    catch (Exception e)
    {
        return Results.Problem($"Feed failed: {e.Message}");
    }
});

app.MapPost("/api/print/cut", () =>
{
    try
    {
        lock (printLock) RawPrinter.Send(LoadSettings().Printer, Sticker.CutJob(), "cut");
        return Results.Ok();
    }
    catch (Exception e)
    {
        return Results.Problem($"Cut failed: {e.Message}");
    }
});

// Probe: the TL32x command list has no reverse-feed command, so this only moves if the firmware supports ESC K.
app.MapPost("/api/print/reverse", (FeedInput input) =>
{
    var s = LoadSettings();
    try
    {
        lock (printLock) RawPrinter.Send(s.Printer, Sticker.ReverseFeedJob(Math.Clamp(input.Mm, 0, 30), s.DotsPerMm), "reverse");
        return Results.Ok();
    }
    catch (Exception e)
    {
        return Results.Problem($"Reverse feed failed: {e.Message}");
    }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    Console.WriteLine($"storage-db running. Data: {dataDir}");
    Console.WriteLine($"  This PC:  http://localhost:{httpPort}/");
    foreach (var a in SelfSignedCert.LanAddresses())
        Console.WriteLine($"  Phone:    https://{a}:{httpsPort}/");
    Console.WriteLine();
    Console.WriteLine("Keep this window open while using the app. Close it to stop the server.");
    if (openWindow) OpenAppWindow(localUrl);
});

app.Run();

static async Task<bool> IsRunning(string url)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        return (await http.GetAsync(url + "api/settings")).IsSuccessStatusCode;
    }
    catch { return false; }
}

// Edge app mode looks like a normal program window; falls back to the default browser.
static void OpenAppWindow(string url)
{
    var edge = new[] { "ProgramFiles(x86)", "ProgramFiles" }
        .Select(v => Path.Combine(Environment.GetEnvironmentVariable(v) ?? "", @"Microsoft\Edge\Application\msedge.exe"))
        .FirstOrDefault(File.Exists);
    try
    {
        if (edge is not null) System.Diagnostics.Process.Start(edge, $"--app={url}");
        else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch (Exception e) { Console.WriteLine($"Could not open the browser: {e.Message}"); }
}

record Settings(string Printer, double? CutterOffsetMm, string IdPrefix, int IdDigits,
    double LabelWidthMm, double LabelHeightMm, double LabelSideMm, double LabelGapMm,
    double DotsPerMm, double LabelLeftMm, double LabelTopMm, string CutMode, string? StickerMode = "classic");
record FeedInput(double Mm);
record ItemInput(string Name, string? Description, long? ParentId, double? Quantity, double? MaxQuantity, string[]? Materials, string[]? Codes, string[]? Tags,
    double? Occupancy = null, double? Size = null, double? RelSize = null, double? UnitPrice = null);
record OccupancyInput(double? Occupancy);
record MissingInput(long[]? Ids, bool Missing, long? SeenIn = null);
record QuantityInput(double Delta);
record ParentInput(long? ParentId);
record PrintInput(long[] Ids);
record ScanEvent(long? ItemId, long? ScannedId, string? Code, string? Client, bool FromMode);
record ScanClaim(string Client, bool Active);
record EmptyInput(long TargetId);
record RenameInput(string Name, bool All);
