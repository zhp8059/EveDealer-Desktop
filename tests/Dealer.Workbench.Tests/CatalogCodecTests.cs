using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dealer;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class CatalogCodecTests
{
    static byte[] Compress(Action<GZipStream> write)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) write(gzip);
        return output.ToArray();
    }

    static Item[] Sample() =>
    [
        new Item(0, "系统占位", "System", "Placeholder", 0m) { GroupId = 0, CategoryId = 0, Portion = 1 },
        new Item(34, "三钛合金 \"精炼\" \\ 换行\n结束", "Tritanium", "矿物", 0.01m) { GroupId = 18, CategoryId = 4, Portion = 100 },
        new Item(587, "裂谷级 𐐷", "Rifter", "护卫舰", 123.4567890123456789012345678m) { GroupId = 25, CategoryId = 6, Portion = 1 },
        new Item(600, new string('舰', 300), new string('x', 130), "", 1.2300m) { GroupId = 7, CategoryId = 8, Portion = 42 },
        new Item(999999, "", "", "", 0m) { GroupId = 1, CategoryId = 2, Portion = 7 }
    ];

    [Fact]
    public void CatalogRoundTripsAcrossBufferBoundaries()
    {
        var items=Enumerable.Range(1,2500).Select(i=>new Item(i,"物品"+i,"Sample","分组",1m)).ToArray();
        items[1500]=new Item(1501,new string('舰',25000),"Long","",2m);
        var compressed=Compress(gzip=>Data.WriteCatalog(gzip,items));
        AssertSame(items,Data.ReadCatalog(new MemoryStream(compressed)));
    }

    static void AssertSame(Item[] expected, Item[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Id, actual[i].Id);
            Assert.Equal(expected[i].Name, actual[i].Name);
            Assert.Equal(expected[i].English, actual[i].English);
            Assert.Equal(expected[i].Group, actual[i].Group);
            Assert.Equal(expected[i].Size, actual[i].Size);
            Assert.Equal(expected[i].GroupId, actual[i].GroupId);
            Assert.Equal(expected[i].CategoryId, actual[i].CategoryId);
            Assert.Equal(expected[i].Portion, actual[i].Portion);
        }
    }

    [Fact]
    public void Versioned_binary_catalog_roundtrips_unicode_escapes_and_optional_fields()
    {
        var expected = Sample();
        byte[] compressed = Compress(gzip => Data.WriteCatalog(gzip, expected));
        using var decoded = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        decoded.CopyTo(raw);
        Assert.StartsWith("EVCATALOG2\n", Encoding.ASCII.GetString(raw.ToArray(), 0, 11));

        var actual = Data.ReadCatalog(new MemoryStream(compressed, writable: false));
        AssertSame(expected, actual);
    }

    [Fact]
    public void Legacy_json_gzip_catalogs_remain_readable()
    {
        var expected = Sample();
        byte[] compressed = Compress(gzip => JsonSerializer.Serialize(gzip, expected));
        var actual = Data.ReadCatalog(new MemoryStream(compressed, writable: false));
        AssertSame(expected, actual);
    }

    [Fact]
    public void Truncated_trailing_or_impossible_item_counts_become_invalid_data_not_runtime_faults()
    {
        byte[] valid = Compress(gzip => Data.WriteCatalog(gzip, Sample()));
        using var input = new GZipStream(new MemoryStream(valid), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        input.CopyTo(raw);
        byte[] payload = raw.ToArray();

        byte[] truncated = payload[..^3];
        byte[] trailing = [.. payload, 0];
        byte[] zeroCount = (byte[])payload.Clone();
        BitConverter.GetBytes(0).CopyTo(zeroCount, 11);
        byte[] hugeCount = (byte[])payload.Clone();
        BitConverter.GetBytes(int.MaxValue).CopyTo(hugeCount, 11);

        foreach (var damaged in new[] { truncated, trailing, zeroCount, hugeCount })
        {
            byte[] compressed = Compress(gzip => gzip.Write(damaged));
            var error = Assert.Throws<InvalidDataException>(() => Data.ReadCatalog(new MemoryStream(compressed, writable: false)));
            Assert.Contains("物品目录", error.Message);
        }
    }

    [Fact]
    public void Corrupted_compressed_binary_catalog_fails_crc_as_invalid_data()
    {
        byte[] compressed = Compress(gzip => Data.WriteCatalog(gzip, Sample()));
        compressed[^1] ^= 0xFF;
        var error = Assert.Throws<InvalidDataException>(() => Data.ReadCatalog(new MemoryStream(compressed, writable: false)));
        Assert.Contains("物品目录", error.Message);
    }

    [Fact]
    public void Impossible_string_length_prefix_is_rejected_before_allocating()
    {
        byte[] valid = Compress(gzip => Data.WriteCatalog(gzip, Sample()));
        using var input = new GZipStream(new MemoryStream(valid), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        input.CopyTo(raw);
        byte[] damaged = raw.ToArray();
        byte[] prefix = [0xFF, 0xFF, 0xFF, 0xFF, 0x7F];
        prefix.CopyTo(damaged, 11 + 4 + 4);
        byte[] compressed = Compress(gzip => gzip.Write(damaged));
        var error = Assert.Throws<InvalidDataException>(() => Data.ReadCatalog(new MemoryStream(compressed, writable: false)));
        Assert.Contains("物品目录字符串长度无效", error.Message);
    }

    [Fact]
    public void Invalid_items_are_refused_before_writing_a_catalog()
    {
        using var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => Data.WriteCatalog(output, []));
        Assert.Empty(output.ToArray());
        Assert.Throws<InvalidDataException>(() => Data.WriteCatalog(output, [new Item(-1, "bad", "", "", 1m)]));
        Assert.Empty(output.ToArray());
        Assert.Throws<InvalidDataException>(() => Data.WriteCatalog(output, [new Item(1, null!, "", "", 1m)]));
        Assert.Empty(output.ToArray());
    }
}
