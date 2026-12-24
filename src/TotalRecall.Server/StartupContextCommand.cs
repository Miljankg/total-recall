// src/TotalRecall.Server/StartupContextCommand.cs
//
// `total-recall startup-context --host claude-code`: the SessionStart hook
// backend that injects pinned directives and the hot tier directly
// (hooks/session-context/run.sh). Reads the hook payload from stdin for `cwd`
// (project scoping), renders StartupContext, and prints one host envelope.
//
// FAIL-SAFE like pinned-floor: any error prints "{}" and exits 0, and an empty
// store prints "{}" too. A SessionStart hook must never block a session.
//
// A PURE READER. It runs while the MCP server may be starting on the same file,
// so it never migrates, never writes and never waits long:
//   - the local SQLite file is read in every storage mode the MCP server keeps
//     its memories in that file (all but postgres); in postgres mode a leftover
//     file would be stale;
//   - the file is opened read-only with a short busy timeout;
//   - it prints "{}" unless the database is fully current: the latest schema
//     version, the TS-migration marker and the tier v2 flag. Anything else
//     (a TypeScript-era file, a 3.x database whose pins still sit in pinned_*,
//     a schema an engine update has not migrated yet) is left to session_start,
//     which migrates it and returns the memory as it does without this hook.
//
// Lives in Server (not Cli) because the hot-tier rendering is
// SessionLifecycle.BuildContext; the Host dispatches to it before CliApp.

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Json;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace TotalRecall.Server;

public static class StartupContextCommand
{
    public const string Name = "startup-context";

    public sealed record Settings(int TokenBudget, bool ProjectScoping, int MaxChars);

    /// <summary>How long a read waits on a lock before the hook gives up and prints "{}".</summary>
    public const int ReadBusyTimeoutMs = 2_000;

    /// <summary>Production entry: real config, real database.</summary>
    public static int Run(string[] args, TextReader input, TextWriter output)
    {
        try
        {
            var cfg = new ConfigLoader().LoadEffectiveConfig();
            return RunOnFile(args, input, output, ModeOf(cfg), ConfigLoader.GetDbPath(), SettingsOf(cfg), new ProjectResolver(),
                ConfigLoader.GetDataDir());
        }
        catch
        {
            try { output.WriteLine("{}"); } catch { }
            return 0;
        }
    }

    /// <summary>Test seam: a storage mode and a database file instead of the real config.</summary>
    /// <param name="dataDir">Where the delivery record goes (StartupDelivery); null writes none and names no token.</param>
    public static int RunOnFile(
        string[] args, TextReader input, TextWriter output,
        string mode, string dbPath, Settings settings, ProjectResolver resolver, string? dataDir = null)
    {
        try
        {
            if (!ReadsLocalStore(mode) || !File.Exists(dbPath))
            {
                output.WriteLine("{}");
                return 0;
            }
            using MsSqliteConnection conn = SqliteConnection.OpenReadOnly(dbPath, ReadBusyTimeoutMs);
            if (!IsCurrent(conn, mode))
            {
                output.WriteLine("{}");
                return 0;
            }
            return Run(args, input, output, new SqliteStore(conn), settings, resolver, dataDir);
        }
        catch
        {
            try { output.WriteLine("{}"); } catch { }
            return 0;
        }
    }

    /// <summary>
    /// Whether the MCP server keeps this mode's memories in the local SQLite file. Mirrors
    /// ServerComposition.OpenConfigured: postgres opens a remote database; cortex and git use the
    /// local file (and sync it elsewhere); any other value, a blank or unknown one included, falls
    /// through to the local store.
    /// </summary>
    internal static bool ReadsLocalStore(string mode) => mode != "postgres";

    /// <summary>
    /// True only for a database this engine would use as is: the latest schema version, the
    /// TS-migration marker (any value; it is a timestamp) and, except in cortex mode, the tier v2
    /// flag set to "1". The flag is written by the one-time data move that session_start runs only on
    /// a plain SqliteStore (SessionLifecycle.RunInit). Cortex mode's store is a RoutingStore, so its
    /// session_start never runs that move and lists the tables as they are; requiring the flag there
    /// would leave a database only ever used with cortex without the block for good.
    /// </summary>
    internal static bool IsCurrent(MsSqliteConnection conn, string mode)
    {
        if (!TableExists(conn, "_schema_version") || !TableExists(conn, "_meta")) return false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM _schema_version";
            if (cmd.ExecuteScalar() is not long version || version != MigrationRunner.LatestVersion) return false;
        }
        return MetaValue(conn, MigrationRunner.MigrationCompleteMarkerKey) is not null
            && (mode == "cortex" || MetaValue(conn, TierV2DataMigration.Flag) == "1");
    }

    private static bool TableExists(MsSqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() is not null;
    }

    private static string? MetaValue(MsSqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM _meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Test seam: everything injected.</summary>
    /// <param name="dataDir">Where the delivery record goes (StartupDelivery); null writes none and names no token.</param>
    public static int Run(
        string[] args, TextReader input, TextWriter output,
        IStore store, Settings settings, ProjectResolver resolver, string? dataDir = null)
    {
        try
        {
            if (ParseHost(args) != "claude-code")
            {
                // Only Claude Code is wired; other hosts keep their current behaviour.
                output.WriteLine("{}");
                return 0;
            }
            var cwd = ParseCwd(input.ReadToEnd());
            var project = resolver.Resolve(cwd ?? Environment.CurrentDirectory);
            var scope = PinnedScope.OptsFor(project, settings.ProjectScoping);
            var token = dataDir is null ? null : StartupDelivery.NewToken();
            var rendered = StartupContext.Render(store, scope, settings.TokenBudget, settings.MaxChars, token);
            if (token is not null)
            {
                try
                {
                    // The pins-too-large notice names the token too: its record carries the project.
                    if (rendered.Delivered.Count > 0 || rendered.PinsTooLarge)
                        StartupDelivery.Write(dataDir!, token, rendered.Delivered, project, DateTimeOffset.UtcNow);
                }
                catch
                {
                    // No record: send the block without a token, so session_start returns everything (a duplicate, not a loss).
                    rendered = StartupContext.Render(store, scope, settings.TokenBudget, settings.MaxChars);
                }
            }
            output.WriteLine(rendered.Text.Length == 0 ? "{}" : Envelope(rendered.Text));
            return 0;
        }
        catch
        {
            try { output.WriteLine("{}"); } catch { }
            return 0;
        }
    }

    internal static string Envelope(string additionalContext)
    {
        var sb = new StringBuilder();
        sb.Append("{\"hookSpecificOutput\":{\"hookEventName\":\"SessionStart\",\"additionalContext\":");
        JsonWriter.AppendString(sb, additionalContext);
        sb.Append("}}");
        return sb.ToString();
    }

    private static string ParseHost(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--host") return args[i + 1];
        return "claude-code";
    }

    private static string? ParseCwd(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("cwd", out var v)
                && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ModeOf(Core.Config.TotalRecallConfig cfg)
    {
        var storage = Microsoft.FSharp.Core.FSharpOption<Core.Config.StorageConfig>.get_IsSome(cfg.Storage) ? cfg.Storage.Value : null;
        return Core.SyncSetup.effectiveMode(
            storage?.Mode ?? Microsoft.FSharp.Core.FSharpOption<string>.None,
            storage?.ConnectionString ?? Microsoft.FSharp.Core.FSharpOption<string>.None);
    }

    private static Settings SettingsOf(Core.Config.TotalRecallConfig cfg)
    {
        var pinned = cfg.Tiers.Pinned;
        var scoping = !Microsoft.FSharp.Core.FSharpOption<Core.Config.PinnedTierConfig>.get_IsSome(pinned)
            || pinned.Value.ProjectScoping;
        var budget = cfg.Tiers.Hot.TokenBudget > 0 ? cfg.Tiers.Hot.TokenBudget : 4000;
        return new Settings(budget, scoping, StartupContext.DefaultMaxChars);
    }
}
