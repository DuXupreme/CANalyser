using System.Buffers;
using System.Buffers.Binary;

namespace CanAnalyzer.Core.Parsing;

/// <summary>
/// Positive recognition of small, raw CANedge files containing only logger messages.
/// A negative result means "keep visible", including unknown formats and incomplete reads.
/// </summary>
public static class Mdf4DiagnosticClassifier
{
    public const int MaximumBytes = 128 * 1024;
    private const byte Can9Rx = 0x20;
    private const int RecordBytes = 17; // Group ID, 48-bit timestamp, packed ID/DLC, eight data bytes.

    /// <summary>Reads a bounded amount from the current position. Leaves the source open.</summary>
    public static bool IsDiagnosticOnly(Stream stream) => ReadStream(stream, null);

    /// <summary>Also checks the complete byte count against the advertised object or ZIP member size.</summary>
    public static bool IsDiagnosticOnly(Stream stream, long expectedLength) =>
        expectedLength is > 0 and <= MaximumBytes && ReadStream(stream, (int)expectedLength);

    private static bool ReadStream(Stream stream, int? expectedLength)
    {
        int limit = (expectedLength ?? MaximumBytes) + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            int count = stream.ReadAtLeast(buffer.AsSpan(0, limit), limit, throwOnEndOfStream: false);
            return count < limit && (expectedLength is null || count == expectedLength)
                && IsDiagnosticOnly(buffer.AsSpan(0, count));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static bool IsDiagnosticOnly(ReadOnlySpan<byte> file)
    {
        // The raw CE 4.11 layout has one unsorted data group with one-byte record IDs.
        // UnFinMF flags 0x25 leave record counts and the final DT size unpatched.
        if (file.Length is < 168 or > MaximumBytes ||
            !file.StartsWith("UnFinMF 4.11    CE"u8) || U16(file, 28) != 411 || U32(file, 60) != 0x25 ||
            !Block(file, 64, "##HD"u8, 104, 6, out var hd) ||
            !Block(file, U64(hd, 24), "##DG"u8, 64, 4, out var dg) ||
            U64(dg, 24) != 0 || U64(dg, 56) != 1)
            return false;

        ulong dataAddress = U64(dg, 40);
        if (!Block(file, dataAddress, "##DT"u8, 24, 0, out _) ||
            !HasCan9Group(file[..(int)dataAddress], U64(dg, 32)))
            return false;

        var records = file[((int)dataAddress + 24)..];
        if (records.IsEmpty || records.Length % RecordBytes != 0) return false;
        while (!records.IsEmpty)
        {
            // Only standard CAN9 Rx heartbeat (2/7), calendar (3/4) and external time (5/8).
            // Even a single machine, error, FD or unfamiliar frame keeps the whole file visible.
            if (records[0] != Can9Rx || U16(records, 7) is not (0x7002 or 0x4003 or 0x8005))
                return false;
            records = records[RecordBytes..];
        }
        return true;
    }

    private static bool HasCan9Group(ReadOnlySpan<byte> header, ulong address)
    {
        // Follow the MDF group links instead of assuming a fixed payload offset or that
        // every logger assigns record ID 0x20 to the same channel.
        Span<bool> seen = stackalloc bool[256];
        seen.Clear();
        while (address != 0)
        {
            if (!Block(header, address, "##CG"u8, 104, 6, out var cg)) return false;
            ulong id = U64(cg, 72);
            if (id > byte.MaxValue || seen[(int)id]) return false; // Duplicate mapping or cycle.
            seen[(int)id] = true;
            if (id == Can9Rx &&
                (U16(cg, 88) != 6 || U32(cg, 96) != RecordBytes - 1 || U32(cg, 100) != 0 ||
                 !Block(header, U64(cg, 40), "##TX"u8, 32, 0, out var name) ||
                 !name[24..].SequenceEqual("CAN9_Rx\0"u8) ||
                 !Block(header, U64(cg, 48), "##SI"u8, 56, 3, out var source) ||
                 !Block(header, U64(source, 24), "##TX"u8, 29, 0, out var bus) ||
                 !bus[24..].SequenceEqual("CAN9\0"u8)))
                return false;
            address = U64(cg, 24);
        }
        return seen[Can9Rx];
    }

    private static bool Block(ReadOnlySpan<byte> file, ulong address, ReadOnlySpan<byte> type,
        int size, int links, out ReadOnlySpan<byte> block)
    {
        block = default;
        if (address < 64 || address % 8 != 0 || address > (ulong)file.Length ||
            file.Length - (int)address < size) return false;
        block = file.Slice((int)address, size);
        return block.StartsWith(type) && U64(block, 8) == (ulong)size && U64(block, 16) == (ulong)links;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
}
