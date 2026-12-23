// src/TotalRecall.Server/StartupDelivery.cs
//
// What the SessionStart hook delivered, so session_start does not deliver it again.
//
// The hook (startup-context) renders pins and hot memories into the model's context. It writes a
// record of exactly what it sent under a random token, <dataDir>/startup-context/<token>.json, and
// its preamble asks the model to pass that token to session_start. session_start then leaves out of
// its context every entry whose text it would render is the text the hook delivered: same entry id,
// same SHA-256 of the rendered text. Anything else still comes back: an entry the hook never sent,
// one it sent at a lower detail level (summary, compact, truncated), one edited since. Unknown,
// expired, malformed or missing tokens change nothing. So the worst case is today's duplicate,
// never a lost memory.
//
// session_start rebuilds its context from the store as it is now, not from what it cached at its
// first call, so an entry edited, unpinned or deleted since then does not come back in its old form.
// A token works once (Take): a second session_start with it, after a compaction that kept the token
// but not the block, gets everything again.
//
// The record also holds the project the hook resolved from its payload's cwd, so session_start can
// scope pins the same way the hook did instead of by its own working directory.
//
// The token is the only thing read from the model: it must be exactly 32 lowercase hex characters,
// so it can never name a path outside the directory.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TotalRecall.Server;

public static partial class StartupDelivery
{
    public const string DirectoryName = "startup-context";

    /// <summary>How long a record is honoured, and how old a file must be before it is pruned.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);

    /// <summary>One delivered entry: its id and the SHA-256 (hex) of the exact text that was sent.</summary>
    public readonly record struct Item(string Id, string Sha);

    /// <summary>A record: the delivered items and the project the hook scoped pins by (null: none detected).</summary>
    public sealed record Delivery(IReadOnlySet<Item> Items, string? Project);

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex TokenPattern();

    public static bool IsToken(string? token) => token is not null && TokenPattern().IsMatch(token);

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>The text a pin is delivered as, inside PinnedBlockRenderer's block.</summary>
    public static string PinLine(string content) => "- " + content;

    public static string DirectoryFor(string dataDir) => Path.Combine(dataDir, DirectoryName);

    /// <summary>Write the record for <paramref name="token"/> atomically, and prune expired records. Throws on failure.</summary>
    public static void Write(string dataDir, string token, IReadOnlyCollection<Item> items, string? project, DateTimeOffset now)
    {
        if (!IsToken(token)) throw new ArgumentException("not a delivery token", nameof(token));
        var dir = DirectoryFor(dataDir);
        Directory.CreateDirectory(dir);
        Prune(dir, now);

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteNumber("createdAtMs", now.ToUnixTimeMilliseconds());
            if (project is null) w.WriteNull("project");
            else w.WriteString("project", project);
            w.WriteStartArray("items");
            foreach (var item in items)
            {
                w.WriteStartObject();
                w.WriteString("id", item.Id);
                w.WriteString("sha", item.Sha);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var path = Path.Combine(dir, token + ".json");
        var temp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(temp, buffer.ToArray());
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// The record for <paramref name="token"/>, or null when the token is malformed or unknown,
    /// the record is older than <see cref="MaxAge"/>, or it cannot be read. Never throws.
    /// </summary>
    public static Delivery? Read(string dataDir, string? token, DateTimeOffset now)
    {
        if (!IsToken(token)) return null;
        return ReadFile(Path.Combine(DirectoryFor(dataDir), token + ".json"), now);
    }

    /// <summary>
    /// <see cref="Read"/>, and the record is gone afterwards, so a token works once. The file is first
    /// moved to a name of its own, so two calls with the same token cannot both get it. Never throws.
    /// </summary>
    public static Delivery? Take(string dataDir, string? token, DateTimeOffset now)
    {
        if (!IsToken(token)) return null;
        var path = Path.Combine(DirectoryFor(dataDir), token + ".json");
        var claimed = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Move(path, claimed);
        }
        catch
        {
            return null; // unknown, or already taken
        }
        try
        {
            return ReadFile(claimed, now);
        }
        finally
        {
            try { File.Delete(claimed); } catch { /* Prune removes it after MaxAge */ }
        }
    }

    private static Delivery? ReadFile(string path, DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt32() != 1
                || !root.TryGetProperty("createdAtMs", out var created) || created.ValueKind != JsonValueKind.Number
                || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return null;
            var age = now - DateTimeOffset.FromUnixTimeMilliseconds(created.GetInt64());
            if (age > MaxAge || age < -TimeSpan.FromMinutes(5)) return null;
            string? project = null;
            if (root.TryGetProperty("project", out var p))
            {
                if (p.ValueKind == JsonValueKind.String) project = p.GetString();
                else if (p.ValueKind != JsonValueKind.Null) return null;
            }
            var set = new HashSet<Item>();
            foreach (var it in items.EnumerateArray())
            {
                if (it.ValueKind == JsonValueKind.Object
                    && it.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && it.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String)
                    set.Add(new Item(id.GetString()!, sha.GetString()!));
            }
            return new Delivery(set, project);
        }
        catch
        {
            return null;
        }
    }

    private static void Prune(string dir, DateTimeOffset now)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                var ours = (name.EndsWith(".json", StringComparison.Ordinal) && IsToken(name[..^5]))
                    || name.EndsWith(".tmp", StringComparison.Ordinal);
                if (!ours) continue;
                try
                {
                    if (now - File.GetLastWriteTimeUtc(file) > MaxAge) File.Delete(file);
                }
                catch { /* another process may hold or remove it */ }
            }
        }
        catch { /* pruning is best-effort */ }
    }

    /// <summary>
    /// The context session_start returns, rebuilt without what the hook delivered: the pinned block
    /// without delivered pins, the hot part without delivered entries, then the skills block, after a
    /// one-line note naming how much was left out (no note when nothing was). <paramref name="hot"/>
    /// must be BuildContext's result for the hot entries in <paramref name="pins"/>' store.
    /// </summary>
    public static string ContextWithout(
        IReadOnlySet<Item> delivered,
        IReadOnlyList<Core.Entry> pins,
        BuildContextResult hot,
        string skillsBlock)
    {
        var keptPins = new List<Core.Entry>();
        var droppedPins = 0;
        foreach (var p in pins)
        {
            if (delivered.Contains(new Item(p.Id, Sha(PinLine(p.Content))))) droppedPins++;
            else keptPins.Add(p);
        }
        var keptHot = new List<(string Id, string Text)>();
        var droppedHot = 0;
        foreach (var (id, text) in hot.Rendered)
        {
            if (delivered.Contains(new Item(id, Sha(text)))) droppedHot++;
            else keptHot.Add((id, text));
        }

        var pinBlock = string.Empty;
        if (keptPins.Count > 0)
        {
            var sb = new StringBuilder(Infrastructure.Memory.PinnedBlockRenderer.Header);
            foreach (var p in keptPins) sb.Append('\n').Append(PinLine(p.Content));
            pinBlock = sb.ToString();
        }

        var hotText = string.Join("\n", keptHot.ConvertAll(h => h.Text));
        if (hot.CompactFooterShown)
        {
            var keptIds = new HashSet<string>(keptHot.ConvertAll(h => h.Id));
            var compact = hot.CompactIds.Where(keptIds.Contains).ToList();
            hotText += SessionLifecycle.BuildCompactFooter(compact);
        }

        var note = droppedPins + droppedHot == 0
            ? string.Empty
            : $"Already in your context from the SessionStart hook, so not repeated here: "
                + $"{droppedPins} pinned directive(s) and {droppedHot} hot-tier memor{(droppedHot == 1 ? "y" : "ies")}.";
        var parts = new[] { note, pinBlock, hotText, skillsBlock };
        return string.Join("\n\n", Array.FindAll(parts, p => p.Length > 0));
    }
}
