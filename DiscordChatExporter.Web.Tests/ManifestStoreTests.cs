using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exporting;
using DiscordChatExporter.Web.Services;
using DiscordChatExporter.Web.Services.Deletion;
using DiscordChatExporter.Web.Services.Export;
using DiscordChatExporter.Web.Services.Manifest;
using Xunit;

namespace DiscordChatExporter.Web.Tests;

public class ManifestStoreTests : IAsyncLifetime
{
    private string _dir = "";

    public ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "dce-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // best effort
        }
        return ValueTask.CompletedTask;
    }

    private ManifestStore Open() => ManifestStore.Create(Path.Combine(_dir, "m.db"));

    private static MessageRecord Msg(string id, string channel = "c1") =>
        new(
            id,
            channel,
            "author",
            "Author",
            DateTimeOffset.UnixEpoch,
            0,
            false,
            "content " + id,
            0,
            0,
            false,
            MessageDeleteStatus.None
        );

    [Theory]
    [InlineData("ooomomooo", 2, 1, "234567", "46")]
    [InlineData("ommooo", 0, 2, "2345", "23")]
    [InlineData("omooom", 1, 0, "1256", "26")]
    [InlineData("oooo", 2, 2, "", "")]
    public async Task Context_preserves_order_and_only_mine_are_deletion_candidates(
        string authors,
        int before,
        int after,
        string expectedIds,
        string expectedMine
    )
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "1", "Guild", "10", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        var channel = new Channel(
            new Snowflake(2),
            ChannelKind.GuildTextChat,
            new Snowflake(1),
            null,
            "chat",
            null,
            null,
            null,
            false,
            new Snowflake((ulong)authors.Length)
        );
        await store.UpsertChannelAsync(
            new ChannelRecord(
                "2",
                null,
                "chat",
                "chat",
                "",
                0,
                false,
                false,
                ChannelExportStatus.Complete,
                expectedIds.Length,
                null,
                0
            )
        );

        var options = new ExportOptions
        {
            OnlyMyMessages = true,
            ContextBefore = before,
            ContextAfter = after,
        };
        var source = authors
            .Select(
                (author, index) =>
                    Message.Parse(
                        JsonSerializer.SerializeToElement(
                            new
                            {
                                id = (index + 1).ToString(),
                                type = 0,
                                author = new
                                {
                                    id = author == 'm' ? "10" : "20",
                                    username = "user",
                                },
                                timestamp = DateTimeOffset.UtcNow,
                                content = "hello",
                            }
                        )
                    )
            )
            .ToAsyncEnumerable();

        var selected = GuildExportJob.SelectContext(source, new Snowflake(10), options);
        var ids = "";
        await foreach (var message in selected)
        {
            ids += message.Id.ToString();
            GuildExportJob.WriteMessage(store, channel, message).Should().BeTrue();
        }
        ids.Should().Be(expectedIds);
        await store.FlushAsync();

        var (_, channels, messages) = store.ReadPlanningSnapshot();
        messages.Should().HaveCount(expectedIds.Length);
        foreach (var message in messages)
            message.AuthorId.Should().Be(expectedMine.Contains(message.Id) ? "10" : "20");

        var plan = DeletionPlanner.BuildPlan(
            channels,
            messages,
            new DeletionCriteria { Scope = DeletionScope.Mine },
            "10"
        );
        plan.CandidateMessageIds.Should().BeEquivalentTo(expectedMine.Select(c => c.ToString()));
    }

    [Fact]
    public async Task Batched_writes_from_parallel_producers_all_land()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );

        Parallel.For(0, 1000, i => store.EnqueueMessage(Msg((1_000_000 + i).ToString())));

        await store.FlushAsync();

        var (_, _, total) = store.QueryMessages(null, null, null, null, 0, 10);
        total.Should().Be(1000);
    }

    [Fact]
    public async Task Keep_toggle_bumps_revision()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(Msg("1"));
        await store.FlushAsync();

        var before = store.GetManifestRevision();
        await store.SetKeepAsync("1", true);
        await store.FlushAsync();

        store.GetManifestRevision().Should().BeGreaterThan(before);
        store.GetMessage("1")!.Keep.Should().BeTrue();
    }

    [Fact]
    public async Task Plan_round_trips_with_items()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );

        await store.CreatePlanAsync("plan1", "{}", "me", "User", 5, ["1", "2", "3"]);
        await store.FlushAsync();

        var plan = store.GetPlan("plan1");
        plan.Should().NotBeNull();
        plan!.ManifestRevision.Should().Be(5);
        store.GetPlanItemIds("plan1").Should().BeEquivalentTo("1", "2", "3");
    }

    [Fact]
    public async Task Plan_membership_query_returns_only_the_requested_ids_in_the_plan()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        await store.CreatePlanAsync("plan1", "{}", "me", "User", 1, ["1", "2", "3"]);
        await store.FlushAsync();

        // Only "2" is both asked-for and in the plan; "4" isn't in the plan, "1"/"3" weren't asked.
        store.GetPlanItemsAmong("plan1", ["2", "4"]).Should().BeEquivalentTo(new[] { "2" });
        store.GetPlanItemsAmong("plan1", []).Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_status_is_persisted()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(Msg("1"));
        await store.FlushAsync();

        await store.SetMessageDeleteStatusAsync("1", MessageDeleteStatus.Deleted, null);
        await store.FlushAsync();

        store.GetMessage("1")!.DeleteStatus.Should().Be(MessageDeleteStatus.Deleted);
    }

    [Fact]
    public async Task Reexport_preserves_keep_flag()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(Msg("1"));
        await store.FlushAsync();
        await store.SetKeepAsync("1", true);
        await store.FlushAsync();

        // Re-enqueue the same message id (as a re-export would)
        store.EnqueueMessage(Msg("1"));
        await store.FlushAsync();

        store.GetMessage("1")!.Keep.Should().BeTrue();
    }

    [Fact]
    public async Task Message_attachments_round_trip_through_query()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(
            Msg("1") with
            {
                AttachmentCount = 2,
                Attachments =
                [
                    new AttachmentRecord(
                        "pic.png",
                        "pic-abcde.png",
                        "https://cdn/pic.png",
                        "image",
                        false
                    ),
                    new AttachmentRecord(
                        "clip.mp4",
                        "clip-12345.mp4",
                        "https://cdn/clip.mp4",
                        "video",
                        true
                    ),
                ],
            }
        );
        await store.FlushAsync();

        var (items, _, _) = store.QueryMessages(null, null, null, null, 0, 50);
        var msg = items.Single(m => m.Id == "1");
        msg.Attachments.Should().NotBeNull();
        msg.Attachments!.Should().HaveCount(2);
        msg.Attachments![0].LocalName.Should().Be("pic-abcde.png");
        msg.Attachments![0].Kind.Should().Be("image");
        msg.Attachments![1].IsSpoiler.Should().BeTrue();
    }

    [Fact]
    public async Task Stickers_and_forwarded_message_round_trip_through_query()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(
            Msg("1") with
            {
                Stickers = [new StickerRecord("wave", "https://cdn/stickers/1.png", true)],
                Forwarded = new ForwardedRecord(
                    "forwarded text",
                    [new StickerRecord("hi", "https://cdn/stickers/2.png", false)],
                    [
                        new AttachmentRecord(
                            "f.png",
                            "f-abc.png",
                            "https://cdn/f.png",
                            "image",
                            false
                        ),
                    ]
                ),
            }
        );
        await store.FlushAsync();

        var (items, _, _) = store.QueryMessages(null, null, null, null, 0, 50);
        var msg = items.Single(m => m.Id == "1");
        msg.Stickers.Should().ContainSingle(s => s.Name == "wave" && s.IsImage);
        msg.Forwarded.Should().NotBeNull();
        msg.Forwarded!.Content.Should().Be("forwarded text");
        msg.Forwarded.Stickers.Should().ContainSingle(s => s.Name == "hi" && !s.IsImage);
        msg.Forwarded.Attachments.Should().ContainSingle(a => a.LocalName == "f-abc.png");
    }

    [Fact]
    public async Task Reexport_replaces_attachment_rows()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        store.EnqueueMessage(
            Msg("1") with
            {
                Attachments = [new AttachmentRecord("a.png", "a.png", "u", "image", false)],
            }
        );
        await store.FlushAsync();
        store.EnqueueMessage(
            Msg("1") with
            {
                Attachments = [new AttachmentRecord("b.png", "b.png", "u2", "image", false)],
            }
        );
        await store.FlushAsync();

        var (items, _, _) = store.QueryMessages(null, null, null, null, 0, 50);
        items
            .Single(m => m.Id == "1")
            .Attachments!.Should()
            .ContainSingle(a => a.FileName == "b.png");
    }

    [Fact]
    public async Task Failed_assets_are_tracked_per_channel()
    {
        // The same URL failing in two channels must keep both rows, or media retry could promote
        // one channel to Complete while the other's backup is still missing (R4).
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        await store.RecordFailedAssetAsync("", "chanA", "https://cdn/x.png");
        await store.RecordFailedAssetAsync("", "chanB", "https://cdn/x.png");
        await store.FlushAsync();

        var failed = store.GetFailedAssets(onlyUnrecovered: true);
        failed.Select(f => f.ChannelId).Should().BeEquivalentTo("chanA", "chanB");
    }

    [Theory]
    [InlineData(2, true, ChannelExportStatus.CompleteMediaErrors)]
    [InlineData(1, false, ChannelExportStatus.CompleteMediaErrors)]
    [InlineData(1, true, ChannelExportStatus.Complete)]
    public async Task Media_retry_requires_all_original_failures_to_be_recovered(
        int failureCount,
        bool fileExists,
        ChannelExportStatus expected
    )
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        await store.UpsertChannelAsync(
            new ChannelRecord(
                "c1",
                null,
                "general",
                "Guild / general",
                "general",
                0,
                false,
                false,
                ChannelExportStatus.CompleteMediaErrors,
                1,
                null,
                failureCount
            )
        );

        // Simulate a retry interrupted after recording recovery but before updating the channel.
        const string url = "https://cdn.discordapp.com/attachments/1/2/file.png";
        var media = Directory.CreateDirectory(Path.Combine(_dir, "media"));
        var path = Path.Combine(media.FullName, ExportAssetDownloader.GetTargetFileName(url));
        if (fileExists)
            await File.WriteAllTextAsync(path, "recovered", TestContext.Current.CancellationToken);
        await store.RecordFailedAssetAsync("1", "c1", url);
        await store.SetFailedAssetRecoveredAsync(url, path);

        // A pending download elsewhere used to promote channels with lost rows. Seed the
        // downloader cache on disk so the retry never needs Discord.
        if (failureCount > 1)
        {
            const string other = "https://cdn.discordapp.com/attachments/3/4/other.png";
            var name = ExportAssetDownloader.GetTargetFileName(other);
            var cached = Path.Combine(media.FullName, name);
            await File.WriteAllTextAsync(cached, "cached", TestContext.Current.CancellationToken);
            await store.RecordFailedAssetAsync("", "c2", other);
        }

        var revision = store.GetManifestRevision();

        var retry = new MediaRetryJob(new DiscordClient("unused"), store, _dir);
        var job = new Job("job", JobKind.MediaRetry, "r");
        await retry.RunAsync(job, TestContext.Current.CancellationToken);

        store.GetChannels().Single().Status.Should().Be(expected);
        var change = expected == ChannelExportStatus.Complete ? 1 : 0;
        store.GetManifestRevision().Should().Be(revision + change);
    }

    [Fact]
    public async Task Planning_snapshot_returns_revision_channels_and_messages_together()
    {
        await using var store = Open();
        await store.InitRunAsync(
            new RunRecord("r", "g", "Guild", "me", "User", DateTimeOffset.UtcNow, null, "Json", 0)
        );
        await store.UpsertChannelAsync(
            new ChannelRecord(
                "c1",
                null,
                "general",
                "Guild / general",
                "general",
                0,
                false,
                false,
                ChannelExportStatus.Complete,
                2,
                null,
                0
            )
        );
        store.EnqueueMessage(Msg("1"));
        store.EnqueueMessage(Msg("2"));
        await store.FlushAsync();

        await store.SetKeepAsync("1", true);
        await store.FlushAsync();
        var expectedRevision = store.GetManifestRevision();

        var (revision, channels, messages) = store.ReadPlanningSnapshot();

        revision.Should().Be(expectedRevision);
        channels.Should().ContainSingle(c => c.Id == "c1");
        messages.Select(m => m.Id).Should().BeEquivalentTo("1", "2");
        messages.Single(m => m.Id == "1").Keep.Should().BeTrue();
    }
}
