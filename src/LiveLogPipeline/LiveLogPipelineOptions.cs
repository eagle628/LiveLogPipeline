using Microsoft.Extensions.Logging;
using System.ComponentModel.DataAnnotations;

namespace LiveLogPipeline;

public class LiveLogPipelineOptions
{
	[Range(1, int.MaxValue/2)]
	public int MaxCapacity { get; set; } = 200;
	[Range(typeof(TimeSpan), "00:00:00.001", "1.00:00:00")]
	public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(100);
	[Range(1, int.MaxValue)]
	public int MaxBatchSize { get; set; } = 100;
	[EnumDataType(typeof(BatchMode))]
	public BatchMode Mode { get; set; } = BatchMode.Periodic;
	[EnumDataType(typeof(LogLevel))]
	public LogLevel MinLogLevel { get; set; } = LogLevel.Information;
	public HashSet<int>? IncludedEventIds { get; set; }
}

public enum BatchMode
{
	Periodic,
	Debounce
}

