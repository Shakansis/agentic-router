using System.Buffers.Binary;
using System.Text;

namespace AgenticRouter.Api.Runtime;

internal static class GgufModelMetadata
{
  private const int MaximumMetadataBytes = 64 * 1024 * 1024;
  private const uint StringType = 8;
  private const uint ArrayType = 9;

  internal static async Task<int?> ReadContextLengthAsync(string path, CancellationToken cancellationToken)
  {
    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
      bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    var reader = new MetadataReader(stream, cancellationToken);
    if (await reader.ReadUInt32Async() != 0x46554747) return null;
    var version = await reader.ReadUInt32Async();
    if (version is not (2 or 3 or 0x03000000)) return null;
    reader.BigEndian = version == 0x03000000;

    _ = await reader.ReadUInt64Async(); // Tensor count. Model weights are not read.
    var count = await reader.ReadUInt64Async();
    string? architecture = null;
    var lengths = new Dictionary<string, int>(StringComparer.Ordinal);
    for (ulong index = 0; index < count; index++)
    {
      var key = await reader.ReadStringAsync();
      var type = await reader.ReadUInt32Async();
      if (key == "general.architecture" && type == StringType)
      {
        architecture = await reader.ReadStringAsync();
      }
      else if (key.EndsWith(".context_length", StringComparison.Ordinal) && type is 4 or 5 or 10 or 11)
      {
        var length = type is 4 or 5 ? await reader.ReadUInt32Async() : await reader.ReadUInt64Async();
        if (length is > 0 and <= int.MaxValue) lengths[key] = (int)length;
      }
      else
      {
        await reader.SkipValueAsync(type);
      }

      if (architecture is not null && lengths.TryGetValue(architecture + ".context_length", out var context))
        return context;
    }
    return null;
  }

  private sealed class MetadataReader(FileStream stream, CancellationToken cancellationToken)
  {
    private readonly byte[] _buffer = new byte[ushort.MaxValue];
    private readonly long _metadataEnd = Math.Min(stream.Length, MaximumMetadataBytes);
    internal bool BigEndian { get; set; }

    internal async ValueTask<uint> ReadUInt32Async()
    {
      await ReadAsync(4);
      return BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(_buffer) : BinaryPrimitives.ReadUInt32LittleEndian(_buffer);
    }

    internal async ValueTask<ulong> ReadUInt64Async()
    {
      await ReadAsync(8);
      return BigEndian ? BinaryPrimitives.ReadUInt64BigEndian(_buffer) : BinaryPrimitives.ReadUInt64LittleEndian(_buffer);
    }

    internal async ValueTask<string> ReadStringAsync()
    {
      var length = await ReadUInt64Async();
      if (length > (ulong)_buffer.Length) throw new InvalidDataException("GGUF metadata key or architecture is too long.");
      await ReadAsync((int)length);
      return Encoding.UTF8.GetString(_buffer, 0, (int)length);
    }

    internal async ValueTask SkipValueAsync(uint type, int depth = 0)
    {
      if (type == StringType)
      {
        Skip(await ReadUInt64Async());
        return;
      }
      if (type != ArrayType)
      {
        Skip(ScalarSize(type));
        return;
      }

      if (depth >= 16) throw new InvalidDataException("GGUF metadata arrays are nested too deeply.");
      var element = await ReadUInt32Async();
      var count = await ReadUInt64Async();
      if (element is StringType or ArrayType)
      {
        for (ulong index = 0; index < count; index++) await SkipValueAsync(element, depth + 1);
        return;
      }
      var size = ScalarSize(element);
      if (count > Remaining / size) throw new InvalidDataException("GGUF metadata array exceeds the header bounds.");
      Skip(count * size);
    }

    private static uint ScalarSize(uint type) => type switch
    {
      0 or 1 or 7 => 1,
      2 or 3 => 2,
      4 or 5 or 6 => 4,
      10 or 11 or 12 => 8,
      _ => throw new InvalidDataException("GGUF metadata value type is unsupported.")
    };

    private ulong Remaining => (ulong)Math.Max(0, _metadataEnd - stream.Position);

    private async ValueTask ReadAsync(int length)
    {
      if ((ulong)length > Remaining) throw new InvalidDataException("GGUF metadata exceeds the header bounds.");
      await stream.ReadExactlyAsync(_buffer.AsMemory(0, length), cancellationToken);
    }

    private void Skip(ulong length)
    {
      if (length > Remaining) throw new InvalidDataException("GGUF metadata exceeds the header bounds.");
      stream.Seek((long)length, SeekOrigin.Current);
    }
  }
}
