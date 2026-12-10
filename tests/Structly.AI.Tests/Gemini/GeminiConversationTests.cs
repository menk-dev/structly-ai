using Structly.AI.Gemini;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Structly.AI.Tests;

public sealed class GeminiConversationTests
{
    [Fact]
    public async Task Typed_turns_store_and_continue_from_the_last_successful_interaction()
    {
        var payloads = new List<JsonElement>();
        using var http = new HttpClient(new Handler(payloads, count => count == 3
            ? Response(Interaction("int-3", "not json"))
            : Response(Interaction("int-" + count, "{\"value\":\"answer\"}"))));
        var task = StructuredTask.Create<Answer>("Extract the value.");
        var conversation = Client(http).CreateConversation(task);
        var request = new ConversationRequest { Input = "read" };
        Assert.Equal("answer", (await conversation.ExecuteAsync(request, TestContext.Current.CancellationToken)).EnsureSuccess().Value);
        var branch = conversation.ChangeOutput(task.BindOutput());
        Assert.True((await conversation.ExecuteAsync(request, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.False((await conversation.ExecuteAsync(request, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await conversation.ExecuteAsync(request, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await branch.ExecuteAsync(request, TestContext.Current.CancellationToken)).IsSuccess);
        var configured = branch.ChangeConfiguration(branch.Configuration with { Instructions = "Revised", ModelSelection = new() { ModelId = "gemini-other" } });
        Assert.True((await configured.ExecuteAsync(request, TestContext.Current.CancellationToken)).IsSuccess);

        Assert.False(payloads[0].TryGetProperty("previous_interaction_id", out _));
        Assert.Equal("int-1", payloads[1].GetProperty("previous_interaction_id").GetString());
        Assert.Equal("int-2", payloads[2].GetProperty("previous_interaction_id").GetString());
        Assert.Equal("int-2", payloads[3].GetProperty("previous_interaction_id").GetString());
        Assert.Equal("int-1", payloads[4].GetProperty("previous_interaction_id").GetString());
        Assert.Equal("int-5", payloads[5].GetProperty("previous_interaction_id").GetString());
        Assert.Equal("Revised", payloads[5].GetProperty("system_instruction").GetString());
        Assert.Equal("gemini-other", payloads[5].GetProperty("model").GetString());
        Assert.All(payloads, payload => Assert.True(payload.GetProperty("store").GetBoolean()));
        Assert.All(payloads.Take(5), payload => Assert.Equal("Extract the value.", payload.GetProperty("system_instruction").GetString()));
        Assert.All(payloads, payload => Assert.True(payload.TryGetProperty("response_format", out _)));
        Assert.All(payloads, payload => Assert.Equal(1, payload.GetProperty("input").GetArrayLength()));
    }

    [Fact]
    public async Task Text_turns_omit_the_schema_and_switch_to_typed_output()
    {
        var payloads = new List<JsonElement>();
        using var http = new HttpClient(new Handler(payloads, count => count switch
        {
            1 => Sse(
                """{"event_type":"interaction.created","interaction":{"id":"int-1","model":"gemini-v","status":"in_progress"}}""",
                """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"Hello"}}""",
                """{"event_type":"step.stop","index":0}""",
                """{"event_type":"interaction.completed","interaction":{"id":"int-1","status":"completed"}}""",
                "[DONE]"),
            2 => Response(Interaction("int-2", "{\"value\":\"answer\"}")),
            _ => Response(Interaction("int-" + count, "Plain")),
        }));
        var chat = Client(http).CreateTextConversation(new() { Instructions = "Chat.", ModelSelection = new() { ModelId = "gemini-chat" } });
        var first = await chat.ExecuteAsync(new() { Input = "hi", Stream = true }, TestContext.Current.CancellationToken);
        Assert.Equal("Hello", first.EnsureSuccess());
        Assert.Equal("int-1", first.Metadata.ResponseId);
        var typed = chat.ChangeOutput(StructuredTask.Create<Answer>("Extract").BindOutput());
        Assert.Equal("answer", (await typed.ExecuteAsync(new() { Input = "extract" }, TestContext.Current.CancellationToken)).EnsureSuccess().Value);
        Assert.Equal("Plain", (await typed.ChangeToText().ExecuteAsync(new() { Input = "thanks" }, TestContext.Current.CancellationToken)).EnsureSuccess());

        Assert.False(payloads[0].TryGetProperty("response_format", out _));
        Assert.Equal("gemini-chat", payloads[0].GetProperty("model").GetString());
        Assert.Equal("int-1", payloads[1].GetProperty("previous_interaction_id").GetString());
        Assert.True(payloads[1].TryGetProperty("response_format", out _));
        Assert.Equal("Chat.", payloads[1].GetProperty("system_instruction").GetString());
        Assert.Equal("int-2", payloads[2].GetProperty("previous_interaction_id").GetString());
        Assert.False(payloads[2].TryGetProperty("response_format", out _));
        Assert.All(payloads, payload => Assert.True(payload.GetProperty("store").GetBoolean()));
    }

    [Fact]
    public async Task Stored_turn_without_an_interaction_id_fails_and_keeps_the_position()
    {
        var payloads = new List<JsonElement>();
        using var http = new HttpClient(new Handler(payloads, count => count == 2
            ? Response(JsonSerializer.SerializeToElement(new { status = "completed", steps = new[] { Output("Hello") } }))
            : Response(Interaction("int-" + count, "Hello"))));
        var chat = Client(http).CreateTextConversation(new() { Instructions = "Chat." });
        Assert.True((await chat.ExecuteAsync(new() { Input = "one" }, TestContext.Current.CancellationToken)).IsSuccess);
        var missing = await chat.ExecuteAsync(new() { Input = "two" }, TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.InvalidResponse, missing.Error!.Kind);
        Assert.True((await chat.ExecuteAsync(new() { Input = "three" }, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal("int-1", payloads[2].GetProperty("previous_interaction_id").GetString());
    }

    [Fact]
    public async Task Conversations_validate_configuration_and_user_roles_before_http()
    {
        var payloads = new List<JsonElement>();
        using var http = new HttpClient(new Handler(payloads, _ => throw new InvalidOperationException()));
        var client = Client(http);
        Assert.Throws<ArgumentException>(() => client.CreateTextConversation(new()));
        Assert.Throws<ArgumentException>(() => client.CreateConversation(StructuredTask.Create<Answer>(new())));
        Assert.Throws<ArgumentException>(() => client.CreateTextConversation(new() { Instructions = "Chat.", ModelSelection = new() { ModelId = "bad/id" } }));
        var chat = client.CreateTextConversation(new() { Instructions = "Chat." });
        foreach(var role in new[] { MessageRole.System, MessageRole.Assistant })
        {
            var result = await chat.ExecuteAsync(new() { Messages = [new(role, [new TextPart("hi")])] }, TestContext.Current.CancellationToken);
            Assert.Equal(StructuredErrorKind.InvalidRequest, result.Error!.Kind);
        }

        Assert.Empty(payloads);
    }

    static GeminiClient Client(HttpClient http) => new(http, new() { ApiKey = "client-key", DefaultModel = new() { ModelId = "gemini-test" } });

    static object Output(string text) => new { type = "model_output", content = new[] { new { type = "text", text } } };

    static JsonElement Interaction(string id, string text) => JsonSerializer.SerializeToElement(new
    {
        id,
        model = "gemini-test-version",
        status = "completed",
        steps = new[] { Output(text) },
    });

    static HttpResponseMessage Response(JsonElement body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json"),
    };

    static HttpResponseMessage Sse(params string[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(String.Concat(frames.Select(x => $"data: {x}\r\n\r\n")), Encoding.UTF8, "text/event-stream"),
    };

    public sealed record Answer(string Value);

    sealed class Handler(List<JsonElement> payloads, Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            payloads.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            return respond(payloads.Count);
        }
    }
}
