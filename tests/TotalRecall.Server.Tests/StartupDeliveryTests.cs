// tests/TotalRecall.Server.Tests/StartupDeliveryTests.cs
//
// The delivery record the startup-context command writes (StartupDelivery): the token it names in
// its block, the ids and hashes of exactly what it rendered, and how a record is read back, expires
// and is pruned. A later change makes session_start read it.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using Xunit;

public sealed class StartupDeliveryTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "tr-delivery-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    public StartupDeliveryTests() => Directory.CreateDirectory(_dataDir);
    public void Dispose() { try { Directory.Delete(_dataDir, recursive: true); } catch { } }

    // ---- the record ----

    [Fact]
    public void A_written_record_reads_back()
    {
        var token = StartupDelivery.NewToken();
        var items = new[] { new StartupDelivery.Item("a", "1"), new StartupDelivery.Item("b", "2") };
        StartupDelivery.Write(_dataDir, token, items, "proj-a", Now);

        var read = StartupDelivery.Read(_dataDir, token, Now.AddMinutes(5));

        Assert.NotNull(read);
        Assert.Equal(items.ToHashSet(), read!.Items.ToHashSet());
        Assert.Equal("proj-a", read.Project);

        // No project detected: the record says so, and reads back as null.
        var none = StartupDelivery.NewToken();
        StartupDelivery.Write(_dataDir, none, items, null, Now);
        Assert.Null(StartupDelivery.Read(_dataDir, none, Now)!.Project);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../../etc/passwd")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")] // upper case is not what NewToken makes
    [InlineData("0123456789abcdef")]                 // too short
    [InlineData("0123456789abcdef0123456789abcdef")] // well formed but never written
    public void Malformed_or_unknown_tokens_read_as_nothing(string? token)
    {
        Assert.Null(StartupDelivery.Read(_dataDir, token, Now));
    }

    [Fact]
    public void Expired_and_corrupt_records_read_as_nothing()
    {
        var old = StartupDelivery.NewToken();
        StartupDelivery.Write(_dataDir, old, new[] { new StartupDelivery.Item("a", "1") }, null, Now);
        Assert.Null(StartupDelivery.Read(_dataDir, old, Now + StartupDelivery.MaxAge + TimeSpan.FromMinutes(1)));

        var corrupt = StartupDelivery.NewToken();
        File.WriteAllText(Path.Combine(StartupDelivery.DirectoryFor(_dataDir), corrupt + ".json"), "{\"v\":1,\"items\":");
        Assert.Null(StartupDelivery.Read(_dataDir, corrupt, Now));
    }

    [Fact]
    public void Writing_prunes_expired_records_and_nothing_else()
    {
        var dir = StartupDelivery.DirectoryFor(_dataDir);
        Directory.CreateDirectory(dir);
        var stale = Path.Combine(dir, StartupDelivery.NewToken() + ".json");
        var foreign = Path.Combine(dir, "notes.json");
        File.WriteAllText(stale, "{}");
        File.WriteAllText(foreign, "{}");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - StartupDelivery.MaxAge - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow - StartupDelivery.MaxAge - TimeSpan.FromHours(1));

        StartupDelivery.Write(_dataDir, StartupDelivery.NewToken(), Array.Empty<StartupDelivery.Item>(), null, DateTimeOffset.UtcNow);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(foreign));
    }

    // ---- helpers ----

    private sealed class NoCompactionLog : ICompactionLogReader
    {
        public long? GetLastActivityTimestampBefore(long beforeMs) => null;
        public IReadOnlyList<CompactionAnalyticsRow> GetAllForAnalytics(long? sinceTimestamp = null) => Array.Empty<CompactionAnalyticsRow>();
        public IReadOnlyList<CompactionMovementRow> GetRecentMovements(int limit) => Array.Empty<CompactionMovementRow>();
        public CompactionMovementRow? GetByTargetEntryId(string targetEntryId) => null;
    }

    internal static SessionLifecycle NewLifecycle(SqliteStore store) => new(
        importers: new List<IImporter>(), store: store, compactionLog: new NoCompactionLog(),
        sessionId: "t-" + Guid.NewGuid().ToString("N"), nowMs: () => 1_000_000_000_000L,
        usageIndexer: null, storageMode: "sqlite", tokenBudget: 4000, maxEntries: 50,
        projectScoping: true, projectResolver: new ProjectResolver());

    private static ListEntriesOpts? ScopeHere() =>
        PinnedScope.OptsFor(new ProjectResolver().Resolve(Environment.CurrentDirectory), enabled: true);

    private static void Pin(SqliteStore store, string id, string content)
    {
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));
        store.SetSticky(ContentType.Memory, id, true);
    }

    private static void Hot(SqliteStore store, string id, string content) =>
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));

    // ---- the command ----

    [Fact]
    public void The_command_names_the_token_it_wrote_a_record_for()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        using (conn)
        {
            var store = new SqliteStore(conn);
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");

            var output = new StringWriter();
            StartupContextCommand.Run(new[] { StartupContextCommand.Name }, new StringReader("{}"), output, store,
                new StartupContextCommand.Settings(4000, ProjectScoping: true, StartupContext.DefaultMaxChars),
                new ProjectResolver(), _dataDir);

            using var doc = JsonDocument.Parse(output.ToString());
            var ctx = doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
            var match = System.Text.RegularExpressions.Regex.Match(ctx, "delivered: \"([0-9a-f]{32})\"");
            Assert.True(match.Success, ctx);
            var read = StartupDelivery.Read(_dataDir, match.Groups[1].Value, DateTimeOffset.UtcNow);
            Assert.NotNull(read);
            Assert.Contains(new StartupDelivery.Item("p1", StartupDelivery.Sha("- PIN-ALPHA: always use pnpm.")), read!.Items);
            Assert.Equal(new ProjectResolver().Resolve(Environment.CurrentDirectory), read.Project);
        }
    }

    [Fact]
    public void The_pins_too_large_notice_names_a_token_whose_record_holds_the_project()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        using (conn)
        {
            var store = new SqliteStore(conn);
            Pin(store, "p1", "PIN-HUGE: " + string.Join(' ', Enumerable.Repeat("rule", 200)));

            var output = new StringWriter();
            StartupContextCommand.Run(new[] { StartupContextCommand.Name }, new StringReader("{}"), output, store,
                new StartupContextCommand.Settings(4000, ProjectScoping: true, MaxChars: 600),
                new ProjectResolver(), _dataDir);

            using var doc = JsonDocument.Parse(output.ToString());
            var ctx = doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
            Assert.DoesNotContain("PIN-HUGE", ctx);
            var match = System.Text.RegularExpressions.Regex.Match(ctx, "delivered: \"([0-9a-f]{32})\"");
            Assert.True(match.Success, ctx);
            var read = StartupDelivery.Read(_dataDir, match.Groups[1].Value, DateTimeOffset.UtcNow);
            Assert.NotNull(read);
            Assert.Empty(read!.Items);
            Assert.Equal(new ProjectResolver().Resolve(Environment.CurrentDirectory), read.Project);
        }
    }

    [Fact]
    public void When_the_record_cannot_be_written_the_block_names_no_token()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        using (conn)
        {
            var store = new SqliteStore(conn);
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            var notADirectory = Path.Combine(_dataDir, "file");
            File.WriteAllText(notADirectory, "x");

            var output = new StringWriter();
            StartupContextCommand.Run(new[] { StartupContextCommand.Name }, new StringReader("{}"), output, store,
                new StartupContextCommand.Settings(4000, ProjectScoping: true, StartupContext.DefaultMaxChars),
                new ProjectResolver(), notADirectory);

            var text = output.ToString();
            Assert.Contains("PIN-ALPHA", text);
            Assert.DoesNotContain("delivered:", text);
        }
    }

    [Fact]
    public void The_block_with_a_token_still_fits_the_cap()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        using (conn)
        {
            var store = new SqliteStore(conn);
            for (var i = 0; i < 50; i++)
                Hot(store, $"h{i}", $"memory {i}: " + string.Join(' ', Enumerable.Repeat("detail", 60)));
            var r = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: StartupDelivery.NewToken());
            Assert.True(StartupContextCommand.Envelope(r.Text).Length < 10_000);
        }
    }
}
