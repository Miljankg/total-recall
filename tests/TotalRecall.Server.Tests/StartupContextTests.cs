// tests/TotalRecall.Server.Tests/StartupContextTests.cs
//
// The SessionStart hook's direct memory injection (StartupContext +
// `startup-context`). The key claim: the hook injects the same pinned and
// hot-tier text session_start returns, without session_start's side effects,
// and within Claude Code's 10,000-character hook limit.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using Xunit;

public sealed class StartupContextTests
{
    private static (Microsoft.Data.Sqlite.SqliteConnection conn, SqliteStore store) NewStore()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        return (conn, new SqliteStore(conn));
    }

    private static void Pin(SqliteStore store, string id, string content)
    {
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));
        store.SetSticky(ContentType.Memory, id, true);
    }

    private static void Hot(SqliteStore store, string id, string content) =>
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));

    private sealed class NoCompactionLog : ICompactionLogReader
    {
        public long? GetLastActivityTimestampBefore(long beforeMs) => null;
        public IReadOnlyList<CompactionAnalyticsRow> GetAllForAnalytics(long? sinceTimestamp = null) => Array.Empty<CompactionAnalyticsRow>();
        public IReadOnlyList<CompactionMovementRow> GetRecentMovements(int limit) => Array.Empty<CompactionMovementRow>();
        public CompactionMovementRow? GetByTargetEntryId(string targetEntryId) => null;
    }

    private static ListEntriesOpts? ScopeHere() =>
        PinnedScope.OptsFor(new ProjectResolver().Resolve(Environment.CurrentDirectory), enabled: true);

    [Fact]
    public void Empty_store_renders_nothing()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            var r = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000);
            Assert.Equal(string.Empty, r.Text);
            Assert.Equal(0, r.PinnedCount);
            Assert.Equal(0, r.HotInjected);
        }
    }

    [Fact]
    public async Task Renders_the_same_pinned_and_hot_text_session_start_returns()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            SessionLifecycle NewLifecycle() => new(
                importers: new List<IImporter>(), store: store, compactionLog: new NoCompactionLog(),
                sessionId: "t-" + Guid.NewGuid().ToString("N"), nowMs: () => 1_000_000_000_000L,
                usageIndexer: null, storageMode: "sqlite", tokenBudget: 4000, maxEntries: 50,
                projectScoping: true, projectResolver: new ProjectResolver());

            // The first session_start on a database runs the one-time tier v2 migration, which
            // moves non-sticky hot rows to warm. A real install has done that long ago.
            await NewLifecycle().EnsureInitializedAsync();

            Pin(store, "p1", "Always answer in British English.");
            Hot(store, "h1", "The staging database is called heron-stg.");
            Hot(store, "h2", "Deploys go out on Tuesdays only.");

            var rendered = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000);
            var init = await NewLifecycle().EnsureInitializedAsync();

            Assert.Equal(StartupContext.Preamble + "\n\n" + init.Context, rendered.Text);
            Assert.Equal(1, rendered.PinnedCount);
            Assert.Equal(2, rendered.HotInjected);
            Assert.False(rendered.HotTruncated);
        }
    }

    [Fact]
    public void Pins_come_first_and_are_not_repeated_in_the_hot_part()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA");
            Hot(store, "h1", "HOT-BETA");

            var text = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000).Text;

            Assert.True(text.IndexOf(PinnedBlockRenderer.Header, StringComparison.Ordinal)
                < text.IndexOf("HOT-BETA", StringComparison.Ordinal));
            Assert.Equal(1, CountOf(text, "PIN-ALPHA"));
        }
    }

    [Fact]
    public void A_large_hot_tier_is_held_under_the_character_cap_and_pins_stay_whole()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            var pin = "Never push to main without a review. " + new string('x', 200);
            Pin(store, "p1", pin);
            for (var i = 0; i < 50; i++)
                Hot(store, $"h{i}", $"memory {i}: " + string.Join(' ', Enumerable.Repeat("detail", 60)));

            var r = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, maxChars: 9_000);

            Assert.True(r.Text.Length <= 9_000, $"{r.Text.Length} characters");
            Assert.Contains(pin, r.Text);
            Assert.True(r.HotTruncated);
            Assert.InRange(r.HotInjected, 1, 49);
        }
    }

    [Fact]
    public void The_default_cap_leaves_room_for_the_envelope_under_10000_characters()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            for (var i = 0; i < 50; i++)
                Hot(store, $"h{i}", $"memory {i} \"quoted\" \\ path: " + string.Join(' ', Enumerable.Repeat("detail", 60)));

            var text = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000).Text;
            var envelope = StartupContextCommand.Envelope(text);

            // Claude Code's limit is on the context string; the envelope is checked as an upper bound.
            Assert.True(envelope.Length < 10_000, $"{envelope.Length} characters");
        }
    }

    [Fact]
    public void Pins_larger_than_the_cap_send_only_a_notice_to_call_session_start()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            Pin(store, "p1", "FIRST-PIN " + new string('p', 6_000));
            Pin(store, "p2", "SECOND-PIN " + new string('q', 6_000));
            Hot(store, "h1", "HOT-GAMMA");

            var r = StartupContext.Render(store, ScopeHere(), tokenBudget: 100_000, maxChars: 9_000);

            Assert.True(r.PinsTooLarge);
            Assert.True(r.Text.Length <= 9_000, $"{r.Text.Length} characters");
            Assert.Contains("session_start", r.Text);
            Assert.Contains("2 pinned directive(s)", r.Text);
            Assert.DoesNotContain("FIRST-PIN", r.Text);
            Assert.DoesNotContain("HOT-GAMMA", r.Text);
            Assert.DoesNotContain(StartupContext.Preamble, r.Text);
            Assert.True(r.HotTruncated);
        }
    }

    [Fact]
    public void Pins_that_just_fit_go_out_whole()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            var pin = "FITS " + new string('p', 7_000);
            Pin(store, "p1", pin);

            var r = StartupContext.Render(store, ScopeHere(), tokenBudget: 100_000, maxChars: 9_000);

            Assert.False(r.PinsTooLarge);
            Assert.Contains(pin, r.Text);
            Assert.StartsWith(StartupContext.Preamble, r.Text);
            Assert.True(r.Text.Length <= 9_000, $"{r.Text.Length} characters");
        }
    }

    [Fact]
    public void The_preamble_still_asks_for_session_start()
    {
        Assert.Contains("Still call session_start", StartupContext.Preamble);
        Assert.DoesNotContain("do not need session_start", StartupContext.Preamble);
    }

    [Fact]
    public void Rendering_is_read_only()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            Pin(store, "p1", "PIN");
            Hot(store, "h1", "HOT");

            StartupContext.Render(store, ScopeHere(), tokenBudget: 4000);
            StartupContext.Render(store, ScopeHere(), tokenBudget: 4000);

            foreach (var e in store.List(Tier.Hot, ContentType.Memory))
            {
                Assert.Equal(0, e.TimesInjected);
                Assert.Equal(0, e.AccessCount);
            }
        }
    }

    // ---- the command ----

    private static (int code, string stdout) RunCommand(SqliteStore store, string stdin, params string[] args)
    {
        var output = new StringWriter();
        var code = StartupContextCommand.Run(
            args, new StringReader(stdin), output, store,
            new StartupContextCommand.Settings(4000, ProjectScoping: true, StartupContext.DefaultMaxChars),
            new ProjectResolver());
        return (code, output.ToString().Trim());
    }

    [Fact]
    public void Command_prints_a_Claude_Code_SessionStart_envelope()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            Pin(store, "p1", "Use pnpm, never npm — \"always\".");
            var (code, stdout) = RunCommand(store, "{\"cwd\":" + JsonSerializer.Serialize(Path.GetTempPath()) + "}",
                StartupContextCommand.Name, "--host", "claude-code");

            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(stdout);
            var hso = doc.RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("SessionStart", hso.GetProperty("hookEventName").GetString());
            Assert.Contains("Use pnpm, never npm — \"always\".", hso.GetProperty("additionalContext").GetString());
        }
    }

    [Fact]
    public void Command_prints_an_empty_object_for_an_empty_store_another_host_or_a_bad_payload()
    {
        var (conn, store) = NewStore();
        using (conn)
        {
            Assert.Equal((0, "{}"), RunCommand(store, "", StartupContextCommand.Name));

            Pin(store, "p1", "PIN");
            Assert.Equal((0, "{}"), RunCommand(store, "{}", StartupContextCommand.Name, "--host", "cursor"));

            var (code, stdout) = RunCommand(store, "not json", StartupContextCommand.Name);
            Assert.Equal(0, code);
            Assert.Contains("PIN", stdout);
        }
    }

    // ---- the command on a database file: a pure reader ----

    private sealed class TempDb : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "tr-startup-ctx-" + Guid.NewGuid().ToString("N"));
        public string Path_ => Path.Combine(Dir, "total-recall.db");
        public TempDb() => Directory.CreateDirectory(Dir);
        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    /// <summary>A database as an installed, current engine leaves it, with one pin.</summary>
    private static void SeedCurrent(string path, bool tierV2Flag = true, bool latestVersion = true)
    {
        using var conn = SqliteConnection.Open(path, pooling: false);
        MigrationRunner.RunMigrations(conn);
        Pin(new SqliteStore(conn), "p1", "PIN-ON-FILE");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = (tierV2Flag ? "INSERT INTO _meta (key, value) VALUES ('tier_v2_migrated', '1');" : "")
            + (latestVersion ? "" : "DELETE FROM _schema_version WHERE version = (SELECT MAX(version) FROM _schema_version);");
        if (cmd.CommandText.Length > 0) cmd.ExecuteNonQuery();
    }

    private static string RunOnFile(string mode, string path)
    {
        var output = new StringWriter();
        var code = StartupContextCommand.RunOnFile(
            new[] { StartupContextCommand.Name, "--host", "claude-code" },
            new StringReader("{\"cwd\":" + JsonSerializer.Serialize(Path.GetTempPath()) + "}"), output,
            mode, path, new StartupContextCommand.Settings(4000, ProjectScoping: true, StartupContext.DefaultMaxChars),
            new ProjectResolver());
        Assert.Equal(0, code);
        return output.ToString().Trim();
    }

    private static string Sha(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void A_current_database_file_is_read_and_left_unchanged()
    {
        using var db = new TempDb();
        SeedCurrent(db.Path_);
        var before = Sha(db.Path_);

        var stdout = RunOnFile("local", db.Path_);

        Assert.Contains("PIN-ON-FILE", stdout);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Equal(before, Sha(db.Path_));
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("git", true)]
    [InlineData("cortex", true)]
    [InlineData("", true)]        // the server falls through to the local store for these two
    [InlineData("Local", true)]
    [InlineData("postgres", false)]
    public void Only_modes_whose_store_is_the_local_file_are_read(string mode, bool read)
    {
        using var db = new TempDb();
        SeedCurrent(db.Path_);

        var stdout = RunOnFile(mode, db.Path_);

        if (read) Assert.Contains("PIN-ON-FILE", stdout);
        else Assert.Equal("{}", stdout);
    }

    [Fact]
    public void A_missing_file_prints_an_empty_object_and_creates_nothing()
    {
        using var db = new TempDb();
        Assert.Equal("{}", RunOnFile("local", db.Path_));
        Assert.False(File.Exists(db.Path_));
    }

    [Fact]
    public void A_typescript_era_database_prints_an_empty_object_and_is_left_unchanged()
    {
        using var db = new TempDb();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db.Path_};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE hot_memories (id TEXT PRIMARY KEY, content TEXT);"
                + "CREATE TABLE _meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
                + "INSERT INTO hot_memories VALUES ('t1', 'TS-ERA');";
            cmd.ExecuteNonQuery();
        }
        var before = Sha(db.Path_);

        Assert.Equal("{}", RunOnFile("local", db.Path_));

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Equal(before, Sha(db.Path_));
    }

    // session_start writes the flag only on a plain SqliteStore; in cortex mode it never runs the
    // data move and lists the tables as they are, so the hook does not wait for the flag there.
    [Theory]
    [InlineData("local", false)]
    [InlineData("git", false)]
    [InlineData("", false)]
    [InlineData("cortex", true)]
    public void A_database_without_the_tier_v2_flag_is_read_only_in_cortex_mode(string mode, bool read)
    {
        using var db = new TempDb();
        SeedCurrent(db.Path_, tierV2Flag: false);

        var stdout = RunOnFile(mode, db.Path_);

        if (read) Assert.Contains("PIN-ON-FILE", stdout);
        else Assert.Equal("{}", stdout);
    }

    [Fact]
    public void A_database_behind_the_latest_schema_prints_an_empty_object()
    {
        using var db = new TempDb();
        SeedCurrent(db.Path_, latestVersion: false);
        Assert.Equal("{}", RunOnFile("local", db.Path_));
    }

    [Fact]
    public void Another_connection_holding_the_write_lock_does_not_hold_the_hook_up()
    {
        using var db = new TempDb();
        SeedCurrent(db.Path_);
        using var writer = SqliteConnection.Open(db.Path_, pooling: false);
        using var tx = writer.BeginTransaction();
        using (var cmd = writer.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO _meta (key, value) VALUES ('held', 'x')";
            cmd.ExecuteNonQuery();
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var stdout = RunOnFile("local", db.Path_);
        watch.Stop();

        Assert.Contains("PIN-ON-FILE", stdout);
        Assert.True(watch.ElapsedMilliseconds < StartupContextCommand.ReadBusyTimeoutMs,
            $"{watch.ElapsedMilliseconds} ms");
        tx.Rollback();
    }

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }
}
