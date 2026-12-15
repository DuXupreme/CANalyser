using System.Buffers.Binary;
using System.IO.Compression;
using CanAnalyzer.Core.Parsing;
using Xunit;

namespace CanAnalyzer.Tests;

public sealed class Mdf4DiagnosticClassifierTests
{
    [Fact]
    public void RecognizesCompleteLoggerOnlyEntriesInNonSeekableZipStreams()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (int count in new[] { 4, 7, 8 })
            {
                using var output = zip.CreateEntry($"{count}.MF4").Open();
                output.Write(Example(count));
            }
        }

        using var input = new ZipArchive(buffer, ZipArchiveMode.Read);
        foreach (var member in input.Entries)
        {
            using var stream = member.Open();
            Assert.False(stream.CanSeek);
            Assert.True(Mdf4DiagnosticClassifier.IsDiagnosticOnly(stream, member.Length));
            Assert.True(stream.CanRead);
        }
    }

    [Theory]
    [InlineData(0, 0x40)] // CAN1
    [InlineData(3, 0x60)] // CAN2
    [InlineData(6, 0x40)] // Last frame is the only machine sample.
    [InlineData(6, 0x54)] // Error
    [InlineData(6, 0x21)] // Tx
    [InlineData(6, 0xff)] // Unknown
    public void SameSizeFilesWithOneOtherRecordStayVisible(int index, byte recordId)
    {
        var data = Example(7);
        Assert.True(Mdf4DiagnosticClassifier.IsDiagnosticOnly(data));
        data[Start + index * 17] = recordId;
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(data));
    }

    [Theory]
    [InlineData(0, 0)]              // File signature
    [InlineData(60, 0)]             // Unsupported finalization flags
    [InlineData(95, 255)]           // Out-of-bounds group pointer
    [InlineData(Dg + 24, 8)]        // Additional data group
    [InlineData(Dg + 56, 2)]        // Wrong record ID size
    [InlineData(Cg + 96, 17)]       // Wrong frame length
    [InlineData(Cg + 100, 1)]       // Invalidation bytes
    [InlineData(Cg - 5, 49)]        // Group name says CAN1
    [InlineData(Bus + 27, 49)]      // Source says CAN1
    [InlineData(SecondCg + 72, 32)] // Duplicate CAN9 group ID
    [InlineData(Start - 24, 0)]     // Missing DT block
    [InlineData(Start + 7, 6)]      // Unknown internal message
    [InlineData(Start + 8, 0x80)]   // Unexpected DLC
    public void UnsupportedOrAmbiguousLayoutsStayVisible(int offset, byte value)
    {
        var data = Example(4);
        data[offset] = value;
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(data));
    }

    [Fact]
    public void TruncatedTrailingEmptyAndOversizedInputsStayVisible()
    {
        var data = Example(7);
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(data.AsSpan(0, Start)));
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(data.AsSpan(0, data.Length - 1)));
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(new byte[data.Length]));
        using var stream = new MemoryStream(data);
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(stream, data.Length + 17));
        stream.Position = 0;
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(stream, data.Length - 17));
        using var oversized = new MemoryStream(Example(1500));
        Assert.False(Mdf4DiagnosticClassifier.IsDiagnosticOnly(oversized));
        Assert.Equal(Mdf4DiagnosticClassifier.MaximumBytes + 1, oversized.Position);
    }

    private const int Bus = 240, Source = 5224, Dg = 6760, Cg = 6856, SecondCg = 6992, Start = 106800;

    // Synthetic subset of the recorded CE 4.11 layout, with no machine-specific metadata.
    internal static byte[] Example(int count)
    {
        byte[] file = new byte[Start + 17 * count];
        void Write(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(offset), value);
        void Block(int offset, ReadOnlySpan<byte> tag, ulong size, params ulong[] links)
        {
            tag.CopyTo(file.AsSpan(offset));
            Write(offset + 8, size);
            Write(offset + 16, (ulong)links.Length);
            for (int i = 0; i < links.Length; i++) Write(offset + 24 + i * 8, links[i]);
        }
        "UnFinMF 4.11    CE"u8.CopyTo(file);
        Write(28, 411);
        file[60] = 0x25;
        Block(64, "##HD"u8, 104, Dg, 0, 0, 0, 0, 0);
        Block(Bus, "##TX"u8, 29);
        "CAN9"u8.CopyTo(file.AsSpan(Bus + 24));
        Block(Source, "##SI"u8, 56, Bus, Bus, 0);
        Block(Dg, "##DG"u8, 64, 0, Cg, Start - 24, 0);
        file[Dg + 56] = 1;
        Block(Cg - 32, "##TX"u8, 32);
        "CAN9_Rx"u8.CopyTo(file.AsSpan(Cg - 8));
        Block(Cg, "##CG"u8, 104, SecondCg, 0, Cg - 32, Source, 0, 0);
        file[Cg + 72] = 0x20;
        file[Cg + 88] = 6;
        file[Cg + 96] = 16;
        Block(SecondCg, "##CG"u8, 104, 0, 0, 0, 0, 0, 0);
        file[SecondCg + 72] = 0x40;
        Block(Start - 24, "##DT"u8, 24);
        ushort[] messages = [0x4003, 0x7002, 0x8005];
        for (int i = 0; i < count; i++)
        {
            int offset = Start + 17 * i;
            file[offset] = 0x20;
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(offset + 7), messages[i % 3]);
        }
        return file;
    }
}
