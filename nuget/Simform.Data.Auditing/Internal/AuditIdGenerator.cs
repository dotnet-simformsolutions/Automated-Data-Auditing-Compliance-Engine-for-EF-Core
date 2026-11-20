using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace Simform.Data.Auditing.Internal;

/// <summary>
/// Generates <see cref="AuditEntry.Id"/> values that increase in creation order, in the order the
/// target database actually sorts a GUID.
/// </summary>
/// <remarks>
/// <para><c>Guid.CreateVersion7()</c> is not enough on its own, for two reasons measured against SQL
/// Server 2022: SQL Server sorts a <c>uniqueidentifier</c> by bytes 10-15 first, which are random in
/// a version 7 GUID, so a clustered key on it ended up 99% fragmented after 3,000 inserts; and the
/// .NET implementation has no counter within a millisecond, so half of all consecutive ids came out
/// of order even when compared byte by byte.</para>
/// <para>Both schemes are monotonic within a process. Across processes they are ordered by clock,
/// which keeps inserts appending at the end of the index without any coordination.</para>
/// </remarks>
internal static class AuditIdGenerator
{
    private const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";

    private static readonly Lock Version7Lock = new();
    private static long _lastMilliseconds = -1;
    private static int _counter;

    // Seeded from the clock, as EF Core's SequentialGuidValueGenerator is, so a restarted process
    // continues above the ids of the one before it.
    private static long _sqlServerCounter = DateTime.UtcNow.Ticks;

    /// <summary>Resolves <see cref="AuditIdGeneration.Automatic"/> for a context.</summary>
    public static AuditIdGeneration Resolve(DbContext context, AuditIdGeneration configured) =>
        configured != AuditIdGeneration.Automatic
            ? configured
            : string.Equals(context.Database.ProviderName, SqlServerProvider, StringComparison.Ordinal)
                ? AuditIdGeneration.SqlServerSequential
                : AuditIdGeneration.Version7;

    /// <summary>Creates an id with an already-resolved scheme.</summary>
    public static Guid NewId(AuditIdGeneration resolved) =>
        resolved == AuditIdGeneration.SqlServerSequential ? NewSqlServerSequential() : NewVersion7();

    /// <summary>
    /// An RFC 9562 version 7 GUID whose 12 <c>rand_a</c> bits hold a counter (RFC 9562 §6.2,
    /// method 1), so ids created within the same millisecond still increase.
    /// </summary>
    public static Guid NewVersion7()
    {
        long milliseconds;
        int counter;

        lock (Version7Lock)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now > _lastMilliseconds)
            {
                _lastMilliseconds = now;
                _counter = 0;
            }
            else if (++_counter > 0xFFF)
            {
                // Counter exhausted, or the clock stepped backwards: borrow the next millisecond
                // rather than ever issue a smaller id.
                _lastMilliseconds++;
                _counter = 0;
            }

            milliseconds = _lastMilliseconds;
            counter = _counter;
        }

        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes[8..]);

        // Bytes 0-5: big-endian Unix milliseconds. Bytes 6-7 are overwritten below.
        BinaryPrimitives.WriteInt64BigEndian(bytes, milliseconds << 16);
        bytes[6] = (byte)(0x70 | ((counter >> 8) & 0x0F));   // version 7 + counter high nibble
        bytes[7] = (byte)counter;                             // counter low byte
        bytes[8] = (byte)(0x80 | (bytes[8] & 0x3F));          // RFC 9562 variant

        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// A GUID that is sequential in SQL Server's <c>uniqueidentifier</c> ordering: the same layout as
    /// EF Core's <c>SequentialGuidValueGenerator</c>.
    /// </summary>
    public static Guid NewSqlServerSequential()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(counter, Interlocked.Increment(ref _sqlServerCounter));

        // SQL Server compares bytes 10-15 first, then 8-9: the counter's most significant bytes go
        // there, most significant first.
        bytes[8] = counter[1];
        bytes[9] = counter[0];
        bytes[10] = counter[7];
        bytes[11] = counter[6];
        bytes[12] = counter[5];
        bytes[13] = counter[4];
        bytes[14] = counter[3];
        bytes[15] = counter[2];

        return new Guid(bytes);
    }
}
