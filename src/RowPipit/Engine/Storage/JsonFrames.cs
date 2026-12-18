using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RowPipit.Engine.Storage;

// A length and its complement distinguish an interrupted append from a damaged
// length field. Hash the original UTF-8 bytes, independent of JSON formatting.
internal static class JsonFrames
{
    private static ReadOnlySpan<byte> Magic => "RPF1"u8;
    private const int PrefixSize = 12;
    internal const int HeaderSize = PrefixSize + SHA256.HashSizeInBytes;
    private const int MaxPayload = 64 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal static FileStream OpenExclusive(string path, FileMode mode)
    {
        // Windows may report ERROR_SHARING_VIOLATION briefly even after a
        // terminated writer's process handle has signaled. Never bypass its lock.
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (OperatingSystem.IsWindows() &&
                e.HResult == unchecked((int)0x80070020) && attempt < 5)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    internal static byte[] Encode<T>(T value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (payload.Length > MaxPayload)
            throw new ArgumentException("A RowPipit frame cannot exceed 64 MiB.");
        return payload;
    }

    internal static T Decode<T>(ReadOnlySpan<byte> payload) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payload, Options)
                ?? throw new InvalidDataException("Unexpected null in a RowPipit frame.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Invalid JSON or incompatible row schema.", e);
        }
    }

    internal static void Write(Stream stream, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], ~payload.Length);
        SHA256.HashData(payload, header[PrefixSize..]);
        stream.Write(header);
        stream.Write(payload);
    }

    // Only the WAL reader may treat an incomplete frame as a torn write.
    internal static byte[] Read(Stream stream)
    {
        long offset = stream.Position;
        Span<byte> header = stackalloc byte[HeaderSize];
        int read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        int prefix = Math.Min(read, Magic.Length);
        if (!header[..prefix].SequenceEqual(Magic[..prefix]))
            throw new InvalidDataException($"Invalid RowPipit frame at offset {offset}.");
        if (read < 8) throw new EndOfStreamException();

        int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (length is <= 0 or > MaxPayload ||
            (read >= PrefixSize && BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != ~length))
            throw new InvalidDataException($"Invalid frame length at offset {offset}.");
        if (read < header.Length || stream.Length - stream.Position < length)
            throw new EndOfStreamException();

        var payload = new byte[length];
        stream.ReadExactly(payload);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, hash);
        if (!hash.SequenceEqual(header[PrefixSize..]))
            throw new InvalidDataException($"Frame checksum failed at offset {offset}.");
        return payload;
    }
}
