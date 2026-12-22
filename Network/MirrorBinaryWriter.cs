using System.Text;

namespace AtlasRoguesServer.Network;

/// <summary>
/// Byte-exact reimplementation of Atlas Rogues' Mirror.NetworkWriter.
/// Notably, strings are encoded as: [bool isNotNull] followed (if true) by BinaryWriter's
/// 7-bit length-prefixed UTF-8 string.
/// </summary>
public sealed class MirrorBinaryWriter : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly MemoryStream _stream;
    private readonly BinaryWriter _writer;

    public MirrorBinaryWriter()
    {
        _stream = new MemoryStream();
        _writer = new BinaryWriter(_stream, Utf8NoBom, leaveOpen: true);
    }

    public int Position
    {
        get => (int)_stream.Position;
        set => _stream.Position = value;
    }

    public void Write(byte value) => _writer.Write(value);
    public void Write(sbyte value) => _writer.Write(value);
    public void Write(bool value) => _writer.Write(value);
    public void Write(short value) => _writer.Write(value);
    public void Write(ushort value) => _writer.Write(value);
    public void Write(int value) => _writer.Write(value);
    public void Write(uint value) => _writer.Write(value);
    public void Write(long value) => _writer.Write(value);
    public void Write(ulong value) => _writer.Write(value);
    public void Write(float value) => _writer.Write(value);
    public void Write(double value) => _writer.Write(value);

    public void Write(string? value)
    {
        _writer.Write(value is not null);
        if (value is not null)
        {
            _writer.Write(value);
        }
    }

    public void Write(byte[] buffer, int offset, int count) => _writer.Write(buffer, offset, count);

    public void WriteNullable<T>(T? value, Action<MirrorBinaryWriter, T> serializer) where T : class
    {
        Write(value is not null);
        if (value is not null)
        {
            serializer(this, value);
        }
    }

    public byte[] ToArray()
    {
        _writer.Flush();
        return _stream.ToArray();
    }

    public void Dispose()
    {
        _writer.Dispose();
        _stream.Dispose();
    }
}
