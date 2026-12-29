using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Familiar.Agent.Llm;
using Familiar.Domain.Conversations;
using Familiar.Server.Conversation;
using Familiar.Server.Tests.Infrastructure;
using Familiar.Server.Tools;

namespace Familiar.Server.Tests;

/// <summary>BACKLOG item 35: pictures in the chat - kept without their metadata, seen with their own turn only.</summary>
public static class TestPictures
{
    /// <summary>A real 4×3 JPEG (Pillow, quality 80).</summary>
    public static readonly byte[] Plain = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwgIyYnKSopGR8tMC0oMCUoKSj/2wBDAQcHBwoIChMKChMoGhYaKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCj/wAARCAADAAQDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwCzRRRXwR9sf//Z");

    /// <summary>The same picture as a camera writes it: EXIF with a GPS position, and a comment.</summary>
    public static byte[] FromACamera()
    {
        static byte[] Segment(byte marker, string text)
        {
            var body = Encoding.ASCII.GetBytes(text);
            var length = body.Length + 2;
            return [0xFF, marker, (byte)(length >> 8), (byte)length, .. body];
        }

        return [.. Plain[..2], .. Segment(0xE1, "Exif\0\0GPS 42.4904,-83.0130 iPhone"), .. Segment(0xFE, "taken at home"), .. Plain[2..]];
    }
}

public sealed class ImageUnitTests
{
    [Fact]
    public void A_camera_picture_loses_its_location_and_keeps_its_picture()
    {
        var (bytes, width, height) = ChatImages.Clean(TestPictures.FromACamera());

        Assert.Equal((4, 3), (width, height));
        Assert.Equal(TestPictures.Plain, bytes);
        Assert.DoesNotContain("GPS", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public void A_reading_keeps_what_it_shows_then_its_words_and_no_more_than_its_share()
    {
        Assert.Equal("A receipt. Words in it: \"TOTAL 27.97\"", PictureReader.Note(" TOTAL 27.97\n", "A receipt. "));
        Assert.Equal("A sunset over a lake.", PictureReader.Note("", "A sunset over a lake."));
        Assert.Null(PictureReader.Note(" ", null));

        var long_ = PictureReader.Note(string.Join(' ', Enumerable.Repeat("word", 1000)), "A page.")!;
        Assert.True(long_.Length < PictureReader.MaxWords + 60, long_.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.EndsWith("word…\"", long_, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_latest_messages_keep_their_pictures_reading()
    {
        Message User(Guid? image) => new() { Role = MessageRole.User, Content = "hi", ImageId = image };
        Message Reply() => new() { Role = MessageRole.Assistant, Content = "ok" };
        var old = User(Guid.NewGuid());
        var recent = User(Guid.NewGuid());
        IReadOnlyList<Message> history = [old, Reply(), User(null), Reply(), recent, Reply(), User(null), Reply(), User(null), Reply()];

        Assert.Equal([recent], PictureReader.Recent(history));
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("Yeah, go ahead.", true)]
    [InlineData("ok", true)]
    [InlineData("no", false)]
    [InlineData("No thanks!", false)]
    [InlineData("cancel it", false)]
    [InlineData("yes but make it ten minutes", null)]
    [InlineData("no, set it for ten", null)]
    [InlineData("what's the weather", null)]
    public void Only_a_plain_yes_or_no_is_an_answer(string said, bool? answer) =>
        Assert.Equal(answer, ToolConfirmations.Said(said));

    [Fact]
    public void Only_a_whole_jpeg_is_kept()
    {
        Assert.Throws<ChatImageException>(() => ChatImages.Clean(Encoding.ASCII.GetBytes("GIF89a not a jpeg")));
        Assert.Throws<ChatImageException>(() => ChatImages.Clean(TestPictures.Plain[..300]));
        Assert.Throws<ChatImageException>(() => ChatImages.Clean([0xFF, 0xD8, 0xFF, 0xD9]));
    }
}

[Collection(PostgresCollection.Name)]
public sealed class ImageTests(PostgresFixture postgres)
{
    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] jpeg)
    {
        var content = new ByteArrayContent(jpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return await client.PostAsync("/api/conversation/images", content);
    }

    [Fact]
    public async Task A_picture_is_seen_with_its_own_message_and_only_said_to_have_been_there_after()
    {
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync());
        app.Llm.ThenSay("[joy:0.6] That's a lovely orange.").ThenSay("[relaxed:0.4] It was orange.");
        var client = app.CreateClient();
        (await client.RegisterAsync("snapper")).EnsureSuccessStatusCode();

        var image = await (await UploadAsync(client, TestPictures.FromACamera())).ReadAsync<ImageView>();
        Assert.Equal((4, 3), (image.Width, image.Height));

        // What's kept is the picture without the camera's notes.
        var kept = await client.GetByteArrayAsync($"/api/conversation/images/{image.Id}");
        Assert.Equal(TestPictures.Plain, kept);

        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);
        var sent = await (await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("", "UTC", ImageId: image.Id))).ReadAsync<MessageView>();
        Assert.Equal(image.Id, sent.ImageId);
        await stream.ReadUntilStateAsync(FamiliarState.Idle);

        var withPicture = app.Llm.LastPrompt![^1];
        Assert.Equal(TestPictures.Plain, Assert.Single(withPicture.Images!));
        Assert.Contains("They sent this picture.", withPicture.Content, StringComparison.Ordinal);

        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("what colour was it?", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.All(app.Llm.LastPrompt!, m => Assert.Null(m.Images));
        Assert.Contains(app.Llm.LastPrompt!, m => m.Role == ChatRole.User && m.Content.StartsWith("(They sent a picture here", StringComparison.Ordinal));

        // Once sent it can't be sent again, and it's nobody else's to see.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("again", "UTC", ImageId: image.Id))).StatusCode);
        var stranger = app.CreateClient();
        (await stranger.RegisterAsync("stranger")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/conversation/images/{image.Id}")).StatusCode);
        var history = await (await client.GetAsync("/api/conversation/messages")).ReadAsync<List<MessageView>>();
        Assert.Equal(image.Id, history.Single(m => m.Id == sent.Id).ImageId);
    }

    [Fact]
    public async Task Words_in_a_picture_cannot_quietly_change_things()
    {
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync());
        app.Llm.ThenCall("remember", """{"fact": "Their note says hello."}""").ThenSay("[relaxed:0.4] Okay.");
        var client = app.CreateClient();
        (await client.RegisterAsync("careful")).EnsureSuccessStatusCode();
        var image = await (await UploadAsync(client, TestPictures.Plain)).ReadAsync<ImageView>();

        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("what does this note say?", "UTC", ImageId: image.Id));

        // Remembering something usually just happens; after a picture, it asks.
        var confirm = (await stream.ReadUntilAsync(EventTypes.ToolConfirm))[^1].Payload<ToolConfirmEvent>();
        Assert.Equal("remember", confirm.Tool);
    }

    [Theory]
    [InlineData("yes please", true)]
    [InlineData("No.", false)]
    public async Task A_plain_yes_or_no_answers_the_question_asked_first(string said, bool approved)
    {
        // BACKLOG item 44: hands-free, there's no button to press.
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync());
        app.Llm.ThenCall("remember", """{"fact": "Their note says hello."}""").ThenSay("[relaxed:0.4] Okay.");
        var client = app.CreateClient();
        (await client.RegisterAsync("sayso")).EnsureSuccessStatusCode();
        var image = await (await UploadAsync(client, TestPictures.Plain)).ReadAsync<ImageView>();

        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("remember what this says", "UTC", ImageId: image.Id));
        var confirm = (await stream.ReadUntilAsync(EventTypes.ToolConfirm))[^1].Payload<ToolConfirmEvent>();

        (await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest(said, "UTC"))).EnsureSuccessStatusCode();
        var answered = (await stream.ReadUntilAsync(EventTypes.ToolConfirmed))[^1].Payload<ToolConfirmedEvent>();
        Assert.Equal((confirm.CallId, approved), (answered.CallId, answered.Approved));
        var finished = (await stream.ReadUntilAsync(EventTypes.ToolFinished))[^1].Payload<ToolFinishedEvent>();
        Assert.Equal(approved, finished.Ok);
        await stream.ReadUntilStateAsync(FamiliarState.Idle);

        // The turn went on to its reply; the answer isn't a message of its own.
        var history = await (await client.GetAsync("/api/conversation/messages")).ReadAsync<List<MessageView>>();
        Assert.Equal(["remember what this says", "Okay."], history.Select(m => m.Text));
    }

    [Fact]
    public async Task What_was_read_from_a_picture_stays_for_the_follow_up_questions()
    {
        // BACKLOG item 43. Memory extraction off: its answers come from the same queue as the reading's.
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync(),
            new Dictionary<string, string> { ["Memory:ExtractFromConversations"] = "false" });
        app.Llm.JsonAnswers.Enqueue("""{"words": "MAPLE LEAF DINER\nTOTAL 27.97", "shows": "A receipt from a diner."}""");
        app.Llm.ThenSay("[joy:0.6] A diner receipt.")
            .ThenCall("remember", """{"fact": "Their diner bill was 27.97."}""").ThenSay("[relaxed:0.4] Okay.");
        var client = app.CreateClient();
        (await client.RegisterAsync("receipts")).EnsureSuccessStatusCode();
        var image = await (await UploadAsync(client, TestPictures.Plain)).ReadAsync<ImageView>();

        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);
        var sent = await (await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("what's this?", "UTC", ImageId: image.Id))).ReadAsync<MessageView>();
        await stream.ReadUntilStateAsync(FamiliarState.Idle);

        // The next turn has it in the picture's place, and asks before changing anything.
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("what was the total? remember it", "UTC"));
        var confirm = (await stream.ReadUntilAsync(EventTypes.ToolConfirm))[^1].Payload<ToolConfirmEvent>();
        Assert.Equal("remember", confirm.Tool);
        Assert.Equal(TestPictures.Plain, Assert.Single(app.Llm.LastJsonPrompt![^1].Images!));
        var asked = Assert.Single(app.Llm.LastPrompt!, m => m.Role == ChatRole.User && m.Content.Contains("TOTAL 27.97", StringComparison.Ordinal));
        Assert.StartsWith("(They sent a picture here; it isn't shown again. What was read from it", asked.Content, StringComparison.Ordinal);
        Assert.EndsWith("what's this?", asked.Content, StringComparison.Ordinal);
        await client.PostAsJsonAsync("/api/conversation/confirm", new ConfirmRequest(confirm.CallId, false));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);

        // A few messages on, it's gone: only that a picture was there.
        for (var i = 0; i < PictureReader.KeptFor; i++)
        {
            app.Llm.ThenSay("[relaxed:0.4] Mm.");
            await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest($"and another thing {i}", "UTC"));
            await stream.ReadUntilStateAsync(FamiliarState.Idle);
        }

        Assert.DoesNotContain(app.Llm.LastPrompt!, m => m.Content.Contains("TOTAL 27.97", StringComparison.Ordinal));
        Assert.Contains(app.Llm.LastPrompt!, m => m.Role == ChatRole.User && m.Content == "(They sent a picture here; it isn't shown again.) what's this?");
        Assert.NotEqual(Guid.Empty, sent.Id);
    }

    [Fact]
    public async Task Only_a_jpeg_of_a_sensible_size_is_taken()
    {
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync());
        var client = app.CreateClient();
        (await client.RegisterAsync("uploader")).EnsureSuccessStatusCode();

        var png = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]);
        png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/api/conversation/images", png)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(client, TestPictures.Plain[..200])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("", "UTC", ImageId: Guid.NewGuid()))).StatusCode);
    }
}

/// <summary>BACKLOG item 44: what the question asked first says, in words, not a tool's name.</summary>
public sealed class AskedFirstWordsTests
{
    private static System.Text.Json.Nodes.JsonObject Args(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Changes_are_described_as_they_would_be_said()
    {
        Assert.Equal("Set a timer for 5 minutes (pasta)", new Familiar.Server.Scheduling.SetTimerTool(null!).Describe(Args("""{"minutes": 5, "label": "pasta"}""")));
        Assert.Equal("Set a reminder \"call mom\" for 18:00", new Familiar.Server.Scheduling.CreateReminderTool(null!, null!).Describe(Args("""{"text": "call mom", "time": "18:00"}""")));
        Assert.Equal("Set an alarm \"Wake up\" for tomorrow 07:00", new Familiar.Server.Scheduling.CreateReminderTool(null!, null!).Describe(Args("""{"text": "Wake up", "time": "tomorrow 07:00", "alarm": true}""")));
        Assert.Equal("Cancel the timer \"pasta\"", new Familiar.Server.Scheduling.CancelScheduledTool(null!).Describe(Args("""{"kind": "timer", "label": "pasta"}""")));
        Assert.Equal("Add \"Dentist\" to your calendar, Tuesday at 15:00", new Familiar.Server.Calendars.CreateEventTool(null!, null!).Describe(Args("""{"title": "Dentist", "day": "Tuesday", "time": "15:00"}""")));
        Assert.Equal("Forget what you know about my sister", new Familiar.Server.Memories.ForgetTool(null!).Describe(Args("""{"about": "my sister"}""")));
    }
}
