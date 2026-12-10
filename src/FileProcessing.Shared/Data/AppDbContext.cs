using FileProcessing.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace FileProcessing.Shared.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<FileRecord> FileRecords => Set<FileRecord>();
    public DbSet<ProcessingJob> ProcessingJobs => Set<ProcessingJob>();
}
