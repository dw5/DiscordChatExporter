using System;
using System.Text.Json;
using AwesomeAssertions;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Web.Endpoints;
using DiscordChatExporter.Web.Services.Export;
using Xunit;

namespace DiscordChatExporter.Web.Tests;

public class ExportOptionsTests
{
    [Fact]
    public void Browser_dates_map_to_the_corresponding_snowflake_instants()
    {
        const string json = """
            {
              "guildId": "123",
              "options": {
                "after": "2025-03-01T10:00:00+02:00",
                "before": "2025-03-02T09:00:00.000Z"
              }
            }
            """;
        var request = JsonSerializer.Deserialize<ApiEndpoints.StartExportRequest>(
            json,
            JsonSerializerOptions.Web
        );
        var options = request!.Options!;

        var after = new DateTimeOffset(2025, 3, 1, 8, 0, 0, TimeSpan.Zero);
        options.AfterId.Should().Be(Snowflake.FromDate(after));
        options.BeforeId.Should().Be(Snowflake.FromDate(after.AddHours(25)));
    }

    [Fact]
    public void Missing_dates_leave_both_boundaries_open()
    {
        var options = new ExportOptions();
        options.AfterId.Should().BeNull();
        options.BeforeId.Should().BeNull();
    }
}
