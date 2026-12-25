using FileProcessing.Api.Models;
using FileProcessing.Api.Services;
using FileProcessing.Shared.Data;
using FileProcessing.Shared.Messages;
using FileProcessing.Shared.Models;
using FileProcessing.Shared.Storage;
using Microsoft.EntityFrameworkCore;

// Để terminal Windows hiện đúng tiếng Việt
Console.OutputEncoding = System.Text.Encoding.UTF8;

var builder = WebApplication.CreateBuilder(args);

// Đăng ký DbContext với SQLite
var storage = new StoragePaths(builder.Configuration["Storage:Root"]);
builder.Services.AddSingleton(storage);
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite(storage.ConnectionString));

builder.Services.AddSingleton<RabbitMqPublisher>();

// Trả enum dạng chữ ("Pending") thay vì số (0)
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

builder.Services.AddOpenApi();

var app = builder.Build();

// Tự động tạo DB khi khởi động
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Tắt redirect HTTPS khi chạy local/Docker
// app.UseHttpsRedirection();

// =====================
// POST /files — Upload file
// =====================
app.MapPost("/files", async (IFormFile? file, AppDbContext db) =>
{
    if (file == null || file.Length == 0)
        return Results.BadRequest(new { error = "Không có file hoặc file rỗng. Gửi file qua form-data với key 'file'." });

    if (file.Length > FileRules.MaxFileSize)
        return Results.Json(new { error = $"File quá lớn ({file.Length / 1024 / 1024.0:0.0} MB). Tối đa {FileRules.MaxFileSize / 1024 / 1024} MB." },
            statusCode: StatusCodes.Status413PayloadTooLarge);

    var originalName = Path.GetFileName(file.FileName);
    var extension = Path.GetExtension(originalName).ToLowerInvariant();
    if (!FileRules.AllowedExtensions.Contains(extension))
        return Results.BadRequest(new
        {
            error = $"Loại file '{extension}' không được hỗ trợ.",
            allowed = FileRules.AllowedExtensions.Order()
        });

    // Tạo tên file duy nhất
    var storedFileName = $"{Guid.NewGuid()}{extension}";
    var filePath = storage.Upload(storedFileName);

    // Lưu file lên disk
    using (var stream = File.Create(filePath))
        await file.CopyToAsync(stream);

    // Lưu thông tin vào DB
    var record = new FileRecord
    {
        OriginalFileName = originalName,
        StoredFileName   = storedFileName,
        FilePath         = $"uploads/{storedFileName}",
        ContentType      = file.ContentType,
        FileSize         = file.Length,
        UploadedAt       = DateTime.UtcNow
    };
    db.FileRecords.Add(record);
    await db.SaveChangesAsync();

    return Results.Created($"/files/{record.Id}", new
    {
        record.Id,
        record.OriginalFileName,
        record.FileSize,
        record.UploadedAt
    });
})
.WithName("UploadFile")
.DisableAntiforgery(); // cần thiết cho multipart/form-data với Minimal API

// =====================
// GET /jobs — Danh sách jobs (skeleton tuần 1)
// =====================
app.MapGet("/jobs", async (AppDbContext db) =>
{
    var jobs = await db.ProcessingJobs
        .Include(j => j.FileRecord)
        .Select(j => new
        {
            j.Id,
            j.Status,
            j.ProcessingType,
            j.CreatedAt,
            j.ProcessedAt,
            FileName = j.FileRecord.OriginalFileName
        })
        .ToListAsync();

    return Results.Ok(jobs);
})
.WithName("GetJobs");

// =====================
// POST /jobs — Tạo job xử lý và đẩy vào RabbitMQ
// =====================
app.MapPost("/jobs", async (CreateJobRequest req, AppDbContext db, RabbitMqPublisher publisher) =>
{
    if (!Enum.TryParse<ProcessingType>(req.ProcessingType, ignoreCase: true, out var type))
        return Results.BadRequest(new { error = "ProcessingType phải là 'Thumbnail' hoặc 'Compress'." });

    var file = await db.FileRecords.FindAsync(req.FileId);
    if (file == null)
        return Results.NotFound(new { error = $"Không tìm thấy file id = {req.FileId}." });

    if (type == ProcessingType.Thumbnail && !FileRules.ImageExtensions.Contains(Path.GetExtension(file.StoredFileName).ToLowerInvariant()))
        return Results.BadRequest(new { error = "Thumbnail chỉ áp dụng cho file ảnh (.jpg, .jpeg, .png, .gif, .bmp, .webp)." });

    var job = new ProcessingJob
    {
        FileRecordId   = file.Id,
        ProcessingType = type,
        Status         = JobStatus.Pending,
        CreatedAt      = DateTime.UtcNow
    };
    db.ProcessingJobs.Add(job);
    await db.SaveChangesAsync();

    try
    {
        await publisher.PublishAsync(new JobMessage
        {
            JobId          = job.Id,
            FileRecordId   = file.Id,
            FilePath       = file.FilePath,
            ProcessingType = type.ToString()
        });
    }
    catch (Exception ex)
    {
        job.Status       = JobStatus.Failed;
        job.ErrorMessage = $"Không gửi được message tới RabbitMQ: {ex.Message}";
        await db.SaveChangesAsync();
        return Results.Problem(job.ErrorMessage, statusCode: 503);
    }

    return Results.Accepted($"/jobs/{job.Id}", new
    {
        job.Id,
        job.FileRecordId,
        ProcessingType = job.ProcessingType.ToString(),
        Status         = job.Status.ToString(),
        job.CreatedAt
    });
})
.WithName("CreateJob");

// =====================
// GET /jobs/{id} — Xem trạng thái 1 job
// =====================
app.MapGet("/jobs/{id:int}", async (int id, AppDbContext db) =>
{
    var job = await db.ProcessingJobs
        .Include(j => j.FileRecord)
        .FirstOrDefaultAsync(j => j.Id == id);

    if (job == null)
        return Results.NotFound(new { error = $"Không tìm thấy job id = {id}." });

    return Results.Ok(new
    {
        job.Id,
        job.FileRecordId,
        FileName       = job.FileRecord.OriginalFileName,
        ProcessingType = job.ProcessingType.ToString(),
        Status         = job.Status.ToString(),
        job.ResultPath,
        ResultUrl      = job.Status == JobStatus.Completed
            ? $"/files/{job.FileRecordId}/result?type={job.ProcessingType}"
            : null,
        job.ErrorMessage,
        job.CreatedAt,
        job.ProcessedAt
    });
})
.WithName("GetJobById");

// =====================
// GET /files/{id}/result — Tải file kết quả đã xử lý
// ?type=Thumbnail|Compress để chọn loại khi 1 file có nhiều job
// =====================
app.MapGet("/files/{id:int}/result", async (int id, string? type, AppDbContext db) =>
{
    var file = await db.FileRecords.FindAsync(id);
    if (file == null)
        return Results.NotFound(new { error = $"Không tìm thấy file id = {id}." });

    var jobs = db.ProcessingJobs.Where(j => j.FileRecordId == id);
    if (type != null)
    {
        if (!Enum.TryParse<ProcessingType>(type, ignoreCase: true, out var processingType))
            return Results.BadRequest(new { error = "type phải là 'Thumbnail' hoặc 'Compress'." });
        jobs = jobs.Where(j => j.ProcessingType == processingType);
    }

    var completed = await jobs
        .Where(j => j.Status == JobStatus.Completed)
        .OrderByDescending(j => j.Id)
        .FirstOrDefaultAsync();

    if (completed == null)
    {
        var latest = await jobs.OrderByDescending(j => j.Id).FirstOrDefaultAsync();
        if (latest == null)
            return Results.NotFound(new
            {
                error = type == null
                    ? "File này chưa có job xử lý nào. Hãy tạo job bằng POST /jobs."
                    : $"File này chưa có job {type} nào. Hãy tạo job bằng POST /jobs."
            });

        return Results.Json(new
        {
            error = $"Kết quả chưa sẵn sàng: job {latest.Id} đang ở trạng thái {latest.Status}.",
            jobId  = latest.Id,
            status = latest.Status.ToString(),
            latest.ErrorMessage
        }, statusCode: StatusCodes.Status409Conflict);
    }

    var resultPath = storage.Result(completed.ResultPath ?? "");
    if (!File.Exists(resultPath))
        return Results.NotFound(new { error = "File kết quả không còn trên server." });

    var (contentType, downloadName) = completed.ProcessingType switch
    {
        ProcessingType.Thumbnail => ("image/jpeg", $"{Path.GetFileNameWithoutExtension(file.OriginalFileName)}_thumb.jpg"),
        _                        => ("application/gzip", $"{file.OriginalFileName}.gz")
    };

    return Results.File(resultPath, contentType, downloadName);
})
.WithName("GetFileResult");

// =====================
// GET /health — Kiểm tra API, database và RabbitMQ
// =====================
app.MapGet("/health", async (AppDbContext db, RabbitMqPublisher publisher) =>
{
    var database = await db.Database.CanConnectAsync();
    var rabbitMq = await publisher.CanConnectAsync();
    var healthy = database && rabbitMq;

    return Results.Json(new
    {
        status   = healthy ? "Healthy" : "Unhealthy",
        database = database ? "OK" : "Error",
        rabbitMq = rabbitMq ? "OK" : "Error"
    }, statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
})
.WithName("Health");

app.Run();

static class FileRules
{
    public const long MaxFileSize = 10 * 1024 * 1024; // 10 MB

    public static readonly HashSet<string> ImageExtensions =
        [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp"];

    public static readonly HashSet<string> AllowedExtensions =
        [.. ImageExtensions, ".txt", ".csv", ".json", ".xml", ".pdf", ".doc", ".docx", ".xls", ".xlsx"];
}
