using Easy_Logger.Interfaces;
using Easy_Logger.Providers;
using Microsoft.AspNetCore.Components.WebView.Maui;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Easy_Logger.Services;

/// <summary>
/// Tracks active <see cref="BlazorWebView"/> instances and dispatches log entries to their scoped <see cref="IJSRuntime"/> instances
/// </summary>
internal sealed class BlazorWebViewDispatcher : IDisposable
{
	private static readonly ConcurrentDictionary<int, TrackedWebView> TrackedWebViews = new();
	private static Func<BrowserLoggerConfiguration> SharedConfiguration = static () => new BrowserLoggerConfiguration();
	private static BlazorWebViewDispatcher? SharedDispatcher;
	private static event Action? WebViewReady;

	private static readonly Lock SharedLock = new();
	private static int MapperRegistered;
	private int Disposed;

	private readonly Func<BrowserLoggerConfiguration> Configuration;
	private readonly CancellationTokenSource DisposalTokenSource = new();
	private readonly Channel<QueuedLogItem?> Queue = Channel.CreateUnbounded<QueuedLogItem?>(new UnboundedChannelOptions
	{
		SingleReader = true
	});

	/// <summary>
	/// Initializes a new instance of <see cref="BlazorWebViewDispatcher"/>
	/// </summary>
	/// <param name="configuration">A function to return the current logger configuration</param>
	internal BlazorWebViewDispatcher(Func<BrowserLoggerConfiguration> configuration)
	{
		Configuration = configuration;

		EnsureMapperRegistered();

		WebViewReady += SignalFlush;

		_ = ProcessQueueAsync();
	}

	/// <summary>
	/// Stores buffered log entries while no <see cref="BlazorWebView"/> JavaScript runtime is ready
	/// </summary>
	internal ConcurrentDictionary<Guid, ILoggerEntry> MemoryLog { get; } = new();

	/// <summary>
	/// Indicates whether at least one <see cref="BlazorWebView"/> has an initialized JavaScript runtime
	/// </summary>
	internal bool HasReadyWebView
	{
		get
		{
			foreach (var pair in TrackedWebViews)
				if (pair.Value.IsAliveAndReady)
					return true;

			return false;
		}
	}

	/// <summary>
	/// Registers the <see cref="BlazorWebViewHandler.BlazorWebViewMapper"/> callback once per process
	/// </summary>
	internal static void EnsureMapperRegistered()
	{
		if (Interlocked.Exchange(ref MapperRegistered, 1) != 0)
			return;

		BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping(nameof(IBlazorWebView.HostPage), OnHostPageMapped);
	}

	/// <summary>
	/// Returns the shared process-wide dispatcher used by standalone <see cref="Loggers.BrowserLogger"/> instances
	/// </summary>
	/// <param name="configuration">A function to return the current logger configuration</param>
	internal static BlazorWebViewDispatcher GetSharedDispatcher(Func<BrowserLoggerConfiguration> configuration)
	{
		SharedConfiguration = configuration;

		if (SharedDispatcher == null)
			lock (SharedLock)
				SharedDispatcher ??= new BlazorWebViewDispatcher(() => SharedConfiguration());

		return SharedDispatcher;
	}

	/// <summary>
	/// Enqueues a log entry for asynchronous delivery to all active <see cref="BlazorWebView"/> instances
	/// </summary>
	/// <param name="entry">The log entry to dispatch</param>
	/// <param name="configuration">The configuration snapshot captured when the log entry was recorded</param>
	internal void Enqueue(ILoggerEntry entry, BrowserLoggerConfiguration configuration)
	{
		if (Volatile.Read(ref Disposed) != 0)
			return;

		_ = Queue.Writer.TryWrite(new QueuedLogItem(entry, configuration));
	}

	/// <summary>
	/// Signals the dispatcher loop to flush buffered entries from <see cref="MemoryLog"/>
	/// </summary>
	internal void SignalFlush()
	{
		if (Volatile.Read(ref Disposed) != 0)
			return;

		_ = Queue.Writer.TryWrite(null);
	}

	/// <inheritdoc/>
	public void Dispose()
	{
		if (Interlocked.Exchange(ref Disposed, 1) != 0)
			return;

		WebViewReady -= SignalFlush;

		_ = Queue.Writer.TryComplete();

		DisposalTokenSource.Cancel();
		DisposalTokenSource.Dispose();
		MemoryLog.Clear();
	}

	private static void OnHostPageMapped(IBlazorWebViewHandler handler, IBlazorWebView view)
	{
		if (view is not BlazorWebView webView)
			return;

		PruneCollectedWebViews();

		var id = RuntimeHelpers.GetHashCode(webView);
		var tracked = TrackedWebViews.GetOrAdd(id, _ => new TrackedWebView(id, webView));

		tracked.EnsureAttached(webView);
	}

	private static void PruneCollectedWebViews()
	{
		foreach (var pair in TrackedWebViews)
			if (pair.Value.TryGetWebView(out _) == false)
				_ = TrackedWebViews.TryRemove(pair.Key, out _);
	}

	private static void RemoveTrackedWebView(int id)
	{
		_ = TrackedWebViews.TryRemove(id, out _);
	}

	private static void NotifyWebViewReady()
	{
		WebViewReady?.Invoke();
	}

	private async Task ProcessQueueAsync()
	{
		var token = DisposalTokenSource.Token;

		try
		{
			await foreach (var item in Queue.Reader.ReadAllAsync(token))
			{
				await FlushMemoryLogAsync(token);

				if (item == null)
					continue;

				var (entry, current) = item.Value;
				var delivered = await BroadcastEntryAsync(entry, current, token);

				if (delivered == false && current.Expiry > TimeSpan.Zero)
					_ = MemoryLog.TryAdd(Guid.NewGuid(), entry);
			}
		}
		catch (OperationCanceledException) { }
	}

	private async Task FlushMemoryLogAsync(CancellationToken cancellationToken)
	{
		if (MemoryLog.IsEmpty || HasReadyWebView == false)
			return;

		var current = Configuration();
		var expired = DateTime.Now.Add(current.Expiry.Negate());

		foreach (var item in MemoryLog.OrderBy(x => x.Value.Timestamp))
		{
			if (cancellationToken.IsCancellationRequested)
				return;

			if (MemoryLog.TryRemove(item.Key, out var entry) == false)
				continue;

			if (current.Expiry <= TimeSpan.Zero || expired > entry.Timestamp)
				continue;

			var delivered = await BroadcastEntryAsync(entry, current, cancellationToken);

			if (delivered == false)
			{
				MemoryLog.TryAdd(item.Key, entry);
				return;
			}
		}
	}

	private static async Task<bool> BroadcastEntryAsync(ILoggerEntry entry, BrowserLoggerConfiguration configuration, CancellationToken cancellationToken)
	{
		var message = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}; Severity={entry.Severity}; Source={entry.Source}" + 
			Environment.NewLine + 
			entry.Message;

		try
		{
			if (configuration.Formatter != null)
				message = configuration.Formatter.Invoke(entry);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
		catch (Exception e)
		{
			message = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}; Severity={entry.Severity}; Source={entry.Source}" +
				Environment.NewLine +
				$"Failed to format log entry due to exception {e.GetType().Name} at {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}." +
				Environment.NewLine +
				message;
		}

		var method = entry.Severity switch
		{
			LogLevel.Critical or LogLevel.Error => "console.error",
			LogLevel.Warning => "console.warn",
			LogLevel.Information => "console.info",
			LogLevel.Debug => "console.debug",
			LogLevel.Trace => "console.trace",
			_ => "console.log"
		};

		var targets = new List<TrackedWebView>();
		var css = configuration.CssStyles;

		foreach (var pair in TrackedWebViews)
			if (pair.Value.IsAliveAndReady)
				targets.Add(pair.Value);

		if (targets.Count == 0)
			return false;

		var tasks = new Task<bool>[targets.Count];

		for (var i = 0; i < targets.Count; i++)
			tasks[i] = targets[i].InvokeConsoleAsync(method, message, css, cancellationToken);

		var results = await Task.WhenAll(tasks);
		return results.Any(x => x);
	}

	private static async Task<bool> TryInvokeJsAsync(BlazorWebView webView, Func<IJSRuntime, CancellationToken, Task<bool>> action, CancellationToken token)
	{
		if (token.IsCancellationRequested || webView.Handler == null)
			return false;

		var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		try
		{
			var dispatched = await webView.TryDispatchAsync(provider =>
			{
				_ = ExecuteJsAsync(provider, action, completion, token);
			});

			if (dispatched == false)
				return false;

			return await completion.Task;
		}
		catch
		{
			return false;
		}
	}

	private static async Task ExecuteJsAsync(IServiceProvider provider, Func<IJSRuntime, CancellationToken, Task<bool>> action, TaskCompletionSource<bool> completion, CancellationToken token)
	{
		try
		{
			var jsRuntime = provider.GetService<IJSRuntime>();

			if (jsRuntime == null)
			{
				_ = completion.TrySetResult(false);
				return;
			}

			using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
			timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(250));

			var result = await action(jsRuntime, timeoutSource.Token);
			_ = completion.TrySetResult(result);
		}
		catch
		{
			_ = completion.TrySetResult(false);
		}
	}

	private sealed class TrackedWebView
	{
		private readonly int Id;
		private readonly WeakReference<BlazorWebView> Reference;
		private int Attached;
		private int Probing;
		private volatile bool Ready;

		internal TrackedWebView(int id, BlazorWebView webView)
		{
			Id = id;
			Reference = new WeakReference<BlazorWebView>(webView);
		}

		internal bool IsAliveAndReady => Ready && TryGetWebView(out var webView) && webView.Handler != null;

		internal bool TryGetWebView(out BlazorWebView webView)
		{
			if (Reference.TryGetTarget(out var target) && target != null)
			{
				webView = target;
				return true;
			}
			else
			{
				webView = null!;
				return false;
			}
		}

		internal void EnsureAttached(BlazorWebView webView)
		{
			if (Interlocked.CompareExchange(ref Attached, 1, 0) == 0)
				webView.HandlerChanged += OnHandlerChanged;

			StartReadinessProbe();
		}

		internal async Task<bool> InvokeConsoleAsync(string method, string message, List<string>? css, CancellationToken cancellationToken)
		{
			if (TryGetWebView(out var webView) == false || webView.Handler == null)
			{
				Ready = false;
				RemoveTrackedWebView(Id);
				return false;
			}

			var succeeded = await TryInvokeJsAsync(webView, (jsRuntime, token) => InvokeConsoleMethodAsync(jsRuntime, method, message, css, token), cancellationToken);

			if (succeeded == false && cancellationToken.IsCancellationRequested == false)
			{
				Ready = false;

				if (webView.Handler == null)
					RemoveTrackedWebView(Id);
				else
					StartReadinessProbe();
			}

			return succeeded;
		}

		private static async Task<bool> InvokeConsoleMethodAsync(IJSRuntime jsRuntime, string method, string message, List<string>? css, CancellationToken token)
		{
			try
			{
				if (css == null || css.Count == 0)
					await jsRuntime.InvokeVoidAsync(method, token, message);
				else if (css.Count == 1)
					await jsRuntime.InvokeVoidAsync(method, token, message, css[0]);
				else if (css.Count == 2)
					await jsRuntime.InvokeVoidAsync(method, token, message, css[0], css[1]);
				else if (css.Count == 3)
					await jsRuntime.InvokeVoidAsync(method, token, message, css[0], css[1], css[2]);
				else if (css.Count == 4)
					await jsRuntime.InvokeVoidAsync(method, token, message, css[0], css[1], css[2], css[3]);
				else
					await jsRuntime.InvokeVoidAsync(method, token, message, css[0], css[1], css[2], css[3], css[4]);

				return true;
			}
			catch
			{
				return false;
			}
		}

		private static async Task<bool> CanDispatchAsync(BlazorWebView webView)
		{
			try
			{
				return await webView.TryDispatchAsync(static _ => { });
			}
			catch
			{
				return false;
			}
		}

		private void StartReadinessProbe()
		{
			if (Ready || Interlocked.CompareExchange(ref Probing, 1, 0) != 0)
				return;

			_ = ProbeReadinessAsync();
		}

		private async Task ProbeReadinessAsync()
		{
			var clearedProbing = false;

			try
			{
				var delay = 50;

				while (TryGetWebView(out var webView) && webView.Handler != null)
				{
					await Task.Delay(delay);

					if (await CanDispatchAsync(webView))
					{
						Ready = true;
						clearedProbing = true;

						Interlocked.Exchange(ref Probing, 0);
						NotifyWebViewReady();

						return;
					}

					if (delay < 250)
						delay += 50;
				}
			}
			finally
			{
				if (clearedProbing == false)
					Interlocked.Exchange(ref Probing, 0);
			}
		}

		private void OnHandlerChanged(object? sender, EventArgs e)
		{
			if (sender is not BlazorWebView webView || webView.Handler != null)
				return;

			webView.HandlerChanged -= OnHandlerChanged;

			Ready = false;

			Interlocked.Exchange(ref Attached, 0);
			RemoveTrackedWebView(Id);
		}
	}

	private readonly record struct QueuedLogItem(ILoggerEntry Entry, BrowserLoggerConfiguration Configuration);
}
