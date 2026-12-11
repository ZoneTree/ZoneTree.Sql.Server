using System.Buffers.Binary;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>
/// xoshiro256** seeded through SplitMix64: the same seed gives the same numbers on every runtime, so a run's inputs
/// are reproduced by its seed.
/// </summary>
sealed class Rng
{
  ulong s0, s1, s2, s3;

  public Rng(ulong seed)
  {
    s0 = SplitMix(ref seed);
    s1 = SplitMix(ref seed);
    s2 = SplitMix(ref seed);
    s3 = SplitMix(ref seed);
  }

  /// <summary>The seed of worker <paramref name="index"/> of a run.</summary>
  public static ulong Derive(ulong seed, int index)
  {
    var x = seed ^ (0x9E3779B97F4A7C15UL * (ulong)(index + 1));
    return SplitMix(ref x);
  }

  static ulong SplitMix(ref ulong x)
  {
    var z = x += 0x9E3779B97F4A7C15UL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
  }

  public ulong Next()
  {
    var result = ulong.RotateLeft(s1 * 5, 7) * 9;
    var t = s1 << 17;
    s2 ^= s0;
    s3 ^= s1;
    s1 ^= s2;
    s0 ^= s3;
    s2 ^= t;
    s3 = ulong.RotateLeft(s3, 45);
    return result;
  }

  /// <summary>A number from 0 to <paramref name="max"/> - 1.</summary>
  public int Next(int max) => max <= 1 ? 0 : (int)((Next() >> 32) * (ulong)max >> 32);

  /// <summary>A number from <paramref name="min"/> to <paramref name="max"/> - 1.</summary>
  public int Range(int min, int max) => min + Next(max - min);

  /// <summary>True <paramref name="percent"/> times in a hundred.</summary>
  public bool Chance(int percent) => Next(100) < percent;

  public bool OneIn(int n) => Next(n) == 0;

  public T Pick<T>(IReadOnlyList<T> items) => items[Next(items.Count)];

  /// <summary>A size that is mostly small: each power of two up to <paramref name="max"/> is as likely.</summary>
  public int Size(int max)
  {
    var bits = 32 - int.LeadingZeroCount(Math.Max(1, max));
    var limit = Math.Min(max, (1 << Next(bits + 1)) - 1);
    return Next(limit + 1);
  }

  public void Fill(Span<byte> span)
  {
    while (span.Length >= 8)
    {
      BinaryPrimitives.WriteUInt64LittleEndian(span, Next());
      span = span[8..];
    }
    for (var i = 0; i < span.Length; ++i)
      span[i] = (byte)Next();
  }

  public byte[] Bytes(int count)
  {
    var bytes = new byte[count];
    Fill(bytes);
    return bytes;
  }

  /// <summary>A varint value that probes the edges of the integer types a reader may cast it to.</summary>
  public ulong Interesting()
  {
    return Next(22) switch
    {
      0 => 0,
      1 => 1,
      2 => 2,
      3 => 7,
      4 => 8,
      5 => 127,
      6 => 128,
      7 => 255,
      8 => 256,
      9 => 257,
      10 => 65535,
      11 => 65536,
      12 => int.MaxValue,
      13 => (ulong)int.MaxValue + 1,
      14 => uint.MaxValue,
      15 => (ulong)uint.MaxValue + 1,
      16 => long.MaxValue,
      17 => (ulong)long.MaxValue + 1,
      18 => ulong.MaxValue,
      19 => (ulong)Next(1 << 20),
      20 => 1UL << Next(64),
      _ => Next(),
    };
  }
}
