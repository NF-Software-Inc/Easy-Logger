using Easy_Logger.Interfaces;
using Easy_Logger.Loggers;
using Easy_Logger.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using System.Collections.Concurrent;

namespace Easy_Logger.Providers;

/// <summary>
/// Creates instances of <see cref="BrowserLogger"/> as required
/// </summary>
/// <remarks>
/// Based on <see href="https://docs.microsoft.com/en-us/dotnet/core/extensions/custom-logging-provider">Documentation</see>.
/// </remarks>
[ProviderAlias("BrowserLogger")]
public class BrowserLoggerProvider : ILoggerProvider
{
	private readonly BlazorWebViewDispatcher Dispatcher;
	private readonly ConcurrentDictionary<string, ILogger> Loggers = new(StringComparer.OrdinalIgnoreCase);
	private BrowserLoggerConfiguration Configuration;
	private readonly IDisposable? OnChangeToken;

	/// <summary>
	/// Initializes a new instance of <see cref="BrowserLoggerProvider"/> with default configuration.
	/// </summary>
	public BrowserLoggerProvider()
	{
		Configuration = new BrowserLoggerConfiguration();
		Dispatcher = new BlazorWebViewDispatcher(GetConfiguration);
	}

	/// <summary>
	/// Initializes a new instance of <see cref="BrowserLoggerProvider"/> with the provided configuration.
	/// </summary>
	/// <param name="configuration">The configuration to use with created loggers.</param>
	public BrowserLoggerProvider(BrowserLoggerConfiguration configuration)
	{
		Configuration = configuration;
		Dispatcher = new BlazorWebViewDispatcher(GetConfiguration);
	}

	/// <summary>
	/// Initializes a new instance of <see cref="BrowserLoggerProvider"/> with monitored configuration options.
	/// </summary>
	/// <param name="configuration">The configuration to use with created loggers.</param>
	public BrowserLoggerProvider(IOptionsMonitor<BrowserLoggerConfiguration> configuration)
	{
		Configuration = configuration.CurrentValue;
		OnChangeToken = configuration.OnChange(updated => Configuration = updated);
		Dispatcher = new BlazorWebViewDispatcher(GetConfiguration);
	}

	private BrowserLoggerConfiguration GetConfiguration() => Configuration;

	/// <inheritdoc/>
	public ILogger CreateLogger(string categoryName) => Loggers.GetOrAdd(categoryName, source => new BrowserLogger(source, Dispatcher, GetConfiguration));

	/// <inheritdoc/>
	public void Dispose()
	{
		Loggers.Clear();
		OnChangeToken?.Dispose();
		Dispatcher.Dispose();

		GC.SuppressFinalize(this);
	}
}

/// <summary>
/// Implementation of <see cref="ILoggerConfiguration"/> for <see cref="BrowserLogger"/>
/// </summary>
public class BrowserLoggerConfiguration : ILoggerConfiguration
{
	/// <inheritdoc/>
	public LogLevel[] LogLevels { get; set; } = [LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical];

	/// <inheritdoc/>
	public List<string> IgnoredMessages { get; set; } = [];

	/// <inheritdoc/>
	public Func<ILoggerEntry, string>? Formatter { get; set; } = entry =>
	{
		return $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}; Severity={entry.Severity}; Source={entry.Source}" + Environment.NewLine + entry.Message + Environment.NewLine;
	};

	/// <summary>
	/// A collection of CSS styles to apply to messages. Supports up to 5 styles.
	/// </summary>
	/// <remarks>
	/// You must set <see cref="Formatter"/> for this to work. For each item in the list, you will need to add a '%c' to use it in your messages. Example:
	///
	/// <code>
	/// Formatter = entry => $"%c{entry.Source} %c{entry.Message}"
	/// CssStyles = new() { "color:#0ff", "color:#000; font-size:1.5rem" }
	/// </code>
	///
	/// <see href="https://developer.mozilla.org/en-US/docs/Web/API/console#styling_console_output">Documentation</see>
	/// </remarks>
	public List<string>? CssStyles { get; set; }

	/// <summary>
	/// The duration before buffered startup log messages expire and are removed from the collection
	/// </summary>
	/// <remarks>
	/// Log messages recorded before a <see cref="Microsoft.AspNetCore.Components.WebView.Maui.BlazorWebView"/> is ready are buffered via <see cref="MemoryLogger"/> and flushed once initialized. Set to <see cref="TimeSpan.Zero"/> to disable startup buffering.
	/// </remarks>
	public TimeSpan Expiry { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Contains methods to consume <see cref="BrowserLogger"/> in a DI environment
/// </summary>
public static class BrowserLoggerExtensions
{
	/// <summary>
	/// Adds <see cref="BrowserLogger"/> to the service collection with default options
	/// </summary>
	/// <param name="builder">The builder containing the service collection</param>
	/// <exception cref="NotSupportedException">Thrown when <see cref="IJSRuntime"/> is registered as a singleton (Blazor WebAssembly)</exception>
	public static ILoggingBuilder AddBrowserLogger(this ILoggingBuilder builder)
	{
		var descriptor = builder.Services.LastOrDefault(x => x.ServiceType == typeof(IJSRuntime));

		if (descriptor != null && descriptor.Lifetime == ServiceLifetime.Singleton)
			throw new NotSupportedException("AddBrowserLogger in Easy.Log.Writer.Maui.Blazor requires a scoped BlazorWebView IJSRuntime (.NET MAUI Blazor Hybrid). For Blazor WebAssembly applications, use Easy.Log.Writer.Blazor instead.");

		BlazorWebViewDispatcher.EnsureMapperRegistered();

		builder.AddConfiguration();
		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, BrowserLoggerProvider>());

		LoggerProviderOptions.RegisterProviderOptions<BrowserLoggerConfiguration, BrowserLoggerProvider>(builder.Services);
		builder.Services.Configure<BrowserLoggerConfiguration>(x => new BrowserLoggerConfiguration());

		return builder;
	}

	/// <summary>
	/// Adds <see cref="BrowserLogger"/> to the service collection with the provided options
	/// </summary>
	/// <param name="builder">The builder containing the service collection</param>
	/// <param name="configure">The options to use for created loggers</param>
	/// <exception cref="NotSupportedException">Thrown when <see cref="IJSRuntime"/> is registered as a singleton (Blazor WebAssembly)</exception>
	public static ILoggingBuilder AddBrowserLogger(this ILoggingBuilder builder, Action<BrowserLoggerConfiguration> configure)
	{
		var descriptor = builder.Services.LastOrDefault(x => x.ServiceType == typeof(IJSRuntime));

		if (descriptor != null && descriptor.Lifetime == ServiceLifetime.Singleton)
			throw new NotSupportedException("AddBrowserLogger in Easy.Log.Writer.Maui.Blazor requires a scoped BlazorWebView IJSRuntime (.NET MAUI Blazor Hybrid). For Blazor WebAssembly applications, use Easy.Log.Writer.Blazor instead.");

		BlazorWebViewDispatcher.EnsureMapperRegistered();

		builder.AddConfiguration();
		builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, BrowserLoggerProvider>());

		LoggerProviderOptions.RegisterProviderOptions<BrowserLoggerConfiguration, BrowserLoggerProvider>(builder.Services);
		builder.Services.Configure(configure);

		return builder;
	}
}
