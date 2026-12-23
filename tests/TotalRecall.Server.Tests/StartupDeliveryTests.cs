// tests/TotalRecall.Server.Tests/StartupDeliveryTests.cs
//
// Each memory reaches the model once per session start (review item 9): the SessionStart hook
// records what it delivered (StartupDelivery) and session_start, given the token, leaves exactly
// that out. The properties that must hold: nothing is lost (every entry session_start would return
// is either in the hook's block, as the same text, or still in session_start's result), the upkeep
// still runs, and without a token nothing changes.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.Telemetry;
using TotalRecall.Server.Handlers;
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

    // ---- hook + session_start, end to end over one store ----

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

    /// <summary>A migrated in-memory store that has been through one session_start, as an installed one has.</summary>
    private static async Task<(Microsoft.Data.Sqlite.SqliteConnection, SqliteStore)> InstalledStore()
    {
        var conn = SqliteConnection.Open(":memory:");
        MigrationRunner.RunMigrations(conn);
        var store = new SqliteStore(conn);
        await NewLifecycle(store).EnsureInitializedAsync();
        return (conn, store);
    }

    private static void Pin(SqliteStore store, string id, string content)
    {
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));
        store.SetSticky(ContentType.Memory, id, true);
    }

    private static void Hot(SqliteStore store, string id, string content) =>
        store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(content, Id: id));

    [Fact]
    public async Task With_the_token_session_start_leaves_out_everything_the_hook_delivered()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            Hot(store, "h1", "HOT-BETA: staging is heron-stg-7.");
            Hot(store, "h2", "HOT-GAMMA: deploys go out on Mondays.");

            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: StartupDelivery.NewToken());
            var lifecycle = NewLifecycle(store);
            var full = await lifecycle.EnsureInitializedAsync();
            var deduped = lifecycle.WithoutDelivered(full, hook.Delivered.ToHashSet());

            foreach (var marker in new[] { "PIN-ALPHA", "HOT-BETA", "HOT-GAMMA" })
            {
                Assert.Contains(marker, hook.Text);
                Assert.Contains(marker, full.Context);
                Assert.DoesNotContain(marker, deduped.Context);
            }
            Assert.Contains("1 pinned directive(s) and 2 hot-tier memories", deduped.Context);
            Assert.True(deduped.Context.Length < full.Context.Length);

            // Everything but the context is the same result: upkeep, counts, hints.
            Assert.Equal(full with { Context = deduped.Context }, deduped);
            // The injection counts session_start keeps still include what the hook delivered.
            Assert.All(store.List(Tier.Hot, ContentType.Memory), e => Assert.Equal(1, e.TimesInjected));
        }
    }

    [Fact]
    public async Task Nothing_is_lost_when_the_hook_could_deliver_only_part_of_the_hot_tier()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            for (var i = 0; i < 40; i++)
                Hot(store, $"h{i:00}", $"HOT-{i:00}: " + string.Join(' ', Enumerable.Repeat("detail", 40)) + ". More detail follows here.");

            // A small cap: the hook delivers only some entries, some of them at a lower detail level.
            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, maxChars: 2_500, token: StartupDelivery.NewToken());
            var lifecycle = NewLifecycle(store);
            var full = await lifecycle.EnsureInitializedAsync();
            var deduped = lifecycle.WithoutDelivered(full, hook.Delivered.ToHashSet());

            Assert.True(hook.HotTruncated);
            Assert.True(hook.HotInjected > 0);
            // Every line session_start would have returned reaches the model: from the hook or from session_start.
            var lines = full.Context.Split('\n').Where(l => l.StartsWith("- ") || l.Contains("HOT-")).ToList();
            Assert.NotEmpty(lines);
            foreach (var line in lines)
                Assert.True(hook.Text.Contains(line) || deduped.Context.Contains(line), $"lost: {line}");
            Assert.True(deduped.Context.Length < full.Context.Length, "something was left out");
        }
    }

    [Fact]
    public async Task An_entry_edited_after_the_hook_ran_comes_back()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Hot(store, "h1", "HOT-BETA: staging is heron-stg-7.");
            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: StartupDelivery.NewToken());

            store.Update(Tier.Hot, ContentType.Memory, "h1", new UpdateEntryOpts { Content = "HOT-BETA: staging is heron-stg-8." });
            var lifecycle = NewLifecycle(store);
            var full = await lifecycle.EnsureInitializedAsync();
            var deduped = lifecycle.WithoutDelivered(full, hook.Delivered.ToHashSet());

            Assert.Contains("heron-stg-8", deduped.Context);
            Assert.Equal(full.Context, deduped.Context);
        }
    }

    // ---- the handler ----

    private static async Task<string> CallSessionStart(SessionStartHandler handler, string argsJson)
    {
        using var doc = JsonDocument.Parse(argsJson);
        var r = await handler.ExecuteAsync(doc.RootElement.Clone(), CancellationToken.None);
        using var result = JsonDocument.Parse(r.Content[0].Text);
        return result.RootElement.GetProperty("context").GetString()!;
    }

    [Fact]
    public async Task The_handler_leaves_out_the_delivered_block_only_for_a_known_token()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            Hot(store, "h1", "HOT-BETA: staging is heron-stg-7.");

            var token = StartupDelivery.NewToken();
            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: token);
            StartupDelivery.Write(_dataDir, token, hook.Delivered, Now);

            var handler = new SessionStartHandler(NewLifecycle(store),
                readDelivery: t => StartupDelivery.Read(_dataDir, t, Now));

            var withToken = await CallSessionStart(handler, $"{{\"delivered\":\"{token}\"}}");
            Assert.DoesNotContain("PIN-ALPHA", withToken);
            Assert.DoesNotContain("HOT-BETA", withToken);

            // The result is cached per process; each call decides on its own token.
            foreach (var args in new[] { "{}", "{\"delivered\":\"0123456789abcdef0123456789abcdef\"}", "{\"delivered\":\"../x\"}", "{\"delivered\":7}" })
            {
                var context = await CallSessionStart(handler, args);
                Assert.Contains("PIN-ALPHA", context);
                Assert.Contains("HOT-BETA", context);
            }
        }
    }

    [Fact]
    public async Task Without_a_reader_the_handler_ignores_the_token()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            var token = StartupDelivery.NewToken();
            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: token);
            StartupDelivery.Write(_dataDir, token, hook.Delivered, Now);

            var context = await CallSessionStart(new SessionStartHandler(NewLifecycle(store)), $"{{\"delivered\":\"{token}\"}}");

            Assert.Contains("PIN-ALPHA", context);
        }
    }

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

    // ---- the other parts of the rebuilt context ----

    private static void PinKnowledge(SqliteStore store, string id, string content)
    {
        store.Insert(Tier.Hot, ContentType.Knowledge, new InsertEntryOpts(content, Id: id));
        store.SetSticky(ContentType.Knowledge, id, true);
    }

    [Fact]
    public async Task Pinned_knowledge_is_left_out_when_delivered_and_comes_back_when_not()
    {
        var (conn, store) = await InstalledStore();
        using (conn)
        {
            Pin(store, "p1", "PIN-ALPHA: always use pnpm.");
            PinKnowledge(store, "k1", "KB-ONE: the API is versioned in the URL.");
            var hook = StartupContext.Render(store, ScopeHere(), tokenBudget: 4000, token: StartupDelivery.NewToken());
            Assert.Contains("KB-ONE", hook.Text);

            // Pinned after the hook ran: the hook never sent it.
            PinKnowledge(store, "k2", "KB-TWO: errors are RFC 9457 problem details.");
            var lifecycle = NewLifecycle(store);
            var full = await lifecycle.EnsureInitializedAsync();
            var deduped = lifecycle.WithoutDelivered(full, hook.Delivered.ToHashSet());

            Assert.DoesNotContain("PIN-ALPHA", deduped.Context);
            Assert.DoesNotContain("KB-ONE", deduped.Context);
            Assert.Contains(PinnedBlockRenderer.Header + "\n- KB-TWO: errors are RFC 9457 problem details.", deduped.Context);
            Assert.Contains("2 pinned directive(s) and 0 hot-tier memories", deduped.Context);
        }
    }

    private static BuildContextResult HotPart(params (string Id, string Text)[] rendered) => new()
    {
        Context = string.Join("\n", rendered.Select(r => r.Text)),
        InjectedIds = rendered.Select(r => r.Id).ToList(),
        CompactIds = Array.Empty<string>(),
        Rendered = rendered,
    };

    [Fact]
    public void The_skills_block_stays_last_and_is_never_left_out()
    {
        const string skills = "## Skills\n- deploy: ship the staging site";
        var hot = HotPart(("h1", "HOT-BETA: staging is heron-stg-7."), ("h2", "HOT-GAMMA: deploys go out on Mondays."));
        var delivered = new HashSet<StartupDelivery.Item> { new("h1", StartupDelivery.Sha("HOT-BETA: staging is heron-stg-7.")) };

        var context = StartupDelivery.ContextWithout(delivered, Array.Empty<Entry>(), hot, skills)!;

        Assert.EndsWith("HOT-GAMMA: deploys go out on Mondays.\n\n" + skills, context);
        Assert.DoesNotContain("HOT-BETA", context);
        Assert.Contains("0 pinned directive(s) and 1 hot-tier memory.", context);
        // Nothing delivered here: the caller keeps its own context, skills included.
        Assert.Null(StartupDelivery.ContextWithout(new HashSet<StartupDelivery.Item>(), Array.Empty<Entry>(), hot, skills));
    }

    [Fact]
    public void The_compact_footer_names_only_the_compact_entries_still_in_the_context()
    {
        // A hot part as BuildContext returns it when the budget pushed four entries into compact view.
        var rendered = new[] { ("h0", "HOT-00 in full") }
            .Concat(Enumerable.Range(1, 4).Select(i => ($"h{i}", $"[h{i}] HOT-{i:00} compact")))
            .ToArray();
        var compact = new[] { "h1", "h2", "h3", "h4" };
        var hot = HotPart(rendered) with
        {
            CompactIds = compact,
            CompactFooterShown = true,
        };
        StartupDelivery.Item ItemOf(string id) => new(id, StartupDelivery.Sha(rendered.Single(r => r.Item1 == id).Item2));

        // Two compact entries delivered: the footer lists the other two, and only those.
        var context = StartupDelivery.ContextWithout(new[] { "h1", "h2" }.Select(ItemOf).ToHashSet(), Array.Empty<Entry>(), hot, string.Empty)!;
        Assert.EndsWith("HOT-04 compact" + SessionLifecycle.BuildCompactFooter(new[] { "h3", "h4" }), context);
        Assert.Contains("2 entries in compact view", context);
        Assert.DoesNotContain("h1", context);
        Assert.DoesNotContain("h2", context);

        // Every compact entry delivered: no footer.
        context = StartupDelivery.ContextWithout(compact.Select(ItemOf).ToHashSet(), Array.Empty<Entry>(), hot, string.Empty)!;
        Assert.EndsWith("HOT-00 in full", context);
        Assert.DoesNotContain("compact view", context);

        // A hot part whose footer did not fit gets none after the rebuild either.
        context = StartupDelivery.ContextWithout(new[] { "h1" }.Select(ItemOf).ToHashSet(), Array.Empty<Entry>(), hot with { CompactFooterShown = false }, string.Empty)!;
        Assert.DoesNotContain("compact view", context);
    }
}
