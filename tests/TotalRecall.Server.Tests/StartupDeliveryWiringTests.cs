// tests/TotalRecall.Server.Tests/StartupDeliveryWiringTests.cs
//
// The SessionStart memory hook and session_start, wired as they ship: the hook's production entry
// (StartupContextCommand.Run, which reads config.toml and the data directory from the environment)
// and a session_start from the production composition (ServerComposition), whose delivery reader is
// the one Program's `serve` gets. StartupDeliveryTests covers each part with the parts injected; this
// file fails if the wiring between them breaks and the duplicate comes back.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Storage;
using TotalRecall.Infrastructure.WhatsNew;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

[Collection("process-environment-console")]
public sealed class StartupDeliveryWiringTests : IDisposable
{
    private const string Pin = "PIN-ALPHA: every commit message starts with [LRK-42].";
    private const string HotMemory = "HOT-BETA: the staging database is named heron-stg-7.";

    private readonly Dictionary<string, string?> _saved = new();
    private readonly ClaudeFixtureHome _home = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-delivery-wiring-" + Guid.NewGuid().ToString("N"));

    public StartupDeliveryWiringTests()
    {
        Directory.CreateDirectory(DataDir);
        var userHome = Path.Combine(_dir, "userhome");
        Directory.CreateDirectory(userHome);
        // Everything that locates a store or a host's files points into the temporary tree.
        Set("TOTAL_RECALL_HOME", DataDir);
        Set("TOTAL_RECALL_DB_PATH", null);
        Set("TOTAL_RECALL_HOST", null);
        Set(UpdateSettings.NoUpdateCheckEnvVar, "1");
        Set("HOME", userHome);
        Set("USERPROFILE", userHome);
        Set("CLAUDE_CONFIG_DIR", _home.Root);
        Set("PI_CODING_AGENT_DIR", Path.Combine(_dir, "pi-agent"));
        Set("PI_CODING_AGENT_SESSION_DIR", Path.Combine(_dir, "pi-sessions"));
        Set("XDG_CONFIG_HOME", Path.Combine(_dir, "xdg-config"));
        Set("XDG_DATA_HOME", Path.Combine(_dir, "xdg-data"));
        Set("HERMES_HOME", Path.Combine(_dir, "hermes"));
    }

    private string DataDir => Path.Combine(_dir, "data");
    private string Db => Path.Combine(DataDir, "total-recall.db");

    public void Dispose()
    {
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        _home.Dispose();
    }

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<JsonElement> Call(ServerCompositionHandles handles, string tool, string arguments)
    {
        Assert.True(handles.Registry.TryGet(tool, out var handler));
        using var args = JsonDocument.Parse(arguments);
        var result = await handler!.ExecuteAsync(args.RootElement, CancellationToken.None);
        Assert.NotEqual(true, result.IsError);
        using var doc = JsonDocument.Parse(Assert.Single(result.Content).Text);
        return doc.RootElement.Clone();
    }

    /// <summary>What the hook prints: the production entry, with the payload Claude Code sends on stdin.</summary>
    private static string RunHook()
    {
        var output = new StringWriter();
        var payload = Json(w => w.WriteString("cwd", Environment.CurrentDirectory));
        Assert.Equal(0, StartupContextCommand.Run(new[] { StartupContextCommand.Name, "--host", "claude-code" }, new StringReader(payload), output));
        MsSqliteConnection.ClearAllPools();
        return output.ToString().Trim();
    }

    private static string? ContextOf(string hookOutput)
    {
        using var doc = JsonDocument.Parse(hookOutput);
        return doc.RootElement.TryGetProperty("hookSpecificOutput", out var h)
            ? h.GetProperty("additionalContext").GetString()
            : null;
    }

    // ---- the real path ----

    [BgeModelFact]
    public async Task The_hook_and_a_new_servers_session_start_deliver_each_memory_once()
    {
        BgeModel.Require(); // the composition builds its own embedder: a missing model must still fail under CI

        // An installed store: one session_start (it migrates), then a pin and a hot memory stored over MCP.
        using (var handles = ServerComposition.OpenLocalForCatalog(Db))
        {
            await Call(handles, "session_start", "{}");
            await Call(handles, "memory_store", Json(w => { w.WriteString("content", Pin); w.WriteBoolean("pinned", true); }));
            await Call(handles, "memory_store", Json(w => { w.WriteString("content", HotMemory); w.WriteString("tier", "hot"); }));
        }
        MsSqliteConnection.ClearAllPools();

        // The hook delivers both, names a token and leaves a record for it in the data directory.
        var hook = ContextOf(RunHook());
        Assert.NotNull(hook);
        Assert.Contains(Pin, hook);
        Assert.Contains(HotMemory, hook);
        var match = Regex.Match(hook!, "delivered: \"([0-9a-f]{32})\"");
        Assert.True(match.Success, hook);
        var token = match.Groups[1].Value;
        Assert.True(File.Exists(Path.Combine(StartupDelivery.DirectoryFor(DataDir), token + ".json")));

        // A new server process, as Claude Code starts one: session_start with the token leaves both out.
        using (var handles = ServerComposition.OpenLocalForCatalog(Db))
        {
            var deduped = (await Call(handles, "session_start", Json(w => w.WriteString("delivered", token)))).GetProperty("context").GetString()!;
            Assert.DoesNotContain(Pin, deduped);
            Assert.DoesNotContain(HotMemory, deduped);
            Assert.StartsWith("Already in your context from the SessionStart hook, so not repeated here: 1 pinned directive(s) and 1 hot-tier memory.", deduped);

            // The token works once: the same token again returns both, and its record is gone.
            var again = (await Call(handles, "session_start", Json(w => w.WriteString("delivered", token)))).GetProperty("context").GetString()!;
            Assert.Contains(Pin, again);
            Assert.Contains(HotMemory, again);
            Assert.False(File.Exists(Path.Combine(StartupDelivery.DirectoryFor(DataDir), token + ".json")));

            // Without the token the same server returns both, as it does for every other host.
            var full = (await Call(handles, "session_start", "{}")).GetProperty("context").GetString()!;
            Assert.Contains(Pin, full);
            Assert.Contains(HotMemory, full);
        }
    }

    [Fact]
    public void The_host_sends_the_hooks_command_to_the_startup_context_entry_before_the_cli()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "TotalRecall.Host", "Program.cs")))
            root = root.Parent;
        Assert.NotNull(root);

        // The hook script runs `<engine> startup-context --host claude-code`.
        var script = File.ReadAllText(Path.Combine(root!.FullName, "hooks", "session-context", "run.sh"));
        Assert.Contains($"\"$engine\" {StartupContextCommand.Name} --host claude-code", script);

        // Program routes that word to the production entry, ahead of the CLI (which would reject it).
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "TotalRecall.Host", "Program.cs"));
        var dispatch = program.IndexOf("args[0] == TotalRecall.Server.StartupContextCommand.Name", StringComparison.Ordinal);
        var call = program.IndexOf("TotalRecall.Server.StartupContextCommand.Run(args, Console.In, Console.Out)", StringComparison.Ordinal);
        var cli = program.IndexOf("TotalRecall.Cli.CliApp.RunAsync(args)", StringComparison.Ordinal);
        Assert.True(dispatch >= 0 && call > dispatch && cli > call, "Program.cs must dispatch startup-context to StartupContextCommand.Run before the CLI");

        // The server's session_start takes delivery records (single use) from the data directory the hook writes them to.
        var composition = File.ReadAllText(Path.Combine(root.FullName, "src", "TotalRecall.Server", "ServerComposition.cs"));
        Assert.Contains("readDelivery: token => StartupDelivery.Take(Infrastructure.Config.ConfigLoader.GetDataDir(), token, DateTimeOffset.UtcNow)", composition);
    }

    // ---- the storage mode, read from config.toml ----

    /// <summary>An installed database in the data directory (migrated, through one session_start) holding one pin.</summary>
    private async Task InstalledDatabase()
    {
        var conn = SqliteConnection.Open(Db, pooling: false);
        using (conn)
        {
            MigrationRunner.RunMigrations(conn);
            var store = new SqliteStore(conn);
            await StartupDeliveryTests.NewLifecycle(store).EnsureInitializedAsync();
            store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(Pin, Id: "p1"));
            store.SetSticky(ContentType.Memory, "p1", true);
        }
        MsSqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData(null, true)]                                                                  // no config.toml: local
    [InlineData("[storage]\nmode = \"local\"\n", true)]
    [InlineData("[storage]\nmode = \"git\"\n", true)]
    [InlineData("[storage]\nmode = \"cortex\"\n", true)]
    [InlineData("[storage]\nmode = \"postgres\"\nconnection_string = \"Host=db.invalid\"\n", false)]
    [InlineData("[storage]\nconnection_string = \"Host=db.invalid\"\n", false)]              // a connection string alone means postgres
    public async Task The_hook_reads_the_storage_mode_from_config_toml(string? config, bool delivers)
    {
        await InstalledDatabase();
        if (config is not null) File.WriteAllText(Path.Combine(DataDir, "config.toml"), config);

        var output = RunHook();

        if (delivers)
            Assert.Contains(Pin, ContextOf(output));
        else
            Assert.Equal("{}", output);
    }

    // ---- a fresh database, set up by the real composition of each mode that reads the local file ----

    /// <summary>
    /// A database that only this mode's server has ever opened: the real composition runs one
    /// session_start, a pin is stored through its store, and then the hook runs. Cortex mode's store
    /// is a RoutingStore, so session_start never runs the tier v2 migration there and the flag is
    /// never written (review 2, item 1). The cortex address refuses connections, so nothing leaves
    /// the machine; git is a stand-in executable on the path the composition is given.
    /// </summary>
    [Theory]
    [InlineData("[storage]\nmode = \"local\"\n")]
    [InlineData("[storage]\nmode = \"git\"\n")]
    [InlineData("[storage]\nmode = \"cortex\"\n[cortex]\nurl = \"http://127.0.0.1:1\"\npat = \"test\"\n")]
    public async Task A_database_set_up_by_each_local_mode_gets_the_memory_block(string config)
    {
        var configPath = Path.Combine(DataDir, "config.toml");
        File.WriteAllText(configPath, config);
        var gitDir = Path.Combine(_dir, "gitbin");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, OperatingSystem.IsWindows() ? "git.exe" : "git"), "");

        using (var handles = ServerComposition.OpenConfigured(
            new ConfigLoader().LoadEffectiveConfig(configPath), Db, "assistant", gitDir))
        {
            Assert.True(handles.Registry.TryGet("session_start", out var sessionStart));
            var result = await sessionStart!.ExecuteAsync(null, CancellationToken.None);
            Assert.False(result.IsError ?? false);
            handles.Store.Insert(Tier.Hot, ContentType.Memory, new InsertEntryOpts(Pin, Id: "p1"));
            handles.Store.SetSticky(ContentType.Memory, "p1", true);
        }
        MsSqliteConnection.ClearAllPools();

        Assert.Contains(Pin, ContextOf(RunHook()));
    }
}
