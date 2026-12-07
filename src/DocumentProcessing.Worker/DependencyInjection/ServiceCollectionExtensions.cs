using DocumentProcessing.Infrastructure.Messaging;
using DocumentProcessing.Worker.Consumers;
using DocumentProcessing.Worker.Services;

namespace DocumentProcessing.Worker.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWorkerServices(this IServiceCollection services)
    {
        services.AddOptions<RabbitMqOptions>()
            .Validate(o =>
                    !string.IsNullOrWhiteSpace(o.DeadLetterExchange) &&
                    !string.IsNullOrWhiteSpace(o.DeadLetterRoutingKey) &&
                    o.MaxRetries >= 0,
                "Worker requires DeadLetterExchange, DeadLetterRoutingKey and a non-negative MaxRetries.")
            .ValidateOnStart();
        
        services.AddSingleton<IDocumentAnalysisService,DocumentAnalysisService>();
        services.AddHostedService<DocumentJobConsumer>();
        
        return services;
    }
}