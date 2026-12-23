using System.Text.Json;
using FileProcessing.Shared.Messages;
using RabbitMQ.Client;

namespace FileProcessing.Api.Services;

public class RabbitMqPublisher : IAsyncDisposable
{
    private const string QueueName = QueueNames.FileProcessingJobs;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly ConnectionFactory _factory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public RabbitMqPublisher(IConfiguration config, ILogger<RabbitMqPublisher> logger)
    {
        _logger = logger;
        _factory = new ConnectionFactory
        {
            HostName = config["RabbitMQ:Host"] ?? "localhost",
            UserName = config["RabbitMQ:User"] ?? "guest",
            Password = config["RabbitMQ:Password"] ?? "guest",
            // Lớp này tự nối lại, tắt cơ chế của thư viện để không có 2 kết nối song song
            AutomaticRecoveryEnabled = false
        };
    }

    public async Task PublishAsync<T>(T message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var props = new BasicProperties { Persistent = true, ContentType = "application/json" };

        await _lock.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(AttemptTimeout);
                    var channel = await GetChannelAsync(timeout.Token);

                    // Channel bật publisher confirms: chỉ trả về khi RabbitMQ xác nhận đã nhận message
                    await channel.BasicPublishAsync(exchange: "", routingKey: QueueName, mandatory: true,
                        basicProperties: props, body: body, cancellationToken: timeout.Token);
                    return;
                }
                catch (Exception ex)
                {
                    await CloseAsync();
                    if (attempt == MaxAttempts) throw;

                    _logger.LogWarning("Gửi message lần {Attempt}/{Max} thất bại: {Error}. Thử lại...",
                        attempt, MaxAttempts, ex.Message);
                    await Task.Delay(RetryDelay);
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> CanConnectAsync()
    {
        await _lock.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(AttemptTimeout);
            await GetChannelAsync(timeout.Token);
            return true;
        }
        catch (Exception)
        {
            await CloseAsync();
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;

        await CloseAsync();
        _connection = await _factory.CreateConnectionAsync(ct);
        _channel = await _connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        await _channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: ct);
        _logger.LogInformation("Đã kết nối RabbitMQ ({Host}).", _factory.HostName);
        return _channel;
    }

    private async Task CloseAsync()
    {
        var connection = _connection;
        _channel = null;
        _connection = null;
        if (connection == null) return;

        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lỗi khi đóng kết nối RabbitMQ cũ.");
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
