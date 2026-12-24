// src/TotalRecall.Infrastructure/Importers/ImportSwitch.cs
//
// TOTAL_RECALL_NO_IMPORT turns off everything that reads another tool's files into the store: the host
// importers (Claude Code, Copilot CLI, Cursor, Cline, OpenCode, Hermes), at session_start and in the
// import_host tool, project-docs ingest from the working directory, the usage indexer, and the skill
// import (session_start and skill_import_host), which reads skills from the user profile. It is for isolated runs, such as the startup-memory eval,
// whose store must hold only what the run seeded and nothing from the machine it runs on. The user
// profile those importers read cannot be redirected through the environment on Windows, so a switch
// is the only reliable way. Values follow TOTAL_RECALL_NO_UPDATE_CHECK.

using System;
using System.Collections.Generic;
using TotalRecall.Infrastructure.WhatsNew;

namespace TotalRecall.Infrastructure.Importers;

public static class ImportSwitch
{
    public const string EnvVar = "TOTAL_RECALL_NO_IMPORT";

    /// <summary>True when the value turns imports off: non-empty after trimming, and neither "0" nor "false".</summary>
    public static bool Off(string? value) => UpdateSettings.EnvDisablesCheck(value);

    /// <summary><paramref name="importers"/>, or an empty list when the environment turns imports off.</summary>
    public static List<T> Apply<T>(List<T> importers) =>
        Off(Environment.GetEnvironmentVariable(EnvVar)) ? new List<T>() : importers;
}
