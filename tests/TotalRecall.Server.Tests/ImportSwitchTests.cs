// tests/TotalRecall.Server.Tests/ImportSwitchTests.cs
//
// TOTAL_RECALL_NO_IMPORT (ImportSwitch) keeps another tool's files out of the store, as the
// startup-memory eval needs. Shown with project-docs ingest, the one importer a test can point at a
// directory of its own: a README in the server's working directory is ingested unless the switch is on.

namespace TotalRecall.Server.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TotalRecall.Infrastructure.Importers;
using TotalRecall.Infrastructure.WhatsNew;
using TotalRecall.TestSupport.Transcripts;
using Xunit;
using MsSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

[Collection("process-environment-console")]
public sealed class ImportSwitchTests : IDisposable
{
    private readonly Dictionary<string, string?> _saved = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tr-import-switch-" + Guid.NewGuid().ToString("N"));
    private readonly string _cwd = Environment.CurrentDirectory;

    public ImportSwitchTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "data"));
        Directory.CreateDirectory(Path.Combine(_dir, "project"));
        File.WriteAllText(Path.Combine(_dir, "project", "README.md"), "# Heron\n\nThe heron project keeps its builds in the quarry bucket.\n");
        Set("TOTAL_RECALL_HOME", Path.Combine(_dir, "data"));
        Set("TOTAL_RECALL_DB_PATH", null);
        Set(UpdateSettings.NoUpdateCheckEnvVar, "1");
        Environment.CurrentDirectory = Path.Combine(_dir, "project");
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _cwd;
        foreach (var (k, v) in _saved) Environment.SetEnvironmentVariable(k, v);
        MsSqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Set(string name, string? value)
    {
        if (!_saved.ContainsKey(name)) _saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private async Task<string[]> ImportersThatRan(string db)
    {
        using var handles = ServerComposition.OpenLocalForCatalog(db);
        Assert.True(handles.Registry.TryGet("session_start", out var handler));
        using var args = JsonDocument.Parse("{}");
        var result = await handler!.ExecuteAsync(args.RootElement, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Content[0].Text);
        return doc.RootElement.GetProperty("importSummary").EnumerateArray()
            .Select(r => r.GetProperty("tool").GetString()!).ToArray();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("yes", true)]
    public void The_value_follows_the_update_check_rule(string? value, bool off) =>
        Assert.Equal(off, ImportSwitch.Off(value));

    [BgeModelFact]
    public async Task Project_docs_are_ingested_unless_the_switch_is_on()
    {
        BgeModel.Require();

        Set(ImportSwitch.EnvVar, null);
        Assert.Contains("project-docs", await ImportersThatRan(Path.Combine(_dir, "data", "on.db")));
        MsSqliteConnection.ClearAllPools();

        Set(ImportSwitch.EnvVar, "1");
        Assert.Empty(await ImportersThatRan(Path.Combine(_dir, "data", "off.db")));
    }
}
