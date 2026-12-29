using System;
using System.Collections.Generic;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Exporting;

namespace DiscordChatExporter.Web.Services.Export;

public record ExportOptions
{
    // "active", "all", or "none"
    public string Threads { get; init; } = "all";

    public bool IncludeVoiceChannels { get; init; } = true;

    public bool DownloadMedia { get; init; } = true;

    public bool FormatMarkdown { get; init; } = true;

    public DateTimeOffset? After { get; init; }

    public DateTimeOffset? Before { get; init; }

    internal Snowflake? AfterId => After is { } a ? Snowflake.FromDate(a) : null;

    internal Snowflake? BeforeId => Before is { } b ? Snowflake.FromDate(b) : null;

    public int? ParallelLimit { get; init; }

    // When non-empty, only these channel IDs are exported (plus their threads). Empty = all.
    public IReadOnlyList<string> ChannelIds { get; init; } = [];

    public bool OnlyMyMessages { get; init; }

    // Counts apply only to OnlyMyMessages. Zero preserves the author-only export.
    public int ContextBefore { get; init; }

    public int ContextAfter { get; init; }

    internal bool HasContext => OnlyMyMessages && (ContextBefore > 0 || ContextAfter > 0);

    public IReadOnlyList<ExportFormat> Formats { get; init; } =
    [ExportFormat.HtmlDark, ExportFormat.Json];
}
