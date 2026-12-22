namespace AtlasRoguesServer.Network;

/// <summary>
/// Represents a single Insight binary WebSocket frame:
/// [Int16 msgType][Int32 callbackId][payload bytes].
/// Client-to-server AllianceMessageBase payloads additionally start with [Int32 ResponseId].
/// Server-to-client responses/notifications do NOT include ResponseId because AllianceMessageBase.Deserialize is empty.
/// </summary>
public readonly struct InsightFrame
{
    public InsightMessageType MessageType { get; }
    public int CallbackId { get; }
    public byte[] RawFrame { get; }

    public InsightFrame(InsightMessageType messageType, int callbackId, byte[] rawFrame)
    {
        MessageType = messageType;
        CallbackId = callbackId;
        RawFrame = rawFrame;
    }

    public static byte[] BuildServerMessage(InsightMessageType msgType, int callbackId, Action<MirrorBinaryWriter> writePayload)
    {
        using var writer = new MirrorBinaryWriter();
        writer.Write((short)msgType);
        writer.Write(callbackId);
        writePayload(writer);
        return writer.ToArray();
    }

    public static byte[] BuildClientRequest(InsightMessageType msgType, int callbackId, int responseId, Action<MirrorBinaryWriter> writePayload)
    {
        using var writer = new MirrorBinaryWriter();
        writer.Write((short)msgType);
        writer.Write(callbackId);
        writer.Write(responseId); // AllianceMessageBase.Serialize writes ResponseId
        writePayload(writer);
        return writer.ToArray();
    }
}
