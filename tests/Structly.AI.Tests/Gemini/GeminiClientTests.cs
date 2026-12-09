using Microsoft.Extensions.DependencyInjection;
using Structly.AI.Gemini;
using Structly.AI.Hosting;
using Structly.AI.OpenAI;
using Structly.AI.Testing;
using System.Net;
using System.Text.Json;

namespace Structly.AI.Tests;

public sealed class GeminiClientTests
{
    [Fact]
    public async Task Hosted_byok_routes_concurrent_callers_without_default_key_or_model()
    {
        var services = new ServiceCollection();
        var reference = new AiTaskReference<Answer>("extract");
        var bothRequestsSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        services.AddStructlyAi(ai =>
        {
            ai.ConfigureOpenAiProvider();
            ai.ConfigureGeminiProvider();
            ai.AddTask(reference, "Extract the value.");
            ai.ConfigureHttpClient("Gemini", http => http.ConfigurePrimaryHttpMessageHandler(() => new Handler(async (request, token) =>
            {
                if(Interlocked.Increment(ref requests) == 2)
                    bothRequestsSent.TrySetResult();

                await bothRequestsSent.Task.WaitAsync(token);
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-test:generateContent", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                var key = Assert.Single(request.Headers.GetValues("x-goog-api-key"));
                var body = await request.Content!.ReadAsStringAsync(token);
                using var document = JsonDocument.Parse(body);
                var payload = document.RootElement;
                var config = payload.GetProperty("generationConfig");
                Assert.Equal("application/json", config.GetProperty("responseMimeType").GetString());
                Assert.Equal("Extract the value.", payload.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
                var input = payload.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString();
                Assert.Equal($"{input}-key", key);
                return ResponseEnvelopes.ToHttpResponse(Completed(ResponseEnvelopes.CompleteFromRequest(body,
                    JsonSerializer.Serialize(new { value = input })).GetRawText()));
            })));
        });

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetRequiredService<StructlyAi>();
        Assert.Equal(["OpenAI", "Gemini"], hosted.Providers);
        Assert.Null(hosted.DefaultProvider);
        var token = TestContext.Current.CancellationToken;

        StructuredRequest Request(string input, string? key) => new()
        {
            Input = input,
            ModelSelection = new() { ModelId = "gemini-test" },
            CredentialResolver = _ => ValueTask.FromResult(key),
        };

        var results = await Task.WhenAll(
            hosted.ExecuteAsync("Gemini", reference, Request("alice", "alice-key"), token),
            hosted.ExecuteAsync("gemini", reference, Request("bob", "bob-key"), token),
            hosted.ExecuteAsync("Gemini", reference, Request("missing", null), token));
        Assert.Equal("alice", results[0].EnsureSuccess().Value);
        Assert.Equal("bob", results[1].EnsureSuccess().Value);
        Assert.Equal(StructuredErrorKind.CredentialsMissing, results[2].Error!.Kind);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Bound_output_uses_task_credentials_and_retains_usage_on_invalid_output()
    {
        var task = StructuredTask.Create<Answer>(new()
        {
            Instructions = "Extract.",
            CredentialResolver = Credentials.FromStatic("task-key"),
            ExecutionDefaults = new() { MaxOutputTokens = 50 },
        });
        var observed = new List<StructuredUsageEvent>();
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal("task-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(50, body.RootElement.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            return ResponseEnvelopes.ToHttpResponse(Completed("{}"));
        }));
        var client = new GeminiClient(http, new()
        {
            DefaultModel = new() { ProfileName = "extract" },
            Profiles = new() { ["extract"] = new() { ModelId = "models/gemini-test" } },
            ApiKey = "client-key",
        });
        var result = await client.ExecuteAsync(task.BindOutput(), new()
        {
            Input = "input",
            CaptureOutputText = true,
            CaptureRawResponse = true,
            UsageObserver = (item, _) =>
            {
                observed.Add(item);
                return ValueTask.CompletedTask;
            },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(StructuredErrorKind.InvalidOutput, result.Error!.Kind);
        Assert.Equal("gemini-test-version", result.Metadata.ResolvedModel);
        Assert.Equal("response-id", result.Metadata.ResponseId);
        Assert.Equal("{}", result.Metadata.OutputText);
        Assert.NotNull(result.Metadata.RawResponse);
        Assert.Equal(8, result.Metadata.Usage!.TotalTokens);
        Assert.Equal(StructuredErrorKind.InvalidOutput, Assert.Single(observed).FailureKind);
    }

    [Fact]
    public async Task Text_maps_roles_and_excludes_thought_parts()
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            Assert.False(body.TryGetProperty("generationConfig", out _));
            Assert.Equal("rules", body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
            Assert.Equal("model", body.GetProperty("contents")[1].GetProperty("role").GetString());
            return ResponseEnvelopes.ToHttpResponse(Completed("answer"));
        }));
        var client = Client(http);
        var result = await client.GenerateTextAsync(new()
        {
            Request = new()
            {
                Messages =
                [
                    new(MessageRole.System, [new TextPart("rules")]),
                    new(MessageRole.User, [new TextPart("question")]),
                    new(MessageRole.Assistant, [new TextPart("reply")]),
                    new(MessageRole.User, [new TextPart("follow-up")]),
                ],
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.EnsureSuccess());
        Assert.Null(result.Metadata.OutputText);
    }

    [Theory]
    [InlineData("""{"promptFeedback":{"blockReason":"SAFETY"}}""", StructuredErrorKind.Refused)]
    [InlineData("""{"candidates":[{"finishReason":"MAX_TOKENS"}]}""", StructuredErrorKind.IncompleteOutput)]
    [InlineData("""{"candidates":[{"content":{"parts":[{"text":"answer"}]}}]}""", StructuredErrorKind.InvalidResponse)]
    public async Task Text_classifies_provider_finish_states(string response, StructuredErrorKind kind)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent(response),
        })));
        var result = await Client(http).GenerateTextAsync(new() { Request = new() { Input = "input" } },
            TestContext.Current.CancellationToken);
        Assert.Equal(kind, result.Error!.Kind);
    }

    [Fact]
    public async Task Invalid_api_key_is_classified_as_authentication_without_retaining_error_content()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""
                {"error":{"message":"private provider diagnostic","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","domain":"googleapis.com","reason":"API_KEY_INVALID"}]}}
                """),
        })));
        var result = await Client(http).GenerateTextAsync(new() { Request = new() { Input = "input", CaptureRawResponse = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.Authentication, result.Error!.Kind);
        Assert.DoesNotContain("private provider diagnostic", result.Error.Message, StringComparison.Ordinal);
        Assert.Null(result.Metadata.RawResponse);
    }

    [Fact]
    public async Task Invalid_request_fails_before_credentials_and_missing_request_key_does_not_fall_back()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected HTTP request.")));
        var client = Client(http);
        var token = TestContext.Current.CancellationToken;
        var result = await client.GenerateTextAsync(new()
        {
            Request = new() { Input = "input", Stream = true, CredentialResolver = _ => throw new InvalidOperationException() },
        }, token);
        Assert.Equal(StructuredErrorKind.InvalidRequest, result.Error!.Kind);

        result = await client.GenerateTextAsync(new()
        {
            Request = new() { Input = "input", CredentialResolver = _ => ValueTask.FromResult<string?>(null) },
        }, token);
        Assert.Equal(StructuredErrorKind.CredentialsMissing, result.Error!.Kind);
    }

    static GeminiClient Client(HttpClient http) => new(http, new() { ApiKey = "client-key", DefaultModel = new() { ModelId = "gemini-test" } });

    static JsonElement Completed(string text) => JsonSerializer.SerializeToElement(new
    {
        responseId = "response-id",
        modelVersion = "gemini-test-version",
        usageMetadata = new { promptTokenCount = 3, candidatesTokenCount = 4, thoughtsTokenCount = 1, totalTokenCount = 8 },
        candidates = new[]
        {
            new
            {
                finishReason = "STOP",
                content = new { parts = new[] { new { thought = true, text = "internal thought" }, new { thought = false, text } } },
            },
        },
    });

    public sealed record Answer(string Value);

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
