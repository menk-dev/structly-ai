using Structly.AI.Mistral;
using Structly.AI.OpenAI;
using Structly.AI.Testing;
using System.Text.Json;

namespace Structly.AI.Tests;

public sealed class ProviderTestFixtureTests
{
    static ProviderTestFixture<OpenAiClient> CreateOpenAi(OpenAiClientOptions? options = null,
        Func<CapturedRequest, CancellationToken, ValueTask<HttpResponseMessage>>? responder = null)
        => ProviderTestFixture.Create(http => new OpenAiClient(http, options ?? new()
        {
            DefaultModel = new() { ModelId = "test-model" },
            CredentialResolver = Credentials.FromStatic("test-credential"),
        }), responder);

    [Fact]
    public async Task TextOverloadsRetainSchemaInstructionsAndUsage()
    {
        using var fixture = CreateOpenAi();
        var task = StructuredTask.Create<Answer>("Extract the answer.");
        fixture.Enqueue(ResponseEnvelopes.CompletedText("{\"value\":\"first\"}", usage: new() { TotalTokens = 7 }));
        fixture.Enqueue(ResponseEnvelopes.CompletedText("{\"value\":\"second\"}"));
        var result = await fixture.Client.ExecuteAsync(task, "first input", TestContext.Current.CancellationToken);
        Assert.Equal("first", result.EnsureSuccess().Value);
        Assert.Equal(7, result.Metadata.Usage!.TotalTokens);
        Assert.Equal("second", (await fixture.Client.ExecuteAsync(task.BindOutput(), "second input", TestContext.Current.CancellationToken)).EnsureSuccess().Value);
        Assert.Equal(0, fixture.PendingResponseCount);
        var requests = fixture.Requests;
        Assert.Equal(2, requests.Count);
        Assert.Equal(HttpMethod.Post, requests[0].Method);
        Assert.Equal("/v1/responses", requests[0].Uri.AbsolutePath);
        var json = requests[0].ReadJson();
        Assert.Equal("Extract the answer.", json.GetProperty("instructions").GetString());
        Assert.Contains("first input", requests[0].Body!);
        Assert.Equal(task.SchemaName, json.GetProperty("text").GetProperty("format").GetProperty("name").GetString());
        fixture.Enqueue(ResponseEnvelopes.Refusal());
        await fixture.Client.ExecuteAsync(task, "third input", TestContext.Current.CancellationToken);
        Assert.Equal(2, requests.Count);
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Fact]
    public async Task InvalidOutputIsNotRepairedAndEnvelopeIsDetached()
    {
        using var fixture = CreateOpenAi();
        using(var document = JsonDocument.Parse(ResponseEnvelopes.CompletedText("{broken", usage: new() { TotalTokens = 9 }).GetRawText()))
            fixture.Enqueue(document.RootElement);

        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), "input", TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.InvalidOutput, result.Error!.Kind);
        Assert.Equal(9, result.Metadata.Usage!.TotalTokens);
    }

    [Fact]
    public async Task LocalValidationAndCancellationDoNotConsumeResponses()
    {
        using var fixture = CreateOpenAi();
        fixture.Enqueue(ResponseEnvelopes.Refusal());
        var task = StructuredTask.Create<Answer>("Extract");
        Assert.False((await fixture.Client.ExecuteAsync(task, " ", TestContext.Current.CancellationToken)).IsSuccess);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<StructuredOperationCanceledException>(() => fixture.Client.ExecuteAsync(task.BindOutput(), "input", cancellation.Token));
        Assert.Empty(fixture.Requests);
        Assert.Equal(1, fixture.PendingResponseCount);
        Assert.Equal(StructuredErrorKind.Refused, (await fixture.Client.ExecuteAsync(task, "input", TestContext.Current.CancellationToken)).Error!.Kind);
    }

    [Fact]
    public async Task ExhaustionThrowsAndDisposalPreservesCapturedRequests()
    {
        var fixture = CreateOpenAi();
        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), "input", TestContext.Current.CancellationToken));
            Assert.Contains("No response is queued", exception.Message);
            fixture.Dispose();
            fixture.Dispose();
            Assert.Single(fixture.Requests);
            Assert.Equal(JsonValueKind.Object, fixture.Requests[0].ReadJson().ValueKind);
            Assert.Throws<ObjectDisposedException>(() => fixture.Enqueue(ResponseEnvelopes.Refusal()));
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task QueuedHttpStatusUsesRealErrorClassification()
    {
        using var fixture = CreateOpenAi();
        fixture.Enqueue(ResponseEnvelopes.Refusal(), System.Net.HttpStatusCode.ServiceUnavailable);
        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), "input", TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.ProviderUnavailable, result.Error!.Kind);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, result.Error.HttpStatusCode);
    }

    [Fact]
    public void OptionsOverloadRemainsUnambiguousAndInstructionsAreValidated()
    {
        Assert.NotNull(StructuredTask.Create<Answer>(new()));
        Assert.Throws<ArgumentException>(() => StructuredTask.Create<Answer>(" "));
        Assert.Throws<ArgumentNullException>(() => StructuredTask.Create<Answer>((string)null!));
    }

    [Fact]
    public async Task ResponderCompletesTheActualRequestAndQueuesTakePrecedence()
    {
        using var fixture = CreateOpenAi(null, (request, token) =>
        {
            Assert.False(token.IsCancellationRequested);
            return ValueTask.FromResult(ResponseEnvelopes.ToHttpResponse(ResponseEnvelopes.CompletedJson(
                ResponseEnvelopes.CompleteFromRequest(request.ReadJson(), "{}"))));
        });
        var task = StructuredTask.Create<Answer>("Extract");
        fixture.Enqueue(ResponseEnvelopes.CompletedText("{\"value\":\"queued\"}"));
        Assert.Equal("queued", (await fixture.Client.ExecuteAsync(task, "input", TestContext.Current.CancellationToken)).EnsureSuccess().Value);
        Assert.Equal("", (await fixture.Client.ExecuteAsync(task, "input", TestContext.Current.CancellationToken)).EnsureSuccess().Value);
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task RequestResponderUsesEachCallsVocabulary()
    {
        using var fixture = CreateOpenAi(null, (request, _) => ValueTask.FromResult(
            ResponseEnvelopes.ToHttpResponse(ResponseEnvelopes.CompletedJson(
                ResponseEnvelopes.CompleteFromRequest(request.ReadJson(), "{}")))));
        var task = StructuredTask.Create<VocabularyAnswer>("Extract");
        foreach(var choice in new[] { "first", "second" })
        {
            var result = await fixture.Client.ExecuteAsync(task, new()
            {
                Input = "input",
                Vocabularies = new Dictionary<string, IReadOnlyList<string>> { ["choices"] = [choice] },
            }, TestContext.Current.CancellationToken);
            Assert.Equal(choice, result.EnsureSuccess().Choice);
        }
    }

    [Fact]
    public async Task ConstructionOptionsAllowMissingCredentialsAndShortDeadlines()
    {
        using var missing = CreateOpenAi(new() { DefaultModel = new() { ModelId = "test" } });
        var task = StructuredTask.Create<Answer>("Extract");
        Assert.Equal(StructuredErrorKind.CredentialsMissing,
            (await missing.Client.ExecuteAsync(task, "input", TestContext.Current.CancellationToken)).Error!.Kind);
        Assert.Empty(missing.Requests);
        var clock = new ReliabilityClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = CreateOpenAi(new()
        {
            DefaultModel = new() { ModelId = "test" },
            CredentialResolver = Credentials.FromStatic("fake"),
            TotalTimeout = TimeSpan.FromMilliseconds(50),
            TimeProvider = clock,
        }, async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        var pending = fixture.Client.ExecuteAsync(task, "input", TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        var result = await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.DeadlineExceeded, result.Error!.Kind);
        Assert.Equal(TimeSpan.FromMilliseconds(50), result.Error.TotalTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedStreamingResponsesRetainOutputSummaryAndUsage(bool includeSummary)
    {
        using var fixture = CreateOpenAi();
        fixture.Enqueue(ResponseEnvelopes.WithReasoningSummary(
            ResponseEnvelopes.CompletedText("{\"value\":\"answer\"}", usage: new() { TotalTokens = 8 }), "Checked."));
        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), new()
        {
            Input = "input",
            Stream = true,
            IncludeReasoningSummary = includeSummary,
        }, TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.EnsureSuccess().Value);
        Assert.Equal(8, result.Metadata.Usage!.TotalTokens);
        Assert.Equal(includeSummary ? "Checked." : null, result.Metadata.ReasoningSummary);
    }

    [Theory]
    [InlineData(false, StructuredErrorKind.Refused)]
    [InlineData(true, StructuredErrorKind.IncompleteOutput)]
    public async Task QueuedStreamingFailuresUseTerminalStatus(bool incomplete, StructuredErrorKind expected)
    {
        using var fixture = CreateOpenAi();
        fixture.Enqueue(incomplete ? ResponseEnvelopes.Incomplete() : ResponseEnvelopes.Refusal());
        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"),
            new() { Input = "input", Stream = true }, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Error!.Kind);
    }

    [Fact]
    public async Task StreamedResponderPublishesDeltasAndUsesTerminalOutput()
    {
        var progress = new List<StructuredProgress>();
        using var fixture = CreateOpenAi(null, (_, _) => ValueTask.FromResult(ResponseEnvelopes.Streamed(
            ResponseEnvelopes.CompletedText("{\"value\":\"final\"}"),
            ResponseEnvelopes.ReasoningSummaryDelta("checking", 1, 2),
            ResponseEnvelopes.OutputTextDelta("partial", 3))));
        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), new()
        {
            Input = "input",
            Stream = true,
            IncludeReasoningSummary = true,
            Progress = (item, _) =>
            {
                progress.Add(item);
                return ValueTask.CompletedTask;
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("final", result.EnsureSuccess().Value);
        var summary = Assert.Single(progress, item => item.Kind == StructuredProgressKind.ReasoningSummaryDelta);
        Assert.Equal("checking", summary.TextDelta);
        Assert.Equal(1, summary.OutputIndex);
        Assert.Equal(2, summary.SummaryIndex);
        var output = Assert.Single(progress, item => item.Kind == StructuredProgressKind.OutputTextDelta);
        Assert.Equal("partial", output.TextDelta);
        Assert.Equal(3, output.OutputIndex);
    }

    [Fact]
    public async Task FactoryOverloadSupportsMistralAndChatCompletionsSchemaCompletion()
    {
        using var fixture = ProviderTestFixture.Create(new MistralClientFactory(), new()
        {
            DefaultModel = new() { ModelId = "mistral-test" },
            ApiKey = "test-key",
        }, (request, _) =>
        {
            var output = ResponseEnvelopes.CompleteFromRequest(request.ReadJson(), "{\"value\":\"from-mistral\"}");
            var envelope = JsonSerializer.SerializeToElement(new
            {
                id = "chat-1",
                model = "mistral-test",
                choices = new[] { new { finish_reason = "stop", message = new { content = output.GetRawText() } } },
            });
            return ValueTask.FromResult(ResponseEnvelopes.ToHttpResponse(envelope));
        });
        var result = await fixture.Client.ExecuteAsync(StructuredTask.Create<Answer>("Extract"), "input", TestContext.Current.CancellationToken);
        Assert.Equal("from-mistral", result.EnsureSuccess().Value);
        Assert.Single(fixture.Requests);
        Assert.Equal("/v1/chat/completions", fixture.Requests[0].Uri.AbsolutePath);
    }

    sealed record VocabularyAnswer
    {
        [DynamicVocabulary("choices")]
        public required string Choice { get; init; }
    }

    sealed record Answer(string Value);
}
