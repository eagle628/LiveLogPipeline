using Microsoft.Extensions.Logging;
using LiveLogPipeline.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Configuration;

namespace LiveLogPipeline;

public static class LiveLogPipelineBuilderExtensions
{
    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder)
    {
        // Add configuration support for the logging builder
        builder.AddConfiguration();

        // Register the core services for the live log pipeline
        builder.Services.TryAddSingleton<LiveLogPipelineCore>();
        builder.Services.TryAddSingleton<ILiveLogPipeline>(provider => provider.GetRequiredService<LiveLogPipelineCore>());
        builder.Services.TryAddSingleton<LiveLogRouter>();
        builder.Services.TryAddSingleton<LiveLogScopeContext>();
        builder.Services.TryAddScoped<IScopedLiveLogPipeline, ScopedLiveLogPipeline>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, LiveLogLoggerProvider>());
        builder.Services.TryAddSingleton(TimeProvider.System);
        
        // Register the provider options for LiveLogLoggerProvider
        LoggerProviderOptions.RegisterProviderOptions<LiveLogPipelineOptions, LiveLogLoggerProvider>(builder.Services);
        
        // Configuration validation for LiveLogPipelineOptions
        _ = builder.Services.AddOptions<LiveLogPipelineOptions>()
        // TODO: Consider grouping option validation in the options class or creating a dedicated class for it.
                        .Validate(options => options.MinimumRetainedEntryCount > 0, "Capacity must be greater than 0")
                        .Validate(options => options.MinimumRetainedEntryCount <= LiveLogPipelineCore.MAX_MINIMUM_RETAINED_ENTRY_COUNT, "MinimumRetainedEntryCount must be less than or equal to 2^30")
                        .Validate(options => options.FlushInterval > TimeSpan.Zero, "FlushInterval must be greater than 0")
                        .Validate(options => options.MaxBatchSize > 0, "MaxBatchSize must be greater than 0");

        return builder;
    }

    public static ILoggingBuilder AddLiveLogPipeline(this ILoggingBuilder builder, Action<LiveLogPipelineOptions> configure)
    {
        _ = builder.AddLiveLogPipeline();
        _ = builder.Services.Configure(configure);
        return builder;
    }
}