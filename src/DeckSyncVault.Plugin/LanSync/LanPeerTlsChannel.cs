using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Serilog;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Thrown when a LAN peer sync transport operation fails due to certificate pinning rejection,
/// missing peer configuration, timeout, or network failure (INV-6).
/// </summary>
public sealed class LanPeerTransportException : Exception
{
	public LanPeerTransportException(string errorCode, string message)
		: base(message)
	{
		ErrorCode = errorCode;
	}

	public LanPeerTransportException(string errorCode, string message, Exception innerException)
		: base(message, innerException)
	{
		ErrorCode = errorCode;
	}

	public string ErrorCode { get; }
}

/// <summary>
/// Dedicated mutual-TLS TCP listener and client over .NET BCL <see cref="SslStream"/> enforcing
/// constant-time SHA-256 certificate pinning on both ends without touching <c>ASPNETCORE_URLS</c> (AD-2, INV-6).
/// </summary>
public sealed class LanPeerTlsChannel : IDisposable
{
	private readonly PeerIdentityStore _identityStore;
	private readonly LanPeerCredentials _peerCredentials;
	private readonly LanSyncOptions _options;
	private readonly ILogger _logger;
	private readonly LanSecurityPolicyStore? _securityPolicy;
	private readonly Lock _listenerLock = new();

	private TcpListener? _listener;
	private CancellationTokenSource? _listenerCts;
	private Task? _acceptLoopTask;

	public LanPeerTlsChannel(
		PeerIdentityStore identityStore,
		LanPeerCredentials peerCredentials,
		IOptions<LanSyncOptions> options,
		ILogger logger,
		LanSecurityPolicyStore? securityPolicy = null)
	{
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_peerCredentials = peerCredentials ?? throw new ArgumentNullException(nameof(peerCredentials));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanPeerTlsChannel>();
		_securityPolicy = securityPolicy;
	}

	/// <summary>
	/// Actual TCP port currently bound by this channel's mTLS listener (or 0 when stopped).
	/// </summary>
	public int BoundPort
	{
		get
		{
			lock (_listenerLock)
			{
				return _listener?.LocalEndpoint is IPEndPoint ep ? ep.Port : 0;
			}
		}
	}

	/// <summary>
	/// Starts the dedicated mTLS TCP listener on <see cref="LanSyncOptions.ListenAddress"/> and
	/// <see cref="LanSyncOptions.ListenPort"/>, invoking <paramref name="onMessageAsync"/> ONLY for
	/// mutually authenticated peers matching the pinned SHA-256 certificate fingerprint (INV-6).
	/// </summary>
	public void StartListener(
		Func<LanSyncMessage, CancellationToken, Task<LanSyncMessage>> onMessageAsync,
		CancellationToken hostStoppingToken = default)
	{
		ArgumentNullException.ThrowIfNull(onMessageAsync);

		lock (_listenerLock)
		{
			if (_listener is not null)
			{
				return;
			}

			var listener = new TcpListener(_options.ListenAddress, _options.ListenPort);
			listener.Start();

			_listener = listener;
			_listenerCts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken);
			var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
			_acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, onMessageAsync, _listenerCts.Token), CancellationToken.None);

			_logger.Information(
				"Started dedicated mutual-TLS LAN sync listener on {Address}:{Port} (peer={PeerId}).",
				_options.ListenAddress,
				boundPort,
				_identityStore.PeerId);
		}
	}

	public async Task StopListenerAsync()
	{
		TcpListener? listener;
		CancellationTokenSource? cts;
		Task? loopTask;

		lock (_listenerLock)
		{
			listener = _listener;
			cts = _listenerCts;
			loopTask = _acceptLoopTask;
			_listener = null;
			_listenerCts = null;
			_acceptLoopTask = null;
		}

		if (cts is not null)
		{
			await cts.CancelAsync().ConfigureAwait(false);
		}

		listener?.Stop();

		if (loopTask is not null)
		{
			try
			{
				await loopTask.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
			}
		}

		cts?.Dispose();
	}

	/// <summary>
	/// Connects to the currently paired peer over mutual TLS, validates its pinned SHA-256 certificate fingerprint,
	/// sends <paramref name="request"/>, and returns the authenticated response message.
	/// </summary>
	public Task<LanSyncMessage> SendAsync(LanSyncMessage request, CancellationToken cancellationToken = default)
	{
		var peer = _peerCredentials.Current
			?? throw new LanPeerTransportException("not-configured", "No paired LAN peer is configured.");
		return SendAsync(peer, request, cancellationToken);
	}

	/// <summary>
	/// Connects to <paramref name="peer"/> over mutual TLS, validates its pinned SHA-256 certificate fingerprint,
	/// sends <paramref name="request"/>, and returns the authenticated response message.
	/// </summary>
	public async Task<LanSyncMessage> SendAsync(
		LanPeerConfigSnapshot peer,
		LanSyncMessage request,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(peer);
		ArgumentNullException.ThrowIfNull(request);

		if (_securityPolicy?.IsBlocked(peer.PinnedCertificateSha256) == true)
		{
			throw new LanPeerTransportException(
				"peer-blocked",
				$"LAN peer '{peer.PeerId}' is blocked by the local LAN security policy.");
		}

		using var tcpClient = new TcpClient();
		using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		connectCts.CancelAfter(_options.ConnectTimeout);

		try
		{
			await tcpClient.ConnectAsync(peer.PeerHost, peer.PeerPort, connectCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			throw new LanPeerTransportException("timeout", $"Timed out connecting to LAN peer '{peer.EndpointDisplay}'.", ex);
		}
		catch (SocketException ex)
		{
			throw new LanPeerTransportException("unreachable", $"Could not reach LAN peer '{peer.EndpointDisplay}'.", ex);
		}

		await using var sslStream = new SslStream(
			tcpClient.GetStream(),
			leaveInnerStreamOpen: false,
			userCertificateValidationCallback: (_, cert, _, _) => ValidatePinnedCertificate(peer.PinnedCertificateSha256, cert));

		using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		ioCts.CancelAfter(_options.IoTimeout);

		try
		{
			var clientAuthOptions = new SslClientAuthenticationOptions
			{
				TargetHost = peer.PeerHost,
				EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
				ClientCertificates = new X509CertificateCollection { _identityStore.Certificate },
				LocalCertificateSelectionCallback = (_, _, _, _, _) => _identityStore.Certificate,
				CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
			};

			await sslStream.AuthenticateAsClientAsync(clientAuthOptions, ioCts.Token).ConfigureAwait(false);
		}
		catch (AuthenticationException ex)
		{
			throw new LanPeerTransportException(
				"peer-auth-failed",
				$"Mutual-TLS certificate pinning failed for peer '{peer.PeerId}' (INV-6).",
				ex);
		}
		catch (IOException ex)
		{
			throw new LanPeerTransportException(
				"peer-auth-failed",
				$"LAN peer '{peer.PeerId}' closed the connection during mutual-TLS handshake (INV-6).",
				ex);
		}

		try
		{
			await LanSyncFraming.WriteMessageAsync(sslStream, request, _options.MaxMessageBytes, ioCts.Token).ConfigureAwait(false);
			return await LanSyncFraming.ReadMessageAsync(sslStream, _options.MaxMessageBytes, ioCts.Token).ConfigureAwait(false);
		}
		catch (Exception ex) when (IsPeerCertificateRejection(ex))
		{
			throw new LanPeerTransportException(
				"peer-auth-failed",
				$"LAN peer '{peer.PeerId}' rejected the mutual-TLS client certificate (INV-6).",
				ex);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			throw new LanPeerTransportException("timeout", $"Timed out waiting for response from LAN peer '{peer.PeerId}'.", ex);
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException)
		{
			throw new LanPeerTransportException("protocol-error", $"LAN sync exchange failed with peer '{peer.PeerId}'.", ex);
		}
	}

	private static bool IsPeerCertificateRejection(Exception ex) =>
		ex is AuthenticationException
		|| ex is EndOfStreamException
		|| ex.InnerException is AuthenticationException
		|| ex.InnerException is System.ComponentModel.Win32Exception
		|| ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted };

	private async Task AcceptLoopAsync(
		TcpListener listener,
		Func<LanSyncMessage, CancellationToken, Task<LanSyncMessage>> onMessageAsync,
		CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			TcpClient client;
			try
			{
				client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (ObjectDisposedException)
			{
				break;
			}
			catch (SocketException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}

			_ = Task.Run(() => HandleIncomingClientAsync(client, onMessageAsync, cancellationToken), CancellationToken.None);
		}
	}

	private async Task HandleIncomingClientAsync(
		TcpClient client,
		Func<LanSyncMessage, CancellationToken, Task<LanSyncMessage>> onMessageAsync,
		CancellationToken cancellationToken)
	{
		using (client)
		{
			var allowedPeers = _peerCredentials.Peers;
			if (allowedPeers.Count == 0)
			{
				_logger.Warning("Rejected incoming LAN sync connection because no peers are paired (INV-6).");
				return;
			}

			await using var sslStream = new SslStream(
				client.GetStream(),
				leaveInnerStreamOpen: false,
				userCertificateValidationCallback: (_, cert, _, _) => ValidateAnyPinnedCertificate(allowedPeers, _securityPolicy, cert));

			using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			ioCts.CancelAfter(_options.IoTimeout);

			try
			{
				var serverAuthOptions = new SslServerAuthenticationOptions
				{
					ServerCertificateContext = SslStreamCertificateContext.Create(
						_identityStore.Certificate,
						additionalCertificates: null,
						offline: true),
					ClientCertificateRequired = true,
					EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
					CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
				};

				await sslStream.AuthenticateAsServerAsync(serverAuthOptions, ioCts.Token).ConfigureAwait(false);

				if (!sslStream.IsMutuallyAuthenticated)
				{
					_logger.Warning("Rejected LAN sync connection that was not mutually authenticated (INV-6).");
					return;
				}
			}
			catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException)
			{
				_logger.Warning("Rejected unauthenticated or unpinned LAN sync connection ({ErrorType}).", ex.GetType().Name);
				return;
			}

			try
			{
				var incoming = await LanSyncFraming.ReadMessageAsync(sslStream, _options.MaxMessageBytes, ioCts.Token)
					.ConfigureAwait(false);

				LanSyncMessage reply;
				if (string.Equals(incoming.MessageType, LanSyncMessage.TypePing, StringComparison.Ordinal))
				{
					reply = new LanSyncMessage(
						LanSyncMessage.CurrentProtocolVersion,
						LanSyncMessage.TypePong,
						incoming.BatchId,
						_identityStore.PeerId,
						incoming.OriginPlatform,
						AckStatus: "ok",
						PeerAckUtc: DateTimeOffset.UtcNow);
				}
				else
				{
					reply = await onMessageAsync(incoming, ioCts.Token).ConfigureAwait(false);
				}

				await LanSyncFraming.WriteMessageAsync(sslStream, reply, _options.MaxMessageBytes, ioCts.Token)
					.ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
			{
				_logger.Warning("Failed handling incoming LAN sync message ({ErrorType}).", ex.GetType().Name);
			}
		}
	}

	private static bool ValidateAnyPinnedCertificate(
		IReadOnlyList<LanPeerConfigSnapshot> allowedPeers,
		LanSecurityPolicyStore? securityPolicy,
		X509Certificate? cert)
	{
		if (cert is null || allowedPeers.Count == 0)
		{
			return false;
		}

		if (cert is X509Certificate2 cert2)
		{
			return IsAllowedAndNotBlocked(allowedPeers, securityPolicy, cert2);
		}

		using var converted = new X509Certificate2(cert);
		return IsAllowedAndNotBlocked(allowedPeers, securityPolicy, converted);
	}

	private static bool IsAllowedAndNotBlocked(
		IReadOnlyList<LanPeerConfigSnapshot> allowedPeers,
		LanSecurityPolicyStore? securityPolicy,
		X509Certificate2 cert)
	{
		if (securityPolicy is not null && securityPolicy.IsBlocked(PeerIdentityStore.ComputeSha256Fingerprint(cert)))
		{
			return false;
		}

		return MatchesAnyPeer(allowedPeers, cert);
	}

	private static bool MatchesAnyPeer(IReadOnlyList<LanPeerConfigSnapshot> allowedPeers, X509Certificate2 cert)
	{
		var matched = false;
		for (var i = 0; i < allowedPeers.Count; i++)
		{
			if (PeerIdentityStore.FingerprintsMatch(allowedPeers[i].PinnedCertificateSha256, cert))
			{
				matched = true;
			}
		}

		return matched;
	}

	private static bool ValidatePinnedCertificate(string expectedSha256Hex, X509Certificate? cert)
	{
		if (cert is null)
		{
			return false;
		}

		if (cert is X509Certificate2 cert2)
		{
			return PeerIdentityStore.FingerprintsMatch(expectedSha256Hex, cert2);
		}

		using var converted = new X509Certificate2(cert);
		return PeerIdentityStore.FingerprintsMatch(expectedSha256Hex, converted);
	}

	public void Dispose()
	{
		_listenerCts?.Cancel();
		_listener?.Stop();
		_listenerCts?.Dispose();
		_listener = null;
		_listenerCts = null;
		_acceptLoopTask = null;
	}
}
