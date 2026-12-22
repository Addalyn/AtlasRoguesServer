using System.Text;

namespace AtlasRoguesServer.Network;

/// <summary>
/// Byte-exact reimplementation of Atlas Rogues' Mirror.NetworkReader.
/// </summary>
public sealed class MirrorBinaryReader : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly MemoryStream _stream;
    private readonly BinaryReader _reader;

    public MirrorBinaryReader(byte[] buffer)
    {
        _stream = new MemoryStream(buffer, writable: false);
        _reader = new BinaryReader(_stream, Utf8NoBom, leaveOpen: true);
    }

    public MirrorBinaryReader(ArraySegment<byte> buffer)
    {
        _stream = new MemoryStream(buffer.Array!, buffer.Offset, buffer.Count, writable: false);
        _reader = new BinaryReader(_stream, Utf8NoBom, leaveOpen: true);
    }

    public int Position
    {
        get => (int)_stream.Position;
        set => _stream.Position = value;
    }

    public int Length => (int)_stream.Length;

    public int Remaining => Length - Position;

    public byte ReadByte() => _reader.ReadByte();
    public sbyte ReadSByte() => _reader.ReadSByte();
    public bool ReadBoolean() => _reader.ReadBoolean();
    public short ReadInt16() => _reader.ReadInt16();
    public ushort ReadUInt16() => _reader.ReadUInt16();
    public int ReadInt32() => _reader.ReadInt32();
    public uint ReadUInt32() => _reader.ReadUInt32();
    public long ReadInt64() => _reader.ReadInt64();
    public ulong ReadUInt64() => _reader.ReadUInt64();
    public float ReadSingle() => _reader.ReadSingle();
    public double ReadDouble() => _reader.ReadDouble();

    public string? ReadString()
    {
        if (!ReadBoolean())
        {
            return null;
        }
        return _reader.ReadString();
    }

    public byte[] ReadBytes(int count)
    {
        byte[] bytes = _reader.ReadBytes(count);
        if (bytes.Length != count)
        {
            throw new EndOfStreamException($"Could not read {count} bytes (got {bytes.Length}).");
        }
        return bytes;
    }

    public T? ReadNullable<T>(Func<MirrorBinaryReader, T> deserializer) where T : class
    {
        return ReadBoolean() ? deserializer(this) : null;
    }

    public void Dispose()
    {
        _reader.Dispose();
        _stream.Dispose();
    }
}
