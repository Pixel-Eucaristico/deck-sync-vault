using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Widgets;
using Microsoft.Extensions.Options;
using Serilog;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Detects local Macro Deck edits in real time WITHOUT touching the filesystem:
/// subscribes to <see cref="IWidgetApi.WidgetsChanged"/> on the live host context and runs a lightweight
/// background fingerprint poll against <c>macrodeck-mcp/1</c> to catch script, automation, and global variable
/// edits, triggering debounced, loop-suppressed bidirectional LAN mTLS sync automatically.
/// </summary>
public sealed class LanRealtimeSyncWatcher : IDisposable
{
	private readonly LanPeerCredentials _peerCredentials;
	private readonly LanSecurityPolicyStore _securityPolicy;
	private readonly LanSyncCoordinator _coordinator;
	private readonly LanPeerDiscoveryService _discoveryService;
	private readonly LiveMcpDeckApplier _liveMcpApplier;
	private readonly VaultStatusTracker _statusTracker;
	private readonly LanSyncOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	private readonly Lock _stateLock = new();
	private readonly SemaphoreSlim _syncGate = new(1, 1);

	private bool _isWatching;
	private IWidgetApi? _attachedWidgets;
	private CancellationTokenSource? _lifecycleCts;
	private CancellationTokenSource? _debounceCts;
	private DateTimeOffset? _pendingEditDetectedUtc;
	private int _activeRemoteApplies;
	private bool _dirtyWhileSyncing;
	private string? _pendingSpecificPeerId;
	private string? _lastObservedFingerprint;

	public LanRealtimeSyncWatcher(
		LanPeerCredentials peerCredentials,
		LanSecurityPolicyStore securityPolicy,
		LanSyncCoordinator coordinator,
		LanPeerDiscoveryService discoveryService,
		LiveMcpDeckApplier liveMcpApplier,
		VaultStatusTracker statusTracker,
		IOptions<LanSyncOptions> options,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_peerCredentials = peerCredentials ?? throw new ArgumentNullException(nameof(peerCredentials));
		_securityPolicy = securityPolicy ?? throw new ArgumentNullException(nameof(securityPolicy));
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
		_liveMcpApplier = liveMcpApplier ?? throw new ArgumentNullException(nameof(liveMcpApplier));
		_statusTracker = statusTracker ?? throw new ArgumentNullException(nameof(statusTracker));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanRealtimeSyncWatcher>();
	}

	public bool IsWatching
	{
		get
		{
			lock (_stateLock)
			{
				return _isWatching;
			}
		}
	}

	/// <summary>
	/// Attaches the live Macro Deck <see cref="IIntegrationContext"/> so widget, folder, and profile edits
	/// reported via <see cref="IWidgetApi.WidgetsChanged"/> trigger debounced real-time LAN sync immediately.
	/// </summary>
	public void AttachHostContext(IIntegrationContext context)
	{
		ArgumentNullException.ThrowIfNull(context);
		IWidgetApi? previous;
		lock (_stateLock)
		{
			previous = _attachedWidgets;
			_attachedWidgets = context.Widgets;
		}

		if (previous is not null)
		{
			previous.WidgetsChanged -= OnHostWidgetsChanged;
		}

		context.Widgets.WidgetsChanged += OnHostWidgetsChanged;
	}

	/// <summary>
	/// Detaches the previously attached <see cref="IIntegrationContext"/> on plugin shutdown.
	/// </summary>
	public void DetachHostContext()
	{
		IWidgetApi? previous;
		lock (_stateLock)
		{
			previous = _attachedWidgets;
			_attachedWidgets = null;
		}

		if (previous is not null)
		{
			previous.WidgetsChanged -= OnHostWidgetsChanged;
		}
	}

	/// <summary>
	/// Temporarily suppresses local change triggers while an incoming remote sync batch is being applied
	/// live via <c>macrodeck-mcp/1</c>, preventing unnecessary echo work (in addition to AD-7 hash suppression).
	/// </summary>
	public IDisposable BeginRemoteApplySuppression()
	{
		lock (_stateLock)
		{
			_activeRemoteApplies++;
		}

		return new SuppressionScope(this);
	}

	public void Start() => Start(CancellationToken.None);

	public void Start(CancellationToken hostStoppingToken)
	{
		CancellationToken lifecycleToken;
		lock (_stateLock)
		{
			if (_isWatching)
			{
				return;
			}

			_lifecycleCts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken);
			lifecycleToken = _lifecycleCts.Token;
			_lastObservedFingerprint = null;
			_isWatching = true;
		}

		_discoveryService.PeerDiscovered += OnPeerDiscovered;

		_ = Task.Run(() => RunStatePollLoopAsync(lifecycleToken), CancellationToken.None);

		_logger.Information(
			"Started API-based real-time LAN sync watcher (debounce={DebounceMs}ms, poll={PollMs}ms).",
			(int)_options.RealtimeDebounceDelay.TotalMilliseconds,
			(int)_options.RealtimePollInterval.TotalMilliseconds);
	}

	public void Stop()
	{
		CancellationTokenSource? lifecycleCts;
		CancellationTokenSource? debounceCts;

		lock (_stateLock)
		{
			lifecycleCts = _lifecycleCts;
			debounceCts = _debounceCts;
			_isWatching = false;
			_lifecycleCts = null;
			_debounceCts = null;
			_pendingEditDetectedUtc = null;
			_dirtyWhileSyncing = false;
			_pendingSpecificPeerId = null;
			_lastObservedFingerprint = null;
		}

		_discoveryService.PeerDiscovered -= OnPeerDiscovered;

		try
		{
			debounceCts?.Cancel();
			lifecycleCts?.Cancel();
		}
		catch (ObjectDisposedException)
		{
		}

		debounceCts?.Dispose();
		lifecycleCts?.Dispose();
	}

	/// <summary>
	/// Explicitly triggers a debounced real-time sync (for example after a paired peer reconnects or config reloads).
	/// </summary>
	public void ScheduleSync(string reason, string? specificPeerId = null)
	{
		if (!_securityPolicy.RealtimeAutoSyncEnabled || !_peerCredentials.IsConfigured || !_liveMcpApplier.IsConfigured)
		{
			return;
		}

		CancellationToken lifecycleToken;
		CancellationToken debounceToken;
		var debounceDelay = _options.RealtimeDebounceDelay > TimeSpan.Zero
			? _options.RealtimeDebounceDelay
			: TimeSpan.FromMilliseconds(150);

		lock (_stateLock)
		{
			if (!_isWatching || _lifecycleCts is null || _lifecycleCts.IsCancellationRequested)
			{
				return;
			}

			lifecycleToken = _lifecycleCts.Token;
			_pendingEditDetectedUtc ??= _timeProvider.GetUtcNow().ToUniversalTime();

			if (specificPeerId is null)
			{
				_pendingSpecificPeerId = null;
			}
			else if (_pendingSpecificPeerId is null && _debounceCts is null)
			{
				_pendingSpecificPeerId = specificPeerId;
			}
			else if (!string.Equals(_pendingSpecificPeerId, specificPeerId, StringComparison.OrdinalIgnoreCase))
			{
				_pendingSpecificPeerId = null;
			}

			if (_syncGate.CurrentCount == 0)
			{
				_dirtyWhileSyncing = true;
				return;
			}

			_debounceCts?.Cancel();
			_debounceCts?.Dispose();
			_debounceCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken);
			debounceToken = _debounceCts.Token;
		}

		_ = Task.Run(() => RunDebouncedSyncAsync(reason, debounceDelay, debounceToken), CancellationToken.None);
	}

	private void OnHostWidgetsChanged(object? sender, EventArgs e)
	{
		if (!_securityPolicy.RealtimeAutoSyncEnabled || !_peerCredentials.IsConfigured || !_liveMcpApplier.IsConfigured)
		{
			return;
		}

		lock (_stateLock)
		{
			if (!_isWatching || _activeRemoteApplies > 0)
			{
				return;
			}
		}

		ScheduleSync("host-widgets-changed");
	}

	private void OnPeerDiscovered(DiscoveredLanPeer discovered)
	{
		if (!_securityPolicy.RealtimeAutoSyncEnabled)
		{
			return;
		}

		var paired = _peerCredentials.Peers.FirstOrDefault(p =>
			string.Equals(p.PinnedCertificateSha256, discovered.FingerprintSha256, StringComparison.OrdinalIgnoreCase));
		if (paired is null)
		{
			return;
		}

		_logger.Information("Paired LAN peer {PeerId} came online at {Endpoint}; scheduling automatic bidirectional sync.", paired.PeerId, discovered.EndpointDisplay);
		ScheduleSync($"peer-online:{paired.PeerId}", paired.PeerId);
	}

	private async Task RunStatePollLoopAsync(CancellationToken cancellationToken)
	{
		var interval = _options.RealtimePollInterval > TimeSpan.Zero
			? _options.RealtimePollInterval
			: TimeSpan.FromSeconds(5);

		using var timer = new PeriodicTimer(interval);
		try
		{
			// Capture initial baseline fingerprint once if already configured so we do not spuriously push on start.
			await PollFingerprintOnceAsync(initializeOnly: true, cancellationToken).ConfigureAwait(false);

			while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
			{
				await PollFingerprintOnceAsync(initializeOnly: false, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
	}

	private async Task PollFingerprintOnceAsync(bool initializeOnly, CancellationToken cancellationToken)
	{
		if (!_securityPolicy.RealtimeAutoSyncEnabled || !_peerCredentials.IsConfigured || !_liveMcpApplier.IsConfigured)
		{
			return;
		}

		lock (_stateLock)
		{
			if (!_isWatching || _activeRemoteApplies > 0)
			{
				return;
			}
		}

		if (_syncGate.CurrentCount == 0)
		{
			return;
		}

		var fingerprint = await _liveMcpApplier.ComputeLiveStateFingerprintAsync(cancellationToken).ConfigureAwait(false);
		if (fingerprint is null)
		{
			return;
		}

		var shouldSchedule = false;
		lock (_stateLock)
		{
			if (!_isWatching || _activeRemoteApplies > 0)
			{
				return;
			}

			if (_lastObservedFingerprint is null)
			{
				_lastObservedFingerprint = fingerprint;
			}
			else if (!string.Equals(_lastObservedFingerprint, fingerprint, StringComparison.Ordinal))
			{
				_lastObservedFingerprint = fingerprint;
				shouldSchedule = !initializeOnly;
			}
		}

		if (shouldSchedule)
		{
			ScheduleSync("live-state-changed");
		}
	}

	private async Task RunDebouncedSyncAsync(string reason, TimeSpan delay, CancellationToken debounceToken)
	{
		try
		{
			await Task.Delay(delay, debounceToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			return;
		}

		CancellationToken lifecycleToken;
		lock (_stateLock)
		{
			if (!_isWatching || _lifecycleCts is null || _lifecycleCts.IsCancellationRequested)
			{
				return;
			}

			lifecycleToken = _lifecycleCts.Token;
		}

		if (!await _syncGate.WaitAsync(0, lifecycleToken).ConfigureAwait(false))
		{
			lock (_stateLock)
			{
				_dirtyWhileSyncing = true;
			}

			return;
		}

		try
		{
			while (!lifecycleToken.IsCancellationRequested)
			{
				DateTimeOffset editDetectedUtc;
				string? targetPeerId;
				lock (_stateLock)
				{
					_dirtyWhileSyncing = false;
					editDetectedUtc = _pendingEditDetectedUtc ?? _timeProvider.GetUtcNow().ToUniversalTime();
					_pendingEditDetectedUtc = null;
					targetPeerId = _pendingSpecificPeerId;
					_pendingSpecificPeerId = null;
				}

				if (!_securityPolicy.RealtimeAutoSyncEnabled || !_peerCredentials.IsConfigured || !_liveMcpApplier.IsConfigured)
				{
					break;
				}

				await ExecuteAutoSyncOnceAsync(reason, targetPeerId, editDetectedUtc, lifecycleToken).ConfigureAwait(false);

				// Refresh baseline fingerprint after sync so post-sync state does not re-trigger the poller.
				var postSyncFingerprint = await _liveMcpApplier.ComputeLiveStateFingerprintAsync(lifecycleToken).ConfigureAwait(false);
				if (postSyncFingerprint is not null)
				{
					lock (_stateLock)
					{
						_lastObservedFingerprint = postSyncFingerprint;
					}
				}

				bool needsAnotherPass;
				lock (_stateLock)
				{
					needsAnotherPass = _dirtyWhileSyncing;
				}

				if (!needsAnotherPass)
				{
					break;
				}

				try
				{
					await Task.Delay(delay, lifecycleToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}
			}
		}
		finally
		{
			_syncGate.Release();
		}
	}

	private async Task ExecuteAutoSyncOnceAsync(
		string reason,
		string? targetPeerId,
		DateTimeOffset editDetectedUtc,
		CancellationToken cancellationToken)
	{
		try
		{
			var outcome = await _coordinator
				.PushSyncToAllPeersAsync(targetPeerId, editDetectedUtc, cancellationToken)
				.ConfigureAwait(false);

			if (!outcome.SuppressedAsLoop)
			{
				_statusTracker.RecordLanSyncCompleted(outcome.DurationMs, outcome.AckStatus);
				_logger.Information(
					"Automatic real-time LAN sync completed ({Reason}): status={AckStatus} sent={Applied} pulled={Pulled} conflicts={Conflicts} duration={DurationMs:F0}ms live={Live}.",
					reason,
					outcome.AckStatus,
					outcome.AppliedCount,
					outcome.PulledCount,
					outcome.ConflictCount,
					outcome.DurationMs,
					outcome.AppliedLive);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (LanPeerTransportException ex) when (ex.ErrorCode is "not-configured" or "unreachable" or "timeout")
		{
			_logger.Debug("Automatic real-time LAN sync deferred ({Reason}, {ErrorCode}).", reason, ex.ErrorCode);
		}
		catch (HostApiNotConfiguredException)
		{
			_logger.Debug("Automatic real-time LAN sync skipped because local Macro Deck API is not configured.");
		}
		catch (HostApiUnavailableException ex)
		{
			_logger.Debug("Automatic real-time LAN sync deferred because local Macro Deck API is temporarily unavailable ({Message}).", ex.Message);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			_logger.Warning("Automatic real-time LAN sync failed ({Reason}, {ErrorType}: {Message}).", reason, ex.GetType().Name, ex.Message);
		}
	}

	private void EndRemoteApplySuppression()
	{
		lock (_stateLock)
		{
			if (_activeRemoteApplies > 0)
			{
				_activeRemoteApplies--;
			}

			if (_activeRemoteApplies == 0)
			{
				// Reset fingerprint baseline so the remote changes we just applied aren't mistaken for local edits.
				_lastObservedFingerprint = null;
			}
		}
	}

	public void Dispose()
	{
		DetachHostContext();
		Stop();
		_syncGate.Dispose();
	}

	private sealed class SuppressionScope(LanRealtimeSyncWatcher owner) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
			{
				owner.EndRemoteApplySuppression();
			}
		}
	}
}
