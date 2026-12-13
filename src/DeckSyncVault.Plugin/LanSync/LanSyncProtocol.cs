using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Wire message exchanged over the mutual-TLS LAN peer channel (OQ-2, AD-2).
/// </summary>
public sealed record LanSyncMessage(
	int ProtocolVersion,
	string MessageType,
	string BatchId,
	string OriginPeerId,
	string OriginPlatform,
	string? HostSchemaVersion = null,
	string? ManifestSha256 = null,
	DateTimeOffset? SentAtUtc = null,
	string? CompressedSnapshotPayloadBase64 = null,
	string? AckStatus = null,
	int ConflictCount = 0,
	int AppliedCount = 0,
	DateTimeOffset? PeerAckUtc = null,
	string? Detail = null)
{
	public const int CurrentProtocolVersion = 1;
	public const string TypeSyncBatch = "sync-batch";
	public const string TypeSyncAck = "sync-ack";
	public const string TypePing = "ping";
	public const string TypePong = "pong";
	public const string TypeError = "error";
}

/// <summary>
/// 4-byte big-endian length-prefixed UTF-8 JSON framing over mTLS <see cref="Stream"/> with strict payload bounds.
/// </summary>
public static class LanSyncFraming
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = false,
	};

	public static async Task WriteMessageAsync(
		Stream stream,
		LanSyncMessage message,
		int maxMessageBytes,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(stream);
		ArgumentNullException.ThrowIfNull(message);

		var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
		if (payload.Length == 0 || payload.Length > maxMessageBytes)
		{
			throw new InvalidOperationException(
				$"LAN sync frame size ({payload.Length} bytes) exceeds allowed limit of {maxMessageBytes} bytes.");
		}

		var header = new byte[sizeof(int)];
		BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);

		await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
		await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
		await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
	}

	public static async Task<LanSyncMessage> ReadMessageAsync(
		Stream stream,
		int maxMessageBytes,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(stream);

		var header = new byte[sizeof(int)];
		await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);

		var length = BinaryPrimitives.ReadInt32BigEndian(header);
		if (length <= 0 || length > maxMessageBytes)
		{
			throw new InvalidDataException(
				$"Incoming LAN sync frame length {length} is outside permitted bounds (1..{maxMessageBytes}).");
		}

		var payload = new byte[length];
		await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);

		var message = JsonSerializer.Deserialize<LanSyncMessage>(payload, JsonOptions)
			?? throw new InvalidDataException("Incoming LAN sync JSON message deserialized to null.");

		if (message.ProtocolVersion != LanSyncMessage.CurrentProtocolVersion)
		{
			throw new InvalidDataException($"Unsupported LAN sync protocol version {message.ProtocolVersion}.");
		}

		return message;
	}

	private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
	{
		var offset = 0;
		while (offset < buffer.Length)
		{
			var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), cancellationToken)
				.ConfigureAwait(false);
			if (read == 0)
			{
				throw new EndOfStreamException("Peer closed the mutual-TLS LAN sync stream unexpectedly.");
			}

			offset += read;
		}
	}
}
