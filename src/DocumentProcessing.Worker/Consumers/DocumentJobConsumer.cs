using System.Text.Json;
using DocumentProcessing.Application.Interfaces;
using DocumentProcessing.Application.Messaging;
using DocumentProcessing.Domain.Entities;
using DocumentProcessing.Domain.Enums;
using DocumentProcessing.Infrastructure.Messaging;
using DocumentProcessing.Worker.Messaging;
using DocumentProcessing.Worker.Services;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DocumentProcessing.Worker.Consumers;

public class DocumentJobConsumer : BackgroundService
{
    private readonly ConnectionFactory _connectionFactory;
    private readonly RabbitMqOptions _options;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<DocumentJobConsumer> _logger;
    private readonly IDocumentAnalysisService _analysisService;

    public DocumentJobConsumer(
        ConnectionFactory connectionFactory, 
        IOptions<RabbitMqOptions> rabbitMqOptions,
        IServiceScopeFactory serviceScopeFactory, 
        ILogger<DocumentJobConsumer> logger,
        IDocumentAnalysisService documentAnalysisService)
    {
        _connectionFactory = connectionFactory;
        _options = rabbitMqOptions.Value;
        _serviceScopeFactory = serviceScopeFactory;
        _logger = logger;
        _analysisService = documentAnalysisService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var connection = await _connectionFactory.CreateConnectionAsync(stoppingToken);
        
        var channelOptions = new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);
        await using var channel = await connection.CreateChannelAsync(channelOptions, cancellationToken: stoppingToken);
        
        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ReceivedAsync += (_, ea) => HandleMessageSafelyAsync(channel, ea, stoppingToken);

        await channel.BasicConsumeAsync(
            queue: _options.QueueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task HandleMessageAsync(
        IChannel channel,
        BasicDeliverEventArgs ea,
        CancellationToken cancellationToken)
    {
        var xDeathResult = XDeathReader.GetRejectedCount(ea.BasicProperties.Headers, _options.QueueName);
        
        var body = ea.Body.ToArray();
        
        ProcessDocumentJobMessage? message;

        try
        {
            message = JsonSerializer.Deserialize<ProcessDocumentJobMessage>(body);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Received malformed ProcessDocumentJobMessage JSON.");
            await DeadLetterAsync(channel, ea, "Malformed ProcessDocumentJobMessage JSON", cancellationToken);
            
            return;
        }

        if (message is null)
        {
            _logger.LogWarning("Received invalid or empty ProcessDocumentJobMessage.");
            await DeadLetterAsync(channel, ea, "Message is null", cancellationToken);
            return;
        }
        
        if (xDeathResult.IsMalformed)
        {
            _logger.LogWarning("Malformed x-death header detected. Dead-lettering. JobId: {JobId}.",
                message.JobId);
            
            await DeadLetterAsync(channel, ea, "Malformed x-death header", cancellationToken);
            return;
        }
        
        _logger.LogInformation("Received job message for job {JobId}.", message.JobId);
        
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        
        var repo = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        
        DocumentJob? job = null;

        try
        {
            job = await repo.JobRepository.GetTrackedByIdAsync(message.JobId, cancellationToken);
            if (job is null)
            {
                _logger.LogWarning("Job {JobId} was not found.", message.JobId);
                await DeadLetterAsync(channel, ea, "Job not found", cancellationToken);
                return;
            }

            if (job.Status is JobStatus.Completed or JobStatus.Failed)
            {
                _logger.LogInformation("DocumentJob {JobID} already in terminal state {JobStatus}, ignoring request",
                    job.Id, job.Status);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: cancellationToken);
                return;
            }

            if (job.Status == JobStatus.Queued)
            {
                job.MarkProcessing();
                await repo.CommitAsync(cancellationToken);
            }
            else if (job.Status != JobStatus.Processing)
            {
                _logger.LogWarning(
                    "Job {JobId} was in unexpected job status: {Status}. Dead-lettering.",
                    job.Id,
                    job.Status);
                await DeadLetterAsync(channel, ea, $"Unexpected job status {job.Status}", cancellationToken);
                return;
            }

            _logger.LogInformation("Started processing job {JobId}.", job.Id);

            var result = _analysisService.Analyze(job.InputText);

            job.MarkCompleted(result);

            await repo.CommitAsync(cancellationToken);
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: cancellationToken);

            _logger.LogInformation("Completed processing job {JobId}.", job.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Shutdown requested; requeueing job {JobId}.", message.JobId);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (xDeathResult.Count < _options.MaxRetries)
            {
                _logger.LogWarning(ex,
                    "Attempt {Attempt}/{MaxAttempts} for job {JobId} failed, retrying.",
                    xDeathResult.Count + 1, _options.MaxRetries + 1, message.JobId);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken);
                
                return;
            }
            
            _logger.LogError(ex, 
                "Retry attempts exhausted for job {JobId}. Marking job failed and dead-lettering.", 
                message.JobId);

            if (job is not null)
            {
                job.MarkFailed(ex.Message);
                await repo.CommitAsync(cancellationToken);
            }
            
            await DeadLetterAsync(channel, ea, "Retry attempts exhausted", cancellationToken);
        }
    }

    private async Task DeadLetterAsync(IChannel channel, BasicDeliverEventArgs ea, string reason, CancellationToken cancellationToken)
    {
        var properties = new BasicProperties(ea.BasicProperties);

        properties.Headers = ea.BasicProperties.Headers is { } original
            ? new Dictionary<string, object?>(original)
            : new Dictionary<string, object?>();
        
        properties.Headers["x-dead-letter-reason"] = reason;
        properties.Persistent = true;
        
        await channel.BasicPublishAsync(
            exchange: _options.DeadLetterExchange,
            routingKey: _options.DeadLetterRoutingKey,
            mandatory: true,
            basicProperties: properties,
            body: ea.Body,
            cancellationToken: cancellationToken
        );
        
        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: cancellationToken);
    }

    private async Task HandleMessageSafelyAsync(IChannel channel, BasicDeliverEventArgs ea,
        CancellationToken stoppingToken)
    {
        try
        {
            await HandleMessageAsync(channel, ea, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Shutdown requested; requeuing delivery {DeliveryTag}.", ea.DeliveryTag);
                
            try
            {
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
            catch (Exception e)
            {
                _logger.LogError(e, 
                    "Failed to nack delivery {DeliveryTag}; broker will redeliver when the channel closes.", 
                    ea.DeliveryTag);
            }
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex,
                "Unhandled failure processing delivery {DeliveryTag} (redelivered: {Redelivered}); sending to retry queue.",
                ea.DeliveryTag, ea.Redelivered);

            try
            {
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
            }
            catch (Exception e)
            {
                _logger.LogError(e, 
                    "Failed to nack delivery {DeliveryTag}; broker will redeliver when the channel closes.", 
                    ea.DeliveryTag);
            }
        }
    }
}