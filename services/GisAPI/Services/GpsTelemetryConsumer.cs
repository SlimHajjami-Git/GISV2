using System.Text;
using System.Text.Json;
using MediatR;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using GisAPI.Application.Features.Gps.Commands.BroadcastPosition;

namespace GisAPI.Services;

/// <summary>
/// Background service that consumes GPS telemetry events from RabbitMQ
/// and broadcasts them via SignalR for real-time updates using CQRS pattern
/// </summary>
public class GpsTelemetryConsumer : BackgroundService
{
    private static readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly ILogger<GpsTelemetryConsumer> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IConfiguration _configuration;
    private readonly IRedisCacheService _redisCache;
    private IConnection? _connection;
    private IChannel? _channel;

    public GpsTelemetryConsumer(
        ILogger<GpsTelemetryConsumer> logger,
        IServiceProvider serviceProvider,
        IConfiguration configuration,
        IRedisCacheService redisCache)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _configuration = configuration;
        _redisCache = redisCache;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var rabbitHost = _configuration["RabbitMQ:Host"];
        if (string.IsNullOrEmpty(rabbitHost))
        {
            _logger.LogWarning("RabbitMQ:Host not configured, GPS telemetry consumer disabled");
            return;
        }

        await Task.Delay(1000, stoppingToken); // Brief wait for RabbitMQ startup (reduced from 5s)

        try
        {
            await ConnectToRabbitMQ(stoppingToken);
            await ConsumeMessages(stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GPS Telemetry Consumer failed");
        }
    }

    private async Task ConnectToRabbitMQ(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _configuration["RabbitMQ:Host"] ?? "localhost",
            Port = int.Parse(_configuration["RabbitMQ:Port"] ?? "5672"),
            UserName = _configuration["RabbitMQ:Username"] ?? "guest",
            Password = _configuration["RabbitMQ:Password"] ?? "guest"
        };

        var retryCount = 0;
        const int maxRetries = 10;

        while (!stoppingToken.IsCancellationRequested && retryCount < maxRetries)
        {
            try
            {
                _connection = await factory.CreateConnectionAsync(stoppingToken);
                // Le client se reconnecte seul et en SILENCE : sans ce message, RabbitMQ pouvait tomber
                // (plus de temps réel ni d'alertes) sans laisser la moindre trace.
                _connection.ConnectionShutdownAsync += (_, e) =>
                {
                    if (e.Initiator != ShutdownInitiator.Application)
                        _logger.LogError(new RabbitMQ.Client.Exceptions.AlreadyClosedException(e), "Connexion RabbitMQ perdue");
                    return Task.CompletedTask;
                };
                _channel = await _connection.CreateChannelAsync(cancellationToken: stoppingToken);

                var exchange = _configuration["RabbitMQ:Exchange"] ?? "telemetry.raw";
                var queue = _configuration["RabbitMQ:Queue"] ?? "gps.telemetry.dotnet";
                var routingKey = _configuration["RabbitMQ:RoutingKey"] ?? "hh";

                await _channel.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, cancellationToken: stoppingToken);
                
                // Configure queue with TTL and Dead Letter Exchange
                var dlxExchange = _configuration["RabbitMQ:DeadLetterExchange"] ?? "gis.dlx";
                var dlqQueue = _configuration["RabbitMQ:DeadLetterQueue"] ?? "gis.dead-letters";

                await _channel.ExchangeDeclareAsync(dlxExchange, ExchangeType.Fanout, durable: true, cancellationToken: stoppingToken);
                await _channel.QueueDeclareAsync(dlqQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: stoppingToken);
                await _channel.QueueBindAsync(dlqQueue, dlxExchange, "", cancellationToken: stoppingToken);

                var queueArgs = new Dictionary<string, object?>
                {
                    { "x-message-ttl", 300000 },
                    { "x-dead-letter-exchange", dlxExchange }
                };
                await _channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: queueArgs, cancellationToken: stoppingToken);
                await _channel.QueueBindAsync(queue, exchange, routingKey, cancellationToken: stoppingToken);

                // Allow processing up to 10 messages concurrently (prevents head-of-line blocking)
                await _channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, cancellationToken: stoppingToken);

                _logger.LogInformation("Connected to RabbitMQ, consuming from queue: {Queue} (prefetch=10)", queue);
                return;
            }
            catch (Exception ex)
            {
                retryCount++;
                _logger.LogWarning(ex, "Failed to connect to RabbitMQ (attempt {Attempt}/{MaxRetries})", retryCount, maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        throw new Exception("Failed to connect to RabbitMQ after maximum retries");
    }

    private async Task ConsumeMessages(CancellationToken stoppingToken)
    {
        if (_channel == null) return;

        var queue = _configuration["RabbitMQ:Queue"] ?? "gps.telemetry.dotnet";
        var consumer = new AsyncEventingBasicConsumer(_channel);

        var maxRetries = int.Parse(_configuration["RabbitMQ:MaxRetries"] ?? "3");

        consumer.ReceivedAsync += async (model, ea) =>
        {
            try
            {
                var body = ea.Body.ToArray();
                var message = Encoding.UTF8.GetString(body);
                
                await ProcessTelemetryMessage(message);
                
                await _channel.BasicAckAsync(ea.DeliveryTag, false);
            }
            catch (Exception ex)
            {
                var retryCount = GetRetryCount(ea.BasicProperties);
                if (retryCount >= maxRetries)
                {
                    _logger.LogError(ex,
                        "Telemetry message failed after {MaxRetries} retries, sending to DLQ. DeliveryTag={DeliveryTag}",
                        maxRetries, ea.DeliveryTag);
                    await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
                }
                else
                {
                    _logger.LogWarning(ex,
                        "Telemetry message failed (attempt {Attempt}/{MaxRetries}), requeuing. DeliveryTag={DeliveryTag}",
                        retryCount + 1, maxRetries, ea.DeliveryTag);
                    await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
                }
            }
        };

        await _channel.BasicConsumeAsync(queue, autoAck: false, consumer: consumer, cancellationToken: stoppingToken);

        // Keep the service running
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(1000, stoppingToken);
        }
    }

    private async Task ProcessTelemetryMessage(string message)
    {
        try
        {
            var telemetry = JsonSerializer.Deserialize<TelemetryMessage>(message, _jsonOptions);

            if (telemetry == null)
            {
                _logger.LogWarning("Failed to deserialize telemetry message");
                return;
            }

            // IMPORTANT: Ignore old messages (RabbitMQ may have accumulated stale data)
            // Use ingested_at (when Rust processed the frame) NOT recorded_at (GPS timestamp)
            // GPS recorded_at can have timezone offset or tracker clock drift
            var referenceTime = telemetry.IngestedAt ?? telemetry.RecordedAt;
            var messageAge = DateTime.UtcNow - referenceTime;
            if (messageAge.TotalMinutes > 10)
            {
                _logger.LogInformation("Ignoring stale RabbitMQ message for device {DeviceUid}: ingested {Age:F1} minutes ago (recorded {RecordedAge:F1} min ago)", 
                    telemetry.DeviceUid, messageAge.TotalMinutes, (DateTime.UtcNow - telemetry.RecordedAt).TotalMinutes);
                return;
            }

            // Calculate and log latency for real-time monitoring
            var now = DateTime.UtcNow;
            var totalLatencyMs = (now - telemetry.RecordedAt).TotalMilliseconds;
            var pipelineLatencyMs = telemetry.IngestedAt.HasValue 
                ? (now - telemetry.IngestedAt.Value).TotalMilliseconds 
                : -1;
            
            _logger.LogInformation(
                "📡 Telemetry received: Device={DeviceUid}, TotalLatency={TotalLatency:F0}ms, PipelineLatency={PipelineLatency:F0}ms",
                telemetry.DeviceUid, totalLatencyMs, pipelineLatencyMs);

            _logger.LogDebug("Processing telemetry for device: {DeviceUid}", telemetry.DeviceUid);

            // Use MediatR to handle the broadcast with CQRS pattern
            // This includes adaptive interval logic based on vehicle state
            using var scope = _serviceProvider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            var command = new BroadcastPositionCommand(
                DeviceUid: telemetry.DeviceUid,
                Latitude: telemetry.Latitude,
                Longitude: telemetry.Longitude,
                SpeedKph: telemetry.SpeedKph,
                CourseDeg: telemetry.CourseDeg,
                IgnitionOn: telemetry.IgnitionOn,
                RecordedAt: telemetry.RecordedAt,
                AlertType: telemetry.AlertType
            );

            var result = await mediator.Send(command);

            if (result.Broadcasted)
            {
                _logger.LogDebug("Position broadcasted for device: {DeviceUid}, Vehicle: {VehicleId}",
                    telemetry.DeviceUid, result.VehicleId);
            }
            else
            {
                _logger.LogDebug("Position skipped for device: {DeviceUid}, Reason: {Reason}",
                    telemetry.DeviceUid, result.SkipReason);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing telemetry message: {Message}", message);
        }
    }

    private static int GetRetryCount(IReadOnlyBasicProperties properties)
    {
        if (properties.Headers == null || !properties.Headers.TryGetValue("x-death", out var deathObj))
            return 0;

        if (deathObj is List<object> deathList && deathList.Count > 0)
        {
            if (deathList[0] is Dictionary<string, object> deathEntry &&
                deathEntry.TryGetValue("count", out var countObj))
            {
                return Convert.ToInt32(countObj);
            }
        }

        return 0;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_channel != null)
        {
            await _channel.CloseAsync(cancellationToken);
        }
        if (_connection != null)
        {
            await _connection.CloseAsync(cancellationToken);
        }
        await base.StopAsync(cancellationToken);
    }
}

public class TelemetryMessage
{
    [System.Text.Json.Serialization.JsonPropertyName("device_uid")]
    public string DeviceUid { get; set; } = string.Empty;
    
    [System.Text.Json.Serialization.JsonPropertyName("protocol")]
    public string Protocol { get; set; } = string.Empty;
    
    [System.Text.Json.Serialization.JsonPropertyName("latitude")]
    public double Latitude { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("longitude")]
    public double Longitude { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("speed_kph")]
    public double? SpeedKph { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("heading_deg")]
    public double? CourseDeg { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("ignition_on")]
    public bool? IgnitionOn { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("recorded_at")]
    public DateTime RecordedAt { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("ingested_at")]
    public DateTime? IngestedAt { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("alert_type")]
    public string? AlertType { get; set; }
}



