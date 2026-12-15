using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using LiveLogPipeline.Internal;

namespace LiveLogPipeline;

public static class LiveLogPipelineBuilderExtensions
{
    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder)
    {
        // add configuration support for logging builder
        builder.AddConfiguration();

        // Register the LiveLogPipeline logger provider
        builder.Services.TryAddSingleton<LiveLogPipelineCoreLoggerFactory>(sp => new LiveLogPipelineCoreLoggerFactory(() => sp.GetRequiredService<ILoggerFactory>()));
        builder.Services.TryAddSingleton<LiveLogPipelineCore>();
        builder.Services.TryAddSingleton<ILiveLogPipeline>(provider => provider.GetRequiredService<LiveLogPipelineCore>());
        builder.Services.TryAddSingleton<ILoggerProvider, LiveLogPipelineLoggerProvider>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, LiveLogPipelineLoggerProvider>());
        builder.Services.TryAddSingleton(TimeProvider.System);

        // register the provider options
        LoggerProviderOptions.RegisterProviderOptions<LiveLogPipelineOptions, LiveLogPipelineLoggerProvider>(builder.Services);

        // configuration for LiveLogPipelineOptions
        _ = builder.Services
            .AddOptions<LiveLogPipelineOptions>()
            .ValidateDataAnnotations();

        return builder;
    }
    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder, Action<LiveLogPipelineOptions> configure)
    {
        _ = builder.AddLiveLogPipeline();
        _ = builder.Services.Configure(configure);
        return builder;
    }
}