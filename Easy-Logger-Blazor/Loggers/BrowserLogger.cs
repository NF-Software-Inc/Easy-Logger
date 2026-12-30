using Easy_Logger.Models;
using Easy_Logger.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Easy_Logger.Loggers;

/// <summary>
/// Logging endpoint that records to the browser console using JS Interop
/// </summary>
public class BrowserLogger : ILogger
{
	private readonly Func<BrowserLoggerConfiguration> Configuration;
	private readonly string Source;
	private readonly IJSRuntime JsRuntime;

	/// <param name="source">Stores the source for the logger</param>
	/// <param name="jsRuntime">A JS Runtime object to record logs</param>
	/// <param name="configuration">A function to return the configuration for the logger</param>
	public BrowserLogger(string source, IJSRuntime jsRuntime, Func<BrowserLoggerConfiguration> configuration)
	{
		Configuration = configuration;
		JsRuntime = jsRuntime;
		Source = source;
	}

	/// <param name="source">Stores the source for the logger</param>
	/// <param name="jsRuntime">A JS Runtime object to record logs</param>
	/// <param name="logLevels">A function to return the log levels to record log entries for</param>
	/// <param name="ignoredMessages">Any log messages containing these strings will not be recorded</param>
	public BrowserLogger(string source, IJSRuntime jsRuntime, Func<LogLevel[]> logLevels, List<string> ignoredMessages)
	{
		Configuration = () => new BrowserLoggerConfiguration()
		{
			LogLevels = logLevels(),
			IgnoredMessages = ignoredMessages
		};

		JsRuntime = jsRuntime;
		Source = source;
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

		var entry = new LoggerEntry(formatter(state, exception))
		{
			Id = eventId,
			Severity = logLevel,
			Source = Source
		};

		var current = Configuration();

		if (current.IgnoredMessages.Any(x => entry.Message.Contains(x, StringComparison.OrdinalIgnoreCase)))
			return;

		string message;

		if (current.Formatter == null)
			message = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}; Severity={entry.Severity}; Source={entry.Source}" + Environment.NewLine + entry.Message;
		else
			message = current.Formatter.Invoke(entry);

		var method = logLevel switch
		{
			LogLevel.Critical or LogLevel.Error => "console.error",
			LogLevel.Warning => "console.warn",
			LogLevel.Information => "console.info",
			LogLevel.Debug => "console.debug",
			LogLevel.Trace => "console.trace",
			_ => "console.log"
		};

		InvokeConsoleAsync(method, message, current.CssStyles);
	}

	private async void InvokeConsoleAsync(string method, string message, List<string>? css)
	{
		try
		{
			if (css == null || css.Count == 0)
				await JsRuntime.InvokeVoidAsync(method, message);
			else if (css.Count == 1)
				await JsRuntime.InvokeVoidAsync(method, message, css[0]);
			else if (css.Count == 2)
				await JsRuntime.InvokeVoidAsync(method, message, css[0], css[1]);
			else if (css.Count == 3)
				await JsRuntime.InvokeVoidAsync(method, message, css[0], css[1], css[2]);
			else if (css.Count == 4)
				await JsRuntime.InvokeVoidAsync(method, message, css[0], css[1], css[2], css[3]);
			else if (css.Count >= 5)
				await JsRuntime.InvokeVoidAsync(method, message, css[0], css[1], css[2], css[3], css[4]);
		}
		catch { }
	}
}
