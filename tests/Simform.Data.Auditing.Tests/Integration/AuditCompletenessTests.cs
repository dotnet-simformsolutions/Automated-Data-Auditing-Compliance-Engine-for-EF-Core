using System.Buffers;
using System.Data.SqlTypes;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Simform.Data.Auditing.Internal;
using Simform.Data.Auditing.Tests.Fixtures;

namespace Simform.Data.Auditing.Tests.Integration;

/// <summary>
/// The audit trail is complete and true: every persisted change has a record carrying its real
/// values, no record describes a change that was not persisted, and nothing the trail depends on is
/// left half-done. Each test reproduces a finding of the 2026-11-20 review (DAU-001 to DAU-008).
/// </summary>
public sealed class AuditCompletenessTests
{
    // ------------------------------------------------------------ DAU-001 primitive collections

    [Fact]
    public async Task Primitive_collections_are_recorded_as_arrays_with_their_old_and_new_elements()
    {
        await using var host = await CompletenessHost.CreateAsync();

        await host.RunAsync(db =>
        {
            db.Articles.Add(new Article { Id = 1, Title = "a", Tags = ["red", "blue"], Scores = [3, 5] });
            return db.SaveChangesAsync();
        });
        await host.RunAsync(async db =>
        {
            var article = await db.Articles.SingleAsync();
            article.Tags.Add("green");
            await db.SaveChangesAsync();
        });

        var records = await host.AuditsAsync();
        var added = SnapshotJson.Parse(records[0].NewValues);
        Strings(added.GetProperty("Tags")).ShouldBe(["red", "blue"]);
        added.GetProperty("Scores").EnumerateArray().Select(e => e.GetInt32()).ShouldBe([3, 5]);

        var modified = records[1];
        modified.ChangedColumns.ShouldBe("[\"Tags\"]");
        Strings(SnapshotJson.Parse(modified.OldValues).GetProperty("Tags")).ShouldBe(["red", "blue"]);
        Strings(SnapshotJson.Parse(modified.NewValues).GetProperty("Tags")).ShouldBe(["red", "blue", "green"]);
    }

    [Fact]
    public void A_collection_longer_than_MaxValueLength_is_cut_and_says_how_long_it_was()
    {
        // MaxValueLength bounds the array's JSON text, as it bounds a string: "[1,2,3,4,5,6,7]" is
        // 15 characters, and ",8" would take it past 16.
        var items = JsonDocument.Parse(WriteValue(Enumerable.Range(1, 20).ToList(), maxValueLength: 16))
            .RootElement.EnumerateArray().ToList();

        items.SkipLast(1).Select(i => i.GetInt32()).ShouldBe([1, 2, 3, 4, 5, 6, 7]);
        items[^1].GetString()!.ShouldEndWith("(20 items)");
    }

    [Fact]
    public void A_collection_value_stays_within_MaxValueLength_however_many_and_however_long_its_elements_are()
    {
        // Review AUD-008: the element count and each element's length were limited separately, so the
        // value could reach MaxValueLength squared (625 characters at a limit of 16).
        const int limit = 64;
        var json = WriteValue(Enumerable.Range(0, 1_000).Select(i => new string('x', 1_000)).ToList(), limit);

        var items = JsonDocument.Parse(json).RootElement.EnumerateArray().ToList();
        items[^1].GetString()!.ShouldEndWith("(1000 items)");
        var marker = WriteValue(items[^1].GetString(), limit);
        (json.Length - marker.Length - 1).ShouldBeLessThanOrEqualTo(limit);
    }

    [Fact]
    public void A_collection_that_fits_is_recorded_whole_without_a_marker()
    {
        WriteValue(new List<int> { 1, 2, 3 }, maxValueLength: 16).ShouldBe("[1,2,3]");
        WriteValue(new List<List<int>> { new() { 1, 2 }, new() { 3 } }, maxValueLength: 16).ShouldBe("[[1,2],[3]]");
    }

    private static string WriteValue(object? value, int maxValueLength)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            AuditJsonSerializer.WriteValue(writer, value, maxValueLength);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // ------------------------------------------------------------ DAU-002 / DAU-007 interceptor order

    [Fact]
    public async Task A_SaveChanges_interceptor_registered_after_auditing_is_refused_before_a_transaction_opens()
    {
        await using var host = await CompletenessHost.CreateAsync(after: [new ThrowingSaveInterceptor()]);

        await host.RunAsync(async db =>
        {
            db.Articles.Add(new Article { Id = 1, Title = "a" });
            var error = await Should.ThrowAsync<AuditingConfigurationException>(() => db.SaveChangesAsync());
            error.Message.ShouldContain(nameof(ThrowingSaveInterceptor));
            db.Database.CurrentTransaction.ShouldBeNull();
        });

        (await host.RunAsync(db => db.Articles.CountAsync())).ShouldBe(0);
    }

    [Fact]
    public async Task Command_interceptors_may_still_be_added_after_auditing()
    {
        await using var host = await CompletenessHost.CreateAsync(after: [new PassThroughCommandInterceptor()]);

        await host.RunAsync(db =>
        {
            db.Articles.Add(new Article { Id = 1, Title = "a" });
            return db.SaveChangesAsync();
        });

        (await host.AuditsAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_earlier_interceptor_that_throws_leaves_no_transaction_and_later_work_is_kept()
    {
        var validator = new ThrowingSaveInterceptor();
        await using var host = await CompletenessHost.CreateAsync(before: [validator]);
        await host.RunAsync(db =>
        {
            db.Articles.AddRange(new Article { Id = 10, Title = "keep" }, new Article { Id = 11, Title = "delete" });
            return db.SaveChangesAsync();
        });

        await host.RunAsync(async (db, services) =>
        {
            validator.Armed = true;
            db.Articles.Add(new Article { Id = 12, Title = "invalid" });
            await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            db.Database.CurrentTransaction.ShouldBeNull();

            // The application carries on with the same context.
            db.ChangeTracker.Clear();
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            (await bulk.ExecuteDeleteAsync(db.Articles.Where(a => a.Id == 11), db)).ShouldBe(1);
            db.Articles.Add(new Article { Id = 13, Title = "valid" });
            await db.SaveChangesAsync();
        });

        (await host.RunAsync(db => db.Articles.OrderBy(a => a.Id).Select(a => a.Id).ToListAsync())).ShouldBe([10, 13]);
        (await host.AuditsAsync()).Count(a => a.Action == AuditAction.Deleted && a.EntityId == "11").ShouldBe(1);
    }

    [Fact]
    public async Task A_refused_edit_of_an_audit_record_leaves_no_transaction_open()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await host.RunAsync(db =>
        {
            db.Articles.Add(new Article { Id = 1, Title = "seed" });
            return db.SaveChangesAsync();
        });

        await host.RunAsync(async db =>
        {
            var record = await db.Set<AuditEntry>().FirstAsync();
            db.Entry(record).Property(a => a.Source).CurrentValue = "tampered";
            db.Articles.Add(new Article { Id = 2, Title = "business change" });

            await Should.ThrowAsync<AuditEntryImmutableException>(() => db.SaveChangesAsync());
            db.Database.CurrentTransaction.ShouldBeNull();
        });
    }

    [Fact]
    public async Task A_save_suppressed_by_an_earlier_interceptor_writes_no_audit_record()
    {
        await using var host = await CompletenessHost.CreateAsync(before: [new SuppressingSaveInterceptor()]);

        await host.RunAsync(async db =>
        {
            db.Articles.Add(new Article { Id = 20, Title = "never saved" });
            (await db.SaveChangesAsync()).ShouldBe(0);
            db.Database.CurrentTransaction.ShouldBeNull();
        });

        (await host.RunAsync(db => db.Articles.CountAsync())).ShouldBe(0);
        (await host.AuditsAsync()).ShouldBeEmpty();
    }

    // ------------------------------------------------------------ DAU-003 key-changing bulk update

    [Fact]
    public async Task An_audited_bulk_update_that_changes_a_key_is_rolled_back()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await host.RunAsync(db =>
        {
            db.Articles.AddRange(new Article { Id = 30, Title = "x" }, new Article { Id = 31, Title = "y" });
            return db.SaveChangesAsync();
        });

        await host.RunAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            var error = await Should.ThrowAsync<InvalidOperationException>(() =>
                bulk.ExecuteUpdateAsync(db.Articles, db, s => s.SetProperty(a => a.Id, a => a.Id + 1000)));
            error.Message.ShouldContain("changed the key");
        });

        (await host.RunAsync(db => db.Articles.OrderBy(a => a.Id).Select(a => a.Id).ToListAsync())).ShouldBe([30, 31]);
        (await host.AuditsAsync()).ShouldAllBe(a => a.Action == AuditAction.Added);
    }

    [Fact]
    public async Task An_audited_bulk_update_that_sets_a_key_in_any_form_is_refused_before_anything_runs()
    {
        // Review AUD-006: a key swap leaves every old key in place, so the post-write check passed and
        // each record paired one row's old values with another row's new ones. The setters are now
        // inspected first, whatever form the key assignment takes.
        var commands = new CommandCounter();
        await using var host = await CompletenessHost.CreateAsync(after: [commands]);
        await host.RunAsync(db =>
        {
            db.Articles.AddRange(new Article { Id = 30, Title = "x" }, new Article { Id = 31, Title = "y" });
            return db.SaveChangesAsync();
        });

        Action<UpdateSettersBuilder<Article>>[] keySetters =
        [
            s => s.SetProperty(a => a.Id, a => a.Id == 30 ? 31 : 30),
            s => s.SetProperty(a => a.Title, "t").SetProperty(a => EF.Property<int>(a, "Id"), 99),
            s => s.SetProperty(a => (long)a.Id, 5L),
        ];

        foreach (var setters in keySetters)
        {
            await host.RunAsync(async (db, services) =>
            {
                var bulk = services.GetRequiredService<AuditedBulkOperations>();
                commands.Count = 0;
                var error = await Should.ThrowAsync<InvalidOperationException>(() =>
                    bulk.ExecuteUpdateAsync(db.Articles, db, setters));
                error.Message.ShouldContain("sets the key property 'Id'");
                commands.Count.ShouldBe(0);
            });
        }

        (await host.RunAsync(db => db.Articles.OrderBy(a => a.Id).Select(a => a.Title).ToListAsync())).ShouldBe(["x", "y"]);
        (await host.AuditsAsync()).ShouldAllBe(a => a.Action == AuditAction.Added);
    }

    [Fact]
    public async Task An_audited_bulk_update_of_non_key_properties_is_still_allowed()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await host.RunAsync(db =>
        {
            db.Articles.Add(new Article { Id = 30, Title = "x" });
            return db.SaveChangesAsync();
        });

        await host.RunAsync(async (db, services) =>
            (await services.GetRequiredService<AuditedBulkOperations>()
                .ExecuteUpdateAsync(db.Articles, db, s => s.SetProperty(a => a.Title, a => a.Title + "!"))).ShouldBe(1));

        var modified = (await host.AuditsAsync()).Single(a => a.Action == AuditAction.Modified);
        modified.NewValues!.ShouldContain("\"Title\":\"x!\"");
    }

    // ------------------------------------------------------------ DAU-005 throwing failure handler

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_throwing_failure_handler_never_fails_a_committed_save(bool async)
    {
        await using var host = await CompletenessHost.CreateAsync(
            audit: o => o.FailureMode = AuditFailureMode.FailOpen,
            builder: b => b.WithSink<UnavailableSink>().WithFailureHandler<UnavailableFailureHandler>());

        await host.RunAsync(async db =>
        {
            db.Articles.Add(new Article { Id = 40, Title = "committed" });
            if (async)
            {
                await db.SaveChangesAsync();
            }
            else
            {
                db.SaveChanges();
            }
        });

        (await host.RunAsync(db => db.Articles.AnyAsync(a => a.Id == 40))).ShouldBeTrue();
        host.Logs.Events.ShouldContain(e => e.EventId.Id == 1107 && e.Level == LogLevel.Critical);
    }

    // ------------------------------------------------------------ DAU-006 cascades

    [Fact]
    public async Task Rows_removed_by_a_database_cascade_are_not_audited_which_is_the_documented_limit()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await SeedShelfAsync(host);

        await host.RunAsync(async db =>
        {
            db.Shelves.Remove(await db.Shelves.SingleAsync());   // books not loaded
            await db.SaveChangesAsync();
            (await db.Books.CountAsync()).ShouldBe(0);
        });

        // README, "Known limitations": the database removed the books, EF never saw them.
        (await host.AuditsAsync()).Count(a => a.Action == AuditAction.Deleted).ShouldBe(1);
    }

    [Fact]
    public async Task Client_cascade_with_loaded_dependents_audits_every_removed_row()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await host.RunAsync(db =>
        {
            db.Crates.Add(new Crate { Id = 1, Bottles = [new Bottle { Id = 1 }, new Bottle { Id = 2 }] });
            return db.SaveChangesAsync();
        });

        await host.RunAsync(async db =>
        {
            db.Crates.Remove(await db.Crates.Include(c => c.Bottles).SingleAsync());
            await db.SaveChangesAsync();
        });

        var deleted = (await host.AuditsAsync()).Where(a => a.Action == AuditAction.Deleted).ToList();
        deleted.Count(a => a.EntityType.EndsWith(nameof(Bottle), StringComparison.Ordinal)).ShouldBe(2);
        deleted.Count(a => a.EntityType.EndsWith(nameof(Crate), StringComparison.Ordinal)).ShouldBe(1);
    }

    // ------------------------------------------------------------ DAU-008 AsNoTracking bulk source

    [Fact]
    public async Task An_audited_bulk_delete_over_an_AsNoTracking_query_with_a_shadow_key_succeeds()
    {
        await using var host = await CompletenessHost.CreateAsync();
        await SeedShelfAsync(host);

        await host.RunAsync(async (db, services) =>
        {
            var bulk = services.GetRequiredService<AuditedBulkOperations>();
            (await bulk.ExecuteDeleteAsync(db.Books.AsNoTracking().Where(b => b.Id <= 2), db)).ShouldBe(2);
        });

        var deleted = (await host.AuditsAsync()).Where(a => a.Action == AuditAction.Deleted).ToList();
        deleted.Count.ShouldBe(2);
        deleted.ShouldAllBe(a => a.OldValues!.Contains("\"ShelfId\":1"));
    }

    // ------------------------------------------------------------ DAU-004 id ordering

    [Fact]
    public void Version7_ids_increase_even_within_one_millisecond()
    {
        var ids = Enumerable.Range(0, 100_000).Select(_ => AuditIdGenerator.NewVersion7()).ToList();

        for (var i = 1; i < ids.Count; i++)
        {
            ids[i].CompareTo(ids[i - 1]).ShouldBePositive();
        }

        ids.ShouldAllBe(id => id.Version == 7 && id.Variant >= 8 && id.Variant <= 0xB);
        string.CompareOrdinal(ids[^1].ToString(), ids[0].ToString()).ShouldBePositive();
    }

    [Fact]
    public void SqlServer_sequential_ids_increase_in_SQL_Server_sort_order()
    {
        // SqlGuid compares exactly as SQL Server compares uniqueidentifier: bytes 10-15 first.
        var ids = Enumerable.Range(0, 100_000).Select(_ => new SqlGuid(AuditIdGenerator.NewSqlServerSequential())).ToList();

        for (var i = 1; i < ids.Count; i++)
        {
            ids[i].CompareTo(ids[i - 1]).ShouldBePositive();
        }

        // The reason this scheme exists: a version 7 GUID does not sort that way.
        var version7 = Enumerable.Range(0, 1_000).Select(_ => new SqlGuid(AuditIdGenerator.NewVersion7())).ToList();
        Enumerable.Range(1, version7.Count - 1).Count(i => version7[i].CompareTo(version7[i - 1]) < 0).ShouldBeGreaterThan(100);
    }

    [Fact]
    public void SqlServer_sequential_ids_from_separate_processes_sort_in_the_order_they_were_created()
    {
        // Review AUD-007: a counter seeded once at start-up sorted every id of an earlier-started
        // process below every id of a later one. Two sequences stand in for two processes.
        var t0 = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var processA = new ClockSequence();
        var processB = new ClockSequence();

        Guid[] created =
        [
            AuditIdGenerator.NewSqlServerSequential(processA.Next(t0)),
            AuditIdGenerator.NewSqlServerSequential(processB.Next(t0 + TimeSpan.TicksPerSecond)),
            AuditIdGenerator.NewSqlServerSequential(processA.Next(t0 + (2 * TimeSpan.TicksPerSecond))),
            AuditIdGenerator.NewSqlServerSequential(processB.Next(t0 + (3 * TimeSpan.TicksPerSecond))),
        ];

        created.OrderBy(id => new SqlGuid(id)).ShouldBe(created);
    }

    [Fact]
    public void The_clock_sequence_is_strictly_increasing_even_when_the_clock_stalls_or_steps_back()
    {
        var sequence = new ClockSequence();
        sequence.Next(1_000).ShouldBe(1_000);
        sequence.Next(1_000).ShouldBe(1_001);
        sequence.Next(500).ShouldBe(1_002);
        sequence.Next(5_000).ShouldBe(5_000);
    }

    [Theory]
    [InlineData(AuditIdGeneration.Automatic, AuditIdGeneration.Version7)]
    [InlineData(AuditIdGeneration.SqlServerSequential, AuditIdGeneration.SqlServerSequential)]
    [InlineData(AuditIdGeneration.Version7, AuditIdGeneration.Version7)]
    public async Task The_id_scheme_follows_the_provider_unless_configured(AuditIdGeneration configured, AuditIdGeneration expected)
    {
        await using var host = await CompletenessHost.CreateAsync();
        (await host.RunAsync(db => Task.FromResult(AuditIdGenerator.Resolve(db, configured)))).ShouldBe(expected);
    }

    [Fact]
    public async Task Records_sort_by_Id_in_the_order_they_were_written()
    {
        await using var host = await CompletenessHost.CreateAsync();
        for (var i = 1; i <= 50; i++)
        {
            var id = i;
            await host.RunAsync(db =>
            {
                db.Articles.Add(new Article { Id = id, Title = "t" });
                return db.SaveChangesAsync();
            });
        }

        // Sorted by the database, not the client: SQLite compares the stored GUID text.
        var byId = await host.RunAsync(db => db.Set<AuditEntry>().OrderBy(a => a.Id).Select(a => a.EntityId).ToListAsync());
        byId.ShouldBe(Enumerable.Range(1, 50).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    // ------------------------------------------------------------ helpers

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static Task<int> SeedShelfAsync(CompletenessHost host) => host.RunAsync(db =>
    {
        var shelf = new Shelf { Id = 1, Name = "s" };
        db.Shelves.Add(shelf);
        db.Books.AddRange(new Book { Id = 1, Name = "b1", Shelf = shelf }, new Book { Id = 2, Name = "b2", Shelf = shelf });
        return db.SaveChangesAsync();
    });

    private sealed class CompletenessHost : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        private CompletenessHost(SqliteConnection connection, ServiceProvider services, CapturingLoggerProvider logs)
        {
            _connection = connection;
            _services = services;
            Logs = logs;
        }

        public CapturingLoggerProvider Logs { get; }

        public static async Task<CompletenessHost> CreateAsync(
            Action<AuditOptions>? audit = null,
            Action<IAuditingBuilder>? builder = null,
            IInterceptor[]? before = null,
            IInterceptor[]? after = null)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();

            var logs = new CapturingLoggerProvider();
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
            var auditing = services.AddDataAuditing(o =>
            {
                o.SourceName = "tests";
                audit?.Invoke(o);
            });
            builder?.Invoke(auditing);

            services.AddDbContext<CompletenessContext>((sp, o) =>
            {
                o.UseSqlite(connection);
                if (before is not null)
                {
                    o.AddInterceptors(before);
                }

                o.AddDataAuditing(sp);
                if (after is not null)
                {
                    o.AddInterceptors(after);
                }
            });

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<CompletenessContext>().Database.EnsureCreatedAsync();
            }

            return new CompletenessHost(connection, provider, logs);
        }

        public async Task<T> RunAsync<T>(Func<CompletenessContext, Task<T>> work)
        {
            using var scope = _services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<CompletenessContext>());
        }

        public async Task RunAsync(Func<CompletenessContext, Task> work)
        {
            using var scope = _services.CreateScope();
            await work(scope.ServiceProvider.GetRequiredService<CompletenessContext>());
        }

        public async Task RunAsync(Func<CompletenessContext, IServiceProvider, Task> work)
        {
            using var scope = _services.CreateScope();
            await work(scope.ServiceProvider.GetRequiredService<CompletenessContext>(), scope.ServiceProvider);
        }

        /// <summary>Every record, in the order the ids say they were written.</summary>
        public Task<List<AuditEntry>> AuditsAsync() =>
            RunAsync(db => db.Set<AuditEntry>().AsNoTracking().OrderBy(a => a.Id).ToListAsync());

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    /// <summary>Counts every database command a context sends.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ThrowingSaveInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            Check(result);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Check(result));

        private InterceptionResult<int> Check(InterceptionResult<int> result)
        {
            if (Armed)
            {
                Armed = false;
                throw new InvalidOperationException("validation failed");
            }

            return result;
        }
    }

    private sealed class SuppressingSaveInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
    }

    private sealed class PassThroughCommandInterceptor : DbCommandInterceptor;

    private sealed class UnavailableSink : IAuditSink
    {
        public ValueTask WriteAsync(IReadOnlyList<AuditEntry> records, AuditWriteContext context, CancellationToken cancellationToken) =>
            throw new IOException("audit store down");

        public void Write(IReadOnlyList<AuditEntry> records, AuditWriteContext context) =>
            throw new IOException("audit store down");
    }

    private sealed class UnavailableFailureHandler : IAuditFailureHandler
    {
        public ValueTask OnAuditFailedAsync(IReadOnlyList<AuditEntry> records, Exception failure, CancellationToken cancellationToken) =>
            throw new IOException("dead-letter store also down");
    }
}

internal sealed class Article
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    public int[] Scores { get; set; } = [];
}

internal sealed class Shelf
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<Book> Books { get; set; } = [];
}

/// <summary>Its foreign key to <see cref="Shelf"/> is a shadow property.</summary>
internal sealed class Book
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public Shelf? Shelf { get; set; }
}

internal sealed class Crate
{
    public int Id { get; set; }

    public List<Bottle> Bottles { get; set; } = [];
}

internal sealed class Bottle
{
    public int Id { get; set; }

    public Crate? Crate { get; set; }
}

internal sealed class CompletenessContext(DbContextOptions<CompletenessContext> options) : DbContext(options)
{
    public DbSet<Article> Articles => Set<Article>();

    public DbSet<Shelf> Shelves => Set<Shelf>();

    public DbSet<Book> Books => Set<Book>();

    public DbSet<Crate> Crates => Set<Crate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Article>().Property(a => a.Id).ValueGeneratedNever();
        modelBuilder.Entity<Shelf>().Property(s => s.Id).ValueGeneratedNever();
        modelBuilder.Entity<Book>().Property(b => b.Id).ValueGeneratedNever();
        modelBuilder.Entity<Crate>().Property(c => c.Id).ValueGeneratedNever();
        modelBuilder.Entity<Bottle>().Property(b => b.Id).ValueGeneratedNever();

        modelBuilder.Entity<Shelf>().HasMany(s => s.Books).WithOne(b => b.Shelf).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<Crate>().HasMany(c => c.Bottles).WithOne(b => b.Crate).OnDelete(DeleteBehavior.ClientCascade);

        modelBuilder.ApplyAuditingConfiguration();
    }
}
