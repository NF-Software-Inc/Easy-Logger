using Easy_Logger.Models;
using Easy_Logger.Providers;
using Easy_Logger.Services;
using Microsoft.Extensions.Logging;

namespace Easy_Logger.Loggers;

/// <summary>
/// Logging endpoint that records to the browser console in a <see cref="Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebView"/> using JS Interop
/// </summary>
/// <remarks>
/// Log entries recorded before a <see cref="Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebView"/> is initialized are buffered via <see cref="MemoryLogger"/> until ready or expired.
/// </remarks>
public class BrowserLogger : ILogger
{
	private readonly MemoryLogger BufferLogger;
	private readonly Func<BrowserLoggerConfiguration> Configuration;
	private readonly BlazorWebViewDispatcher Dispatcher;
	private readonly string Source;

	/// <summary>
	/// Initializes a new instance of <see cref="BrowserLogger"/>
	/// </summary>
	/// <param name="source">Stores the source for the logger</param>
	/// <param name="configuration">A function to return the configuration for the logger</param>
	public BrowserLogger(string source, Func<BrowserLoggerConfiguration> configuration) : this(source, BlazorWebViewDispatcher.GetSharedDispatcher(configuration), configuration) { }

	/// <summary>
	/// Initializes a new instance of <see cref="BrowserLogger"/>
	/// </summary>
	/// <param name="source">Stores the source for the logger</param>
	/// <param name="logLevels">A function to return the log levels to record log entries for</param>
	/// <param name="ignoredMessages">Any log messages containing these strings will not be recorded</param>
	public BrowserLogger(string source, Func<LogLevel[]> logLevels, List<string> ignoredMessages) : this(source, () => new BrowserLoggerConfiguration()
	{
		LogLevels = logLevels(),
		IgnoredMessages = ignoredMessages
	}) { }

	internal BrowserLogger(string source, BlazorWebViewDispatcher dispatcher, Func<BrowserLoggerConfiguration> configuration)
	{
		Configuration = configuration;
		Dispatcher = dispatcher;
		Source = source;

		BufferLogger = new MemoryLogger(source, () =>
		{
			var current = Configuration();

			return new MemoryLoggerConfiguration()
			{
				LogLevels = current.LogLevels,
				IgnoredMessages = current.IgnoredMessages,
				Expiry = current.Expiry,
				MemoryLog = Dispatcher.MemoryLog
			};
		});
	}

	/// <inheritdoc/>
	public IDisposable? BeginScope<TState>(TState state) where TState : notnull => default;

	/// <inheritdoc/>
	public bool IsEnabled(LogLevel logLevel) => Configuration().LogLevels.Contains(logLevel);

	/// <inheritdoc/>
	public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
	{
		if (IsEnabled(logLevel) == false)
			return;

		var current = Configuration();

		if (Dispatcher.HasReadyWebView == false)
		{
			if (current.Expiry > TimeSpan.Zero)
				BufferLogger.Log(logLevel, eventId, state, exception, formatter);

			if (Dispatcher.HasReadyWebView)
				Dispatcher.SignalFlush();

			return;
		}

		var entry = new LoggerEntry(formatter(state, exception))
		{
			Id = eventId,
			Severity = logLevel,
			Source = Source
		};

		if (current.IgnoredMessages.Any(x => entry.Message.Contains(x, StringComparison.OrdinalIgnoreCase)))
			return;

		Dispatcher.Enqueue(entry, current);
	}
}
