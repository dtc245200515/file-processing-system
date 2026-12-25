using System.Text;
using FileProcessing.Shared.Data;
using FileProcessing.Shared.Storage;
using FileProcessing.Worker;
using FileProcessing.Worker.Services;
using Microsoft.EntityFrameworkCore;

// Để terminal Windows hiện đúng tiếng Việt
Console.OutputEncoding = Encoding.UTF8;

var builder = Host.CreateApplicationBuilder(args);

var storage = new StoragePaths(builder.Configuration["Storage:Root"]);
builder.Services.AddSingleton(storage);
builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite(storage.ConnectionString));

builder.Services.AddSingleton<FileProcessor>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
