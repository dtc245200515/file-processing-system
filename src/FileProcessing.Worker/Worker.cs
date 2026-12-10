using System.Text.Json;
using FileProcessing.Shared.Data;
using FileProcessing.Shared.Messages;
using FileProcessing.Shared.Models;
using FileProcessing.Worker.Services;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace FileProcessing.Worker;

public class Worker(
    ILogger<Worker> logger,
    IServiceScopeFactory scopeFactory,
    FileProcessor processor,
    IConfiguration config) : BackgroundService
{
    private readonly int _delaySeconds = config.GetValue("Worker:DelaySeconds", 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = config["RabbitMQ:Host"] ?? "localhost",
            UserName = config["RabbitMQ:User"] ?? "guest",
            Password = config["RabbitMQ:Password"] ?? "guest"
        };

        await using var connection = await ConnectWithRetryAsync(factory, stoppingToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

        await channel.QueueDeclareAsync(QueueNames.FileProcessingJobs, durable: true, exclusive: false,
            autoDelete: false, cancellationToken: stoppingToken);

        // Mỗi lần chỉ nhận 1 message, xử lý xong mới nhận tiếp
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            JobMessage? message = null;
            try
            {
                message = JsonSerializer.Deserialize<JobMessage>(ea.Body.Span);
            }
            catch (JsonException) { }

            if (message == null)
            {
                logger.LogWarning("Message không hợp lệ, bỏ qua.");
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false);
                return;
            }

            await HandleJobAsync(message, stoppingToken);
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false);
        };

        await channel.BasicConsumeAsync(QueueNames.FileProcessingJobs, autoAck: false, consumer, stoppingToken);
        logger.LogInformation("Worker đang lắng nghe queue '{Queue}'...", QueueNames.FileProcessingJobs);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task HandleJobAsync(JobMessage message, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var job = await db.ProcessingJobs
            .Include(j => j.FileRecord)
            .FirstOrDefaultAsync(j => j.Id == message.JobId, ct);

        if (job == null)
        {
            logger.LogWarning("Không tìm thấy job {JobId} trong DB, bỏ qua.", message.JobId);
            return;
        }

        // Message có thể bị gửi lại; job đã xong thì không xử lý lần nữa
        if (job.Status is JobStatus.Completed or JobStatus.Failed)
        {
            logger.LogInformation("Job {JobId} đã ở trạng thái {Status}, bỏ qua.", job.Id, job.Status);
            return;
        }

        job.Status = JobStatus.Processing;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Job {JobId}: Processing ({Type}) file {File}", job.Id, job.ProcessingType, job.FileRecord.OriginalFileName);

        try
        {
            if (_delaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(_delaySeconds), ct);

            job.ResultPath = await processor.ProcessAsync(job.FileRecord.FilePath, job.ProcessingType, ct);
            job.Status = JobStatus.Completed;
            logger.LogInformation("Job {JobId}: Completed -> {Result}", job.Id, job.ResultPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.Status = JobStatus.Failed;
            job.ErrorMessage = ex.Message;
            logger.LogError("Job {JobId}: Failed - {Error}", job.Id, ex.Message);
        }

        job.ProcessedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task<IConnection> ConnectWithRetryAsync(ConnectionFactory factory, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await factory.CreateConnectionAsync(ct);
            }
            catch (BrokerUnreachableException)
            {
                logger.LogWarning("Chưa kết nối được RabbitMQ ({Host}), thử lại sau 5 giây...", factory.HostName);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }
}
