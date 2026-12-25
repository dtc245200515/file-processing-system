using System.Text.Json;
using FileProcessing.Shared.Data;
using FileProcessing.Shared.Messages;
using FileProcessing.Shared.Models;
using FileProcessing.Worker.Services;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace FileProcessing.Worker;

public class Worker(
    ILogger<Worker> logger,
    IServiceScopeFactory scopeFactory,
    FileProcessor processor,
    IConfiguration config) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    private readonly int _delaySeconds = config.GetValue("Worker:DelaySeconds", 0);

    // Docker healthcheck đọc thời gian sửa của file này để biết Worker còn hoạt động
    private readonly string _heartbeatFile = Path.Combine(Path.GetTempPath(), "worker-heartbeat");

    // Khi mất kết nối, RabbitMQ gửi lại message trong lúc lần xử lý cũ có thể còn đang chạy
    private readonly SemaphoreSlim _jobLock = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = config["RabbitMQ:Host"] ?? "localhost",
            UserName = config["RabbitMQ:User"] ?? "guest",
            Password = config["RabbitMQ:Password"] ?? "guest",
            AutomaticRecoveryEnabled = false
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeUntilDisconnectedAsync(factory, stoppingToken);
                logger.LogWarning("Mất kết nối RabbitMQ, kết nối lại sau {Delay} giây...", RetryDelay.TotalSeconds);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Chưa kết nối được RabbitMQ ({Host}): {Error}. Thử lại sau {Delay} giây...",
                    factory.HostName, ex.Message, RetryDelay.TotalSeconds);
            }

            await Task.Delay(RetryDelay, stoppingToken);
        }
    }

    private async Task ConsumeUntilDisconnectedAsync(ConnectionFactory factory, CancellationToken ct)
    {
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);

        await channel.QueueDeclareAsync(QueueNames.FileProcessingJobs, durable: true, exclusive: false,
            autoDelete: false, cancellationToken: ct);

        // Mỗi lần chỉ nhận 1 message, xử lý xong mới nhận tiếp
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, ea) => OnMessageAsync(channel, ea, ct);

        await channel.BasicConsumeAsync(QueueNames.FileProcessingJobs, autoAck: false, consumer, ct);
        logger.LogInformation("Worker đang lắng nghe queue '{Queue}'...", QueueNames.FileProcessingJobs);

        do
        {
            await File.WriteAllTextAsync(_heartbeatFile, DateTime.UtcNow.ToString("O"), ct);
            await Task.Delay(HeartbeatInterval, ct);
        } while (channel.IsOpen && consumer.IsRunning);
    }

    private async Task OnMessageAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        try
        {
            var message = ParseMessage(ea.Body.Span);
            if (message == null)
            {
                logger.LogWarning("Message không hợp lệ, loại khỏi queue.");
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, ct);
                return;
            }

            try
            {
                await _jobLock.WaitAsync(ct);
                try
                {
                    await HandleJobAsync(message, ct);
                }
                finally
                {
                    _jobLock.Release();
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Lỗi xử lý file đã được ghi thành Failed; tới đây là lỗi hạ tầng (vd. DB) nên trả lại queue để làm lại
                logger.LogError("Job {JobId}: lỗi hệ thống - {Error}. Trả message về queue sau {Delay} giây.",
                    message.JobId, ex.Message, RetryDelay.TotalSeconds);
                await Task.Delay(RetryDelay, ct);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, ct);
                return;
            }

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Worker đang tắt: message chưa ack nên RabbitMQ sẽ tự gửi lại
        }
        catch (Exception ex)
        {
            logger.LogWarning("Không gửi được ack/nack: {Error}. RabbitMQ sẽ gửi lại message.", ex.Message);
        }
    }

    private static JobMessage? ParseMessage(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonSerializer.Deserialize<JobMessage>(body);
        }
        catch (JsonException)
        {
            return null;
        }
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

            job.ResultPath = await processor.ProcessAsync(job.FileRecord.StoredFileName, job.ProcessingType, ct);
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
}
