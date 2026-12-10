using FileProcessing.Shared.Data;
using FileProcessing.Worker;
using FileProcessing.Worker.Services;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=/app/data/fileprocessing.db"));

builder.Services.AddSingleton<FileProcessor>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
