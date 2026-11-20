using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Simform.Data.Auditing.Internal;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Serialization;

/// <summary>
/// Legal values JSON cannot represent directly must never fail the business write, and a fault while
/// building a record must follow the configured failure mode like a fault while writing one.
/// </summary>
public sealed class ValueEdgeCaseTests
{
    // End to end with values SQLite can store. Microsoft.Data.Sqlite itself refuses NaN, so NaN is
    // covered at the serializer below (PostgreSQL, for one, stores it).
    public static TheoryData<double, float, string, AuditFailureMode> NonFiniteValues => new()
    {
        { double.PositiveInfinity, float.PositiveInfinity, "Infinity", AuditFailureMode.FailClosed },
        { double.NegativeInfinity, float.NegativeInfinity, "-Infinity", AuditFailureMode.FailClosed },
        { double.PositiveInfinity, float.PositiveInfinity, "Infinity", AuditFailureMode.FailOpen },
        { double.NegativeInfinity, float.NegativeInfinity, "-Infinity", AuditFailureMode.FailOpen },
    };

    [Theory]
    [InlineData(double.NaN, "\"NaN\"")]
    [InlineData(double.PositiveInfinity, "\"Infinity\"")]
    [InlineData(double.NegativeInfinity, "\"-Infinity\"")]
    [InlineData(1.5d, "1.5")]
    public void The_serializer_writes_non_finite_doubles_and_floats_as_strings(double value, string expected)
    {
        Render(value).ShouldBe(expected);
        Render((float)value).ShouldBe(expected);

        static string Render(object value)
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
            {
                AuditJsonSerializer.WriteValue(writer, value, maxValueLength: 64);
            }

            return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    [Theory]
    [MemberData(nameof(NonFiniteValues))]
    public async Task Non_finite_numbers_commit_and_are_recorded_as_strings(
        double value, float singleValue, string expected, AuditFailureMode mode)
    {
        RecordingFailureHandler.Reset();
        await using var host = await ContextHost<EdgeContext>.CreateAsync(
            o => o.FailureMode = mode,
            b => b.WithFailureHandler<RecordingFailureHandler>());

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Value = value, Single = singleValue });
            return db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Readings.CountAsync())).ShouldBe(1);
        var record = (await host.GetAuditEntriesAsync()).Single();
        record.NewValues!.ShouldContain($"\"Value\":\"{expected}\"");
        record.NewValues!.ShouldContain($"\"Single\":\"{expected}\"");
        RecordingFailureHandler.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_byte_array_over_MaxValueLength_carries_a_truncation_marker_and_its_length()
    {
        await using var host = await ContextHost<EdgeContext>.CreateAsync(o => o.MaxValueLength = 16);

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Blob = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray() });
            return db.SaveChangesAsync();
        });

        var json = (await host.GetAuditEntriesAsync()).Single().NewValues!;
        json.ShouldContain("\"Blob\":\"AAECAwQFBgcICQoLDA0ODw==\\u2026[truncated](64 bytes)\"");
    }

    [Fact]
    public async Task A_byte_array_within_MaxValueLength_is_recorded_whole()
    {
        await using var host = await ContextHost<EdgeContext>.CreateAsync(o => o.MaxValueLength = 16);

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Blob = [1, 2, 3] });
            return db.SaveChangesAsync();
        });

        (await host.GetAuditEntriesAsync()).Single().NewValues!.ShouldContain("\"Blob\":\"AQID\"");
    }

    [Fact]
    public async Task Fail_open_hands_a_record_building_fault_to_the_handler_and_keeps_the_business_write()
    {
        RecordingFailureHandler.Reset();
        await using var host = await ContextHost<EdgeContext>.CreateAsync(
            o =>
            {
                o.FailureMode = AuditFailureMode.FailOpen;
                UseFaultingConverter(o);
            },
            b => b.WithFailureHandler<RecordingFailureHandler>());

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Faulty = new FaultyValue("boom") });
            return db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Readings.CountAsync())).ShouldBe(1);
        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
        RecordingFailureHandler.Calls.ShouldBe(1);
        RecordingFailureHandler.LastError.ShouldBeOfType<ArgumentException>();
    }

    [Fact]
    public async Task Fail_closed_rolls_back_on_a_record_building_fault_with_an_AuditWriteException()
    {
        await using var host = await ContextHost<EdgeContext>.CreateAsync(UseFaultingConverter);

        await host.InScopeAsync(async db =>
        {
            db.Readings.Add(new Reading { Faulty = new FaultyValue("boom") });
            var error = await Should.ThrowAsync<AuditWriteException>(() => db.SaveChangesAsync());
            error.InnerException.ShouldBeOfType<ArgumentException>();
            return 0;
        });

        (await host.InScopeAsync(db => db.Readings.CountAsync())).ShouldBe(0);
        (await host.GetAuditEntriesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Fail_open_routes_a_synchronous_record_building_fault_too()
    {
        RecordingFailureHandler.Reset();
        await using var host = await ContextHost<EdgeContext>.CreateAsync(
            o =>
            {
                o.FailureMode = AuditFailureMode.FailOpen;
                UseFaultingConverter(o);
            },
            b => b.WithFailureHandler<RecordingFailureHandler>());

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Faulty = new FaultyValue("boom") });
            return Task.FromResult(db.SaveChanges());
        });

        (await host.InScopeAsync(db => db.Readings.CountAsync())).ShouldBe(1);
        RecordingFailureHandler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(AuditFailureMode.FailClosed)]
    [InlineData(AuditFailureMode.FailOpen)]
    public async Task A_value_whose_ToString_throws_is_marked_and_never_fails_the_save(AuditFailureMode mode)
    {
        RecordingFailureHandler.Reset();
        await using var host = await ContextHost<EdgeContext>.CreateAsync(
            o => o.FailureMode = mode,
            b => b.WithFailureHandler<RecordingFailureHandler>());

        await host.InScopeAsync(db =>
        {
            db.Readings.Add(new Reading { Faulty = new FaultyValue("boom") });
            return db.SaveChangesAsync();
        });

        (await host.InScopeAsync(db => db.Readings.CountAsync())).ShouldBe(1);
        SnapshotJson.StringOrNull((await host.GetAuditEntriesAsync()).Single().NewValues, "Faulty")
            .ShouldBe(AuditValueMarkers.SerializationFailed.Text);
        RecordingFailureHandler.Calls.ShouldBe(0);
    }

    // The default rendering tolerates any exception from a value's ToString(). Serialization the
    // caller opted into (Json.ValueSerializerOptions) runs the caller's own converters, and a fault
    // there follows the failure mode instead of being hidden, which is what the tests above rely on.
    private static void UseFaultingConverter(AuditOptions options) =>
        options.Json.ValueSerializerOptions = new System.Text.Json.JsonSerializerOptions
        {
            Converters = { new FaultingConverter() },
        };
}

/// <summary>A caller-supplied converter that fails, to produce a fault while building a record.</summary>
internal sealed class FaultingConverter : System.Text.Json.Serialization.JsonConverter<FaultyValue>
{
    public override FaultyValue Read(
        ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(
        System.Text.Json.Utf8JsonWriter writer, FaultyValue value, System.Text.Json.JsonSerializerOptions options) =>
        throw new ArgumentException("rendering failed");
}

internal sealed class Reading
{
    public int Id { get; set; }

    public double Value { get; set; }

    public float Single { get; set; }

    public byte[]? Blob { get; set; }

    public FaultyValue? Faulty { get; set; }
}

/// <summary>A value type whose text rendering throws an exception the serializer does not expect.</summary>
internal sealed class FaultyValue(string raw)
{
    public string Raw { get; } = raw;

    public override string ToString() => throw new ArgumentException("rendering failed");
}

internal sealed class EdgeContext(DbContextOptions<EdgeContext> options) : DbContext(options)
{
    public DbSet<Reading> Readings => Set<Reading>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Reading>()
            .Property(r => r.Faulty)
            .HasConversion(v => v == null ? null : v.Raw, v => v == null ? null : new FaultyValue(v));
        modelBuilder.ApplyAuditingConfiguration();
    }
}

internal sealed class RecordingFailureHandler : IAuditFailureHandler
{
    private static int _calls;

    public static int Calls => Volatile.Read(ref _calls);

    public static Exception? LastError { get; private set; }

    public static void Reset()
    {
        Interlocked.Exchange(ref _calls, 0);
        LastError = null;
    }

    public ValueTask OnAuditFailedAsync(IReadOnlyList<AuditEntry> records, Exception failure, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        LastError = failure;
        return ValueTask.CompletedTask;
    }
}
