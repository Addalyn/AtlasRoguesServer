using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace AtlasRoguesServer.Services;

public enum RelayFrameType : byte
{
    AuthRequest = 1,
    AuthResponse = 2,
    OpenStream = 3,
    StreamOpened = 4,
    Data = 5,
    CloseStream = 6,
    Ping = 7,
    Pong = 8
}

public enum RelayChannel : byte
{
    CoOpLobby = 0,
    CombatGame = 1
}

public sealed class RelayAuthRequest
{
    public long AccountId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public int LocalLobbyPort { get; set; } = 6090;
    public int LocalCombatPort { get; set; } = 7777;
}

public sealed class RelayAuthResponse
{
    public bool Ok { get; set; }
    public string Error { get; set; } = string.Empty;
    public long AccountId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public int PublicLobbyPort { get; set; }
    public int PublicCombatPort { get; set; }
}

public readonly record struct RelayFrame(RelayFrameType Type, int StreamId, byte[] Payload);

public static class CoOpRelayProtocol
{
    public const int HeaderSize = 9; // [byte type][int32 streamId][int32 payloadLen]
    public const int MaxPayloadBytes = 256 * 1024;
    public const int ChunkSize = 32 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static byte[] SerializeJson<T>(T value) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));

    public static T? DeserializeJson<T>(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<T>(payload, JsonOptions);

    public static byte[] BuildOpenStreamPayload(RelayChannel channel, ushort targetPort)
    {
        byte[] buf = new byte[3];
        buf[0] = (byte)channel;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(1, 2), targetPort);
        return buf;
    }

    public static (RelayChannel Channel, ushort TargetPort) ParseOpenStreamPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3)
        {
            throw new InvalidDataException($"Invalid OpenStream payload length: {payload.Length}");
        }
        RelayChannel channel = (RelayChannel)payload[0];
        ushort targetPort = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(1, 2));
        return (channel, targetPort);
    }

    public static async Task WriteFrameAsync(
        Stream stream,
        SemaphoreSlim writeLock,
        RelayFrameType type,
        int streamId,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new InvalidOperationException($"Relay frame payload too large: {payload.Length} bytes.");
        }

        byte[] header = new byte[HeaderSize];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1, 4), streamId);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(5, 4), payload.Length);

        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (!payload.IsEmpty)
            {
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static async Task<RelayFrame?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] header = new byte[HeaderSize];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        RelayFrameType type = (RelayFrameType)header[0];
        int streamId = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5, 4));

        if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid relay frame payload length: {payloadLen}");
        }

        byte[] payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
        if (payloadLen > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
        {
            return null;
        }

        return new RelayFrame(type, streamId, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }
}
