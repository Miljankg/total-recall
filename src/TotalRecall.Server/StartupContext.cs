// src/TotalRecall.Server/StartupContext.cs
//
// The memory block a SessionStart hook injects directly, so pinned directives
// and hot-tier memories reach the model without depending on the model calling
// the `session_start` tool first.
//
// Same selection and rendering as SessionLifecycle.EnsureInitializedAsync
// (steps 3, 3a and 5): project-scoped sticky entries verbatim through
// PinnedBlockRenderer, then the non-sticky hot tier through BuildContext with
// the token budget the pins leave. Two differences, both on purpose:
//
//   - READ-ONLY. No warm sweep, no import sync, no times_injected update. A
//     hook runs before the MCP server's own session_start, and counting the
//     same injection twice would double the dead-weight demotion rate.
//
//   - CHARACTER CAP. Claude Code passes a hook's context to the model whole
//     only up to 10,000 characters (AGENTS.md, #231). The 4,000-token budget
//     is estimated as words x 0.75, which allows ~30,000 characters, so the
//     hot tier is also held to `maxChars`. Pins are never cut: when they do
//     not fit under the cap with the preamble, none of the block is sent, only
//     a short notice (PinsTooLargeNotice) to call session_start for them. A pin
//     that arrived in part would still be presented as a directive to follow.
//
// session_start is still called (the preamble says so): it syncs, imports,
// sweeps, counts injections and returns hints, none of which this block does.
// With a delivery token (StartupDelivery) the preamble asks the model to pass
// it, and session_start then leaves out exactly what this block delivered.

using System;
using System.Collections.Generic;
using TotalRecall.Core;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Storage;

namespace TotalRecall.Server;

public static class StartupContext
{
    public const string Preamble =
        "total-recall memory, loaded by the SessionStart hook: pinned directives first (always follow them), "
        + "then hot-tier memories. Use them from your first reply. Still call session_start as your startup "
        + "instructions say: it syncs and maintains the memory store and returns hints.";

    /// <summary>The preamble, with the request to pass <paramref name="token"/> to session_start when there is one.</summary>
    public static string PreambleFor(string? token) => token is null
        ? Preamble
        : Preamble + $" When you call it, pass the argument delivered: \"{token}\" so it does not repeat this block.";

    /// <summary>
    /// Sent in place of the block when the pinned directives alone do not fit under the cap. With a token,
    /// session_start scopes the pins by the project in the hook's record, so it returns the ones meant here.
    /// </summary>
    public static string PinsTooLargeNotice(int pinnedCount, int pinnedChars, string? token = null) =>
        $"total-recall: {pinnedCount} pinned directive(s) ({pinnedChars:N0} characters) are too large for the "
        + "SessionStart hook to load. Call session_start before your first reply"
        + (token is null ? "" : $", with the argument delivered: \"{token}\"")
        + ": it returns them, and pinned directives must always be followed.";

    /// <summary>Under Claude Code's 10,000-character hook limit, with room for the JSON envelope.</summary>
    public const int DefaultMaxChars = 9_000;

    /// <param name="PinsTooLarge">The pins did not fit under the cap: <see cref="Text"/> is the notice.</param>
    /// <param name="Delivered">Every entry in <see cref="Text"/>, with the SHA-256 of the exact text it went out as.</param>
    public sealed record Result(
        string Text, int PinnedCount, int HotInjected, bool HotTruncated, bool PinsTooLarge = false,
        IReadOnlyList<StartupDelivery.Item>? Delivered = null)
    {
        public IReadOnlyList<StartupDelivery.Item> Delivered { get; init; } = Delivered ?? Array.Empty<StartupDelivery.Item>();
    }

    /// <param name="pinScope">The project scope from <see cref="PinnedScope.OptsFor"/>; null = no scoping.</param>
    /// <param name="tokenBudget">The configured hot-tier budget (tiers.hot.token_budget).</param>
    /// <param name="maxChars">The most characters the returned text may hold.</param>
    /// <param name="token">A delivery token to name in the preamble (<see cref="StartupDelivery"/>); null for none.</param>
    public static Result Render(IStore store, ListEntriesOpts? pinScope, int tokenBudget, int maxChars = DefaultMaxChars, string? token = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var preamble = PreambleFor(token);

        var stickyOpts = (pinScope ?? new ListEntriesOpts()) with { StickyOnly = true };
        var pinnedMemories = store.List(Tier.Hot, ContentType.Memory, stickyOpts);
        var pinnedKnowledge = store.List(Tier.Hot, ContentType.Knowledge, stickyOpts);
        var (pinnedBlock, _) = PinnedBlockRenderer.Render(pinnedMemories, pinnedKnowledge);
        var pinnedCount = pinnedMemories.Count + pinnedKnowledge.Count;

        var hotEntries = store.List(Tier.Hot, ContentType.Memory, new ListEntriesOpts { ExcludeSticky = true });

        if (pinnedBlock.Length > 0 && preamble.Length + 2 + pinnedBlock.Length > maxChars)
        {
            var notice = PinsTooLargeNotice(pinnedCount, pinnedBlock.Length, token);
            return new Result(notice.Length <= maxChars ? notice : string.Empty, pinnedCount, 0,
                HotTruncated: hotEntries.Count > 0, PinsTooLarge: true);
        }

        // What is left for the hot tier, in both units.
        var pinnedTokens = pinnedBlock.Length > 0 ? SessionLifecycle.HeuristicEstimateTokens(pinnedBlock) : 0;
        var hotTokenBudget = Math.Max(0, tokenBudget - pinnedTokens);
        var fixedChars = preamble.Length + (pinnedBlock.Length > 0 ? pinnedBlock.Length + 2 : 0) + 2;
        var hotCharBudget = Math.Max(0, maxChars - fixedChars);

        var hot = string.Empty;
        var hotInjected = 0;
        var hotTruncated = false;
        IReadOnlyList<(string Id, string Text)> hotRendered = Array.Empty<(string, string)>();
        if (hotEntries.Count > 0 && hotTokenBudget > 0 && hotCharBudget > 0)
        {
            // Budget in characters; an entry's cost is the larger of its length and its token
            // estimate scaled into characters, so both the cap and the token budget hold.
            var scale = (double)hotCharBudget / hotTokenBudget;
            int Estimate(string s) =>
                Math.Max(s.Length, (int)Math.Ceiling(SessionLifecycle.HeuristicEstimateTokens(s) * scale));

            var built = SessionLifecycle.BuildContext(hotEntries, new BuildContextOptions
            {
                TokenBudget = hotCharBudget,
                EstimateTokens = Estimate,
            });
            hot = built.Context;
            hotInjected = built.InjectedIds.Count;
            hotTruncated = built.Truncated;
            hotRendered = built.Rendered;
        }
        else if (hotEntries.Count > 0)
        {
            hotTruncated = true;
        }

        var parts = new List<string>(2);
        if (pinnedBlock.Length > 0) parts.Add(pinnedBlock);
        if (hot.Length > 0) parts.Add(hot);
        if (parts.Count == 0) return new Result(string.Empty, pinnedCount, hotInjected, hotTruncated);

        var delivered = new List<StartupDelivery.Item>(pinnedCount + hotRendered.Count);
        foreach (var p in pinnedMemories) delivered.Add(new(p.Id, StartupDelivery.Sha(StartupDelivery.PinLine(p.Content))));
        foreach (var p in pinnedKnowledge) delivered.Add(new(p.Id, StartupDelivery.Sha(StartupDelivery.PinLine(p.Content))));
        foreach (var (id, text) in hotRendered) delivered.Add(new(id, StartupDelivery.Sha(text)));
        var full = preamble + "\n\n" + string.Join("\n\n", parts);
        return new Result(full, pinnedCount, hotInjected, hotTruncated, Delivered: delivered);
    }
}
