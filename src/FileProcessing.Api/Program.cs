using FileProcessing.Api.Models;
using FileProcessing.Api.Services;
using FileProcessing.Shared.Data;
using FileProcessing.Shared.Messages;
using FileProcessing.Shared.Models;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Đăng ký DbContext với SQLite
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=/app/data/fileprocessing.db"));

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
app.MapPost("/files", async (IFormFile file, AppDbContext db) =>
{
    if (file == null || file.Length == 0)
        return Results.BadRequest(new { error = "Không có file hoặc file rỗng." });

    // Tạo thư mục lưu file
    var uploadDir = Path.Combine(Directory.GetCurrentDirectory(), "uploads");
    Directory.CreateDirectory(uploadDir);

    // Tạo tên file duy nhất
    var storedFileName = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
    var filePath = Path.Combine(uploadDir, storedFileName);

    // Lưu file lên disk
    using (var stream = File.Create(filePath))
        await file.CopyToAsync(stream);

    // Lưu thông tin vào DB
    var record = new FileRecord
    {
        OriginalFileName = file.FileName,
        StoredFileName   = storedFileName,
        FilePath         = filePath,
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
        job.ErrorMessage,
        job.CreatedAt,
        job.ProcessedAt
    });
})
.WithName("GetJobById");

app.Run();
