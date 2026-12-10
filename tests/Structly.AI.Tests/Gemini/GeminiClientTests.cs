using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Structly.AI.Gemini;
using Structly.AI.Hosting;
using Structly.AI.OpenAI;
using Structly.AI.Testing;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
                Assert.Equal("https://generativelanguage.googleapis.com/v1/interactions", request.RequestUri!.AbsoluteUri);
                Assert.Null(request.Headers.Authorization);
                var key = Assert.Single(request.Headers.GetValues("x-goog-api-key"));
                var body = await request.Content!.ReadAsStringAsync(token);
                using var document = JsonDocument.Parse(body);
                var payload = document.RootElement;
                Assert.Equal("gemini-test", payload.GetProperty("model").GetString());
                Assert.False(payload.GetProperty("store").GetBoolean());
                Assert.False(payload.TryGetProperty("stream", out _));
                Assert.Equal("application/json", payload.GetProperty("response_format").GetProperty("mime_type").GetString());
                Assert.Equal("Extract the value.", payload.GetProperty("system_instruction").GetString());
                var turn = payload.GetProperty("input")[0];
                Assert.Equal("user_input", turn.GetProperty("type").GetString());
                var input = turn.GetProperty("content")[0].GetProperty("text").GetString();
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
            Assert.Equal(50, body.RootElement.GetProperty("generation_config").GetProperty("max_output_tokens").GetInt32());
            Assert.Equal("gemini-test", body.RootElement.GetProperty("model").GetString());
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
    public async Task Text_maps_roles_and_excludes_thought_steps()
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            Assert.False(body.TryGetProperty("generation_config", out _));
            Assert.False(body.TryGetProperty("response_format", out _));
            Assert.Equal("rules", body.GetProperty("system_instruction").GetString());
            Assert.Equal(["user_input", "model_output", "user_input"], body.GetProperty("input").EnumerateArray().Select(x => x.GetProperty("type").GetString()).ToArray());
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
    [InlineData("""{"status":"incomplete","steps":[]}""", StructuredErrorKind.IncompleteOutput)]
    [InlineData("""{"status":"failed","steps":[],"errors":[{"code":"internal","message":"private"}]}""", StructuredErrorKind.ProviderRejected)]
    [InlineData("""{"status":"completed","steps":[]}""", StructuredErrorKind.InvalidResponse)]
    [InlineData("""{"status":"in_progress","steps":[{"type":"model_output","content":[{"type":"text","text":"answer"}]}]}""", StructuredErrorKind.InvalidResponse)]
    [InlineData("""{"status":"completed"}""", StructuredErrorKind.InvalidResponse)]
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
            Request = new() { Input = "input", Progress = (_, _) => ValueTask.CompletedTask, CredentialResolver = _ => throw new InvalidOperationException() },
        }, token);
        Assert.Equal(StructuredErrorKind.InvalidRequest, result.Error!.Kind);

        result = await client.GenerateTextAsync(new()
        {
            Request = new() { Input = "input", CredentialResolver = _ => ValueTask.FromResult<string?>(null) },
        }, token);
        Assert.Equal(StructuredErrorKind.CredentialsMissing, result.Error!.Kind);
    }

    [Fact]
    public async Task Hosted_default_transport_disables_automatic_redirects_for_gemini()
    {
        var services = new ServiceCollection();
        services.AddStructlyAi(ai =>
        {
            ai.ConfigureGeminiProvider();
            ai.ConfigureOpenAiProvider();
        });
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpMessageHandlerFactory>();
        using var geminiHandler = factory.CreateHandler(typeof(GeminiClient).FullName!);
        var primary = UnwrapPrimary(geminiHandler);
        var sockets = Assert.IsType<SocketsHttpHandler>(primary);
        Assert.False(sockets.AllowAutoRedirect);
    }

    [Fact]
    public async Task Hosted_configuration_binds_validates_reloads_and_invokes_di_usage_observer()
    {
        var observed = new ConcurrentBag<StructuredUsageEvent>();
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Structly:Gemini:ApiKey"] = "original-key",
            ["Structly:Gemini:DefaultModel:ProfileName"] = "extract",
            ["Structly:Gemini:Profiles:extract:ModelId"] = "gemini-v1",
            ["Structly:Gemini:BaseAddress"] = "https://example.test/v1beta/",
            ["Structly:Gemini:TotalTimeout"] = "00:01:00",
            ["Structly:Gemini:MaxResponseBytes"] = "4096",
        });
        builder.Services.AddSingleton(observed);
        var seen = new List<(string Url, string Key)>();
        builder.Services.AddStructlyAi(builder.Configuration, ai =>
        {
            ai.ConfigureGeminiProvider();
            ai.ConfigureHttpClient("Gemini", http => http.ConfigurePrimaryHttpMessageHandler(() => new Handler((request, _) =>
            {
                seen.Add((request.RequestUri!.AbsoluteUri, Assert.Single(request.Headers.GetValues("x-goog-api-key"))));
                return Task.FromResult(ResponseEnvelopes.ToHttpResponse(Completed("{\"value\":\"ok\"}")));
            })));
            ai.AddUsageObserver<RecordingUsageObserver>();
            ai.AddTask<Answer>("extract", "Extract.");
        });
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var original = host.Services.GetRequiredService<GeminiClient>();
        builder.Configuration["Structly:Gemini:ApiKey"] = "updated-key";
        builder.Configuration["Structly:Gemini:Profiles:extract:ModelId"] = "gemini-v2";
        ((IConfigurationRoot)builder.Configuration).Reload();

        var token = TestContext.Current.CancellationToken;
        var task = StructuredTask.Create<Answer>("Extract.");
        Assert.Equal("ok", (await original.ExecuteAsync(task.BindOutput(), "input", token)).EnsureSuccess().Value);
        var ai = host.Services.GetRequiredService<StructlyAi>();
        Assert.Equal("ok", (await ai.ExecuteTaskAsync<Answer>("extract", "input", token)).EnsureSuccess().Value);

        Assert.Equal(("https://example.test/v1beta/interactions", "original-key"), seen[0]);
        Assert.Equal(("https://example.test/v1beta/interactions", "updated-key"), seen[1]);
        Assert.Equal(2, observed.Count);
        await host.StopAsync(token);
    }

    [Theory]
    [InlineData("BaseAddress", "http://example.test/v1beta/")]
    [InlineData("BaseAddress", "https://example.test/no-slash")]
    [InlineData("DefaultModel:ModelId", "models/")]
    [InlineData("DefaultModel:ModelId", "../evil")]
    [InlineData("DefaultModel:ModelId", "model:override")]
    [InlineData("InactivityTimeout", "00:00:00")]
    [InlineData("TotalTimeout", "00:00:00")]
    [InlineData("MaxResponseBytes", "0")]
    public async Task Hosted_invalid_settings_fail_startup_without_leaking_key(string key, string value)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Structly:Gemini:ApiKey"] = "secret-gemini-key",
            ["Structly:Gemini:DefaultModel:ModelId"] = "gemini-test",
            [$"Structly:Gemini:{key}"] = value,
        });
        builder.Services.AddStructlyAi(builder.Configuration, ai => ai.ConfigureGeminiProvider());
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("secret-gemini-key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Factory_validation_does_not_resolve_credentials()
    {
        var options = new GeminiOptions
        {
            DefaultModel = new() { ModelId = "gemini-test" },
            CredentialResolver = _ => throw new InvalidOperationException("Must not resolve credentials."),
        };
        new GeminiClientFactory().Validate(options);
    }

    [Fact]
    public async Task Request_controls_and_bound_overrides_validate_before_instructions_and_credentials()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected HTTP request.")));
        var client = Client(http);
        var token = TestContext.Current.CancellationToken;
        var noInstructionsTask = StructuredTask.Create<Answer>(new StructuredTaskOptions());
        var bound = noInstructionsTask.BindOutput();

        var missingInstructions = await client.ExecuteAsync(noInstructionsTask, new StructuredRequest
        {
            Input = "input",
            CredentialResolver = _ => throw new InvalidOperationException(),
        }, token);
        Assert.Equal(StructuredErrorKind.InvalidRequest, missingInstructions.Error!.Kind);
        Assert.Contains(missingInstructions.Error.Issues, x => x.Path == "$.instructions" && x.Code == "InstructionsRequired");

        var boundOverride = await client.ExecuteAsync(bound, new StructuredRequest
        {
            Input = "input",
            OutputSpecification = new(),
            CredentialResolver = _ => throw new InvalidOperationException(),
        }, token);
        Assert.Equal(StructuredErrorKind.InvalidRequest, boundOverride.Error!.Kind);
        Assert.Empty(boundOverride.Error.Issues);

        StructuredRequest[] invalidRequests =
        [
            new OpenAiRequest { Input = "input" },
            new() { Input = "input", InactivityTimeout = TimeSpan.FromSeconds(5) },
            new() { Input = "input", Progress = (_, _) => ValueTask.CompletedTask },
            new() { Input = "input", Stream = true, InactivityTimeout = TimeSpan.Zero },
            new() { Input = "input", Stream = true, CaptureRawResponse = true },
            new() { Input = "input", TotalTimeout = TimeSpan.Zero },
            new() { Input = "input", MaxOutputTokens = 0 },
            new() { Input = "input", Messages = [new(MessageRole.User, [new TextPart("hello")])] },
            new(),
            new() { Messages = [new(MessageRole.User, [new ImagePart { Url = "https://example.test/image.png" }])] },
            new() { Messages = [new(MessageRole.User, [new TextPart("hello") { CacheBreakpoint = true }])] },
            new() { Messages = [new(MessageRole.User, [new TextPart("hi")]), new(MessageRole.System, [new TextPart("late")])] },
            new() { Input = "input", ModelSelection = new() { ModelId = "bad/model" } },
        ];
        foreach(var invalid in invalidRequests)
        {
            var result = await client.ExecuteAsync(noInstructionsTask, invalid with
            {
                Instructions = "Extract.",
                CredentialResolver = _ => throw new InvalidOperationException(),
            }, token);
            Assert.Equal(StructuredErrorKind.InvalidRequest, result.Error!.Kind);
        }
    }

    [Fact]
    public async Task Dynamic_vocabularies_output_guidance_and_developer_messages_populate_system_instruction()
    {
        var task = StructuredTask.Create<TaggedAnswer>("Extract the tag.");
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = document.RootElement;
            var system = body.GetProperty("system_instruction").GetString()!;
            Assert.StartsWith("Extract the tag.\n\n", system, StringComparison.Ordinal);
            Assert.Contains("alpha", system, StringComparison.Ordinal);
            Assert.EndsWith("\n\nDeveloper guidance.", system, StringComparison.Ordinal);
            var enumValues = body.GetProperty("response_format").GetProperty("schema")
                .GetProperty("properties").GetProperty("tag").GetProperty("enum");
            Assert.Equal(["alpha", "beta"], enumValues.EnumerateArray().Select(x => x.GetString()).ToArray());
            return ResponseEnvelopes.ToHttpResponse(Completed("{\"tag\":\"alpha\"}"));
        }));
        var client = Client(http);
        var result = await client.ExecuteAsync(task, new StructuredRequest
        {
            Messages =
            [
                new(MessageRole.Developer, [new TextPart("Developer guidance.")]),
                new(MessageRole.User, [new TextPart("Classify this.")]),
            ],
            Vocabularies = new Dictionary<string, IReadOnlyList<string>> { ["tags"] = ["beta", "alpha"] },
            OutputSpecification = new(),
        }, TestContext.Current.CancellationToken);
        Assert.Equal("alpha", result.EnsureSuccess().Tag);
    }

    [Fact]
    public async Task Thought_steps_are_skipped_while_unsupported_steps_and_content_fail()
    {
        var withThought = Interaction("completed",
            new { type = "thought", signature = "sig-1", summary = new[] { new { type = "text", text = "internal reasoning" } } },
            new { type = "model_output", content = new object[] { new { type = "text", text = "visible ", annotations = Array.Empty<object>() }, new { type = "text", text = "answer" } } });
        using var okHttp = new HttpClient(new Handler((_, _) => Task.FromResult(ResponseEnvelopes.ToHttpResponse(withThought))));
        var ok = await Client(okHttp).GenerateTextAsync(new() { Request = new() { Input = "input", CaptureOutputText = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal("visible answer", ok.EnsureSuccess());
        Assert.Equal("visible answer", ok.Metadata.OutputText);
        Assert.Null(ok.Metadata.ReasoningSummary);

        JsonElement[] unsupported =
        [
            Interaction("completed", new { type = "model_output", content = new[] { new { type = "text", text = "answer" } } }, new { type = "function_call", id = "call", name = "tool" }),
            Interaction("completed", new { type = "model_output", content = new[] { new { type = "image", data = "AAAA", mime_type = "image/png" } } }),
        ];
        foreach(var envelope in unsupported)
        {
            using var badHttp = new HttpClient(new Handler((_, _) => Task.FromResult(ResponseEnvelopes.ToHttpResponse(envelope))));
            var bad = await Client(badHttp).GenerateTextAsync(new() { Request = new() { Input = "input" } },
                TestContext.Current.CancellationToken);
            Assert.Equal(StructuredErrorKind.InvalidResponse, bad.Error!.Kind);
        }
    }

    [Theory]
    [InlineData("incomplete", StructuredErrorKind.IncompleteOutput)]
    [InlineData("failed", StructuredErrorKind.ProviderRejected)]
    [InlineData("cancelled", StructuredErrorKind.InvalidResponse)]
    [InlineData("requires_action", StructuredErrorKind.InvalidResponse)]
    [InlineData("requires_continuation", StructuredErrorKind.InvalidResponse)]
    public async Task Interaction_status_is_classified_and_partial_text_is_captured(string status, StructuredErrorKind expected)
    {
        var envelope = Interaction(status,
            new { type = "thought", summary = new[] { new { type = "text", text = "secret" } } },
            new { type = "model_output", content = new[] { new { type = "text", text = "partial" } } });
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(ResponseEnvelopes.ToHttpResponse(envelope))));
        var result = await Client(http).GenerateTextAsync(new() { Request = new() { Input = "input", CaptureOutputText = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Error!.Kind);
        Assert.Equal("partial", result.Metadata.OutputText);
        Assert.Null(result.Metadata.ReasoningSummary);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","domain":"googleapis.com","reason":"API_KEY_EXPIRED"}]}}""", StructuredErrorKind.Authentication, false)]
    [InlineData(HttpStatusCode.BadRequest, """[{"error":{"code":400,"status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"API_KEY_INVALID","domain":"googleapis.com"}]}}]""", StructuredErrorKind.Authentication, false)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"bad argument"}}""", StructuredErrorKind.ProviderRejected, false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"model unavailable","code":"not_found"}}""", StructuredErrorKind.ProviderRejected, false)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", StructuredErrorKind.Authentication, false)]
    [InlineData(HttpStatusCode.Forbidden, "{}", StructuredErrorKind.PermissionDenied, false)]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", StructuredErrorKind.RateLimited, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", StructuredErrorKind.ProviderUnavailable, true)]
    public async Task Http_errors_classify_status_transience_and_retry_after(HttpStatusCode status, string body, StructuredErrorKind expected, bool transient)
    {
        var clock = new ReliabilityClock();
        using var http = new HttpClient(new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if(status == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(7));

            return Task.FromResult(response);
        }));
        var client = new GeminiClient(http, new() { ApiKey = "key", DefaultModel = new() { ModelId = "gemini-test" }, TimeProvider = clock });
        var result = await client.GenerateTextAsync(new() { Request = new() { Input = "input" } }, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Error!.Kind);
        Assert.Equal(transient, result.Error.IsTransient);
        Assert.Equal(status, result.Error.HttpStatusCode);
        if(status == HttpStatusCode.TooManyRequests)
            Assert.Equal(TimeSpan.FromSeconds(7), result.Error.RetryAfter);
    }

    [Fact]
    public async Task Transport_size_limit_malformed_json_and_usage_warnings_are_handled()
    {
        var token = TestContext.Current.CancellationToken;
        using var transportHttp = new HttpClient(new Handler((_, _) => throw new HttpRequestException("offline")));
        var transport = await Client(transportHttp).GenerateTextAsync(new() { Request = new() { Input = "input" } }, token);
        Assert.Equal(StructuredErrorKind.TransportFailure, transport.Error!.Kind);
        Assert.True(transport.Error.IsTransient);

        using var oversizedHttp = new HttpClient(new Handler((_, _) => Task.FromResult(ResponseEnvelopes.ToHttpResponse(Completed("answer")))));
        var tinyClient = new GeminiClient(oversizedHttp, new() { ApiKey = "key", DefaultModel = new() { ModelId = "gemini-test" }, MaxResponseBytes = 16 });
        Assert.Equal(StructuredErrorKind.InvalidResponse, (await tinyClient.GenerateTextAsync(new() { Request = new() { Input = "input" } }, token)).Error!.Kind);

        var badUsage = """
            {"usage":{"total_input_tokens":-5,"total_output_tokens":4,"total_tokens":4},"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"ok"}]}]}
            """;
        using var usageHttp = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(badUsage, Encoding.UTF8, "application/json"),
        })));
        var usageResult = await Client(usageHttp).GenerateTextAsync(new() { Request = new() { Input = "input" } }, token);
        Assert.Equal("ok", usageResult.EnsureSuccess());
        Assert.Null(usageResult.Metadata.Usage!.InputTokens);
        Assert.Equal(4, usageResult.Metadata.Usage.OutputTokens);
        Assert.Contains(usageResult.Warnings, x => x.Code == "InvalidUsage");
    }

    [Fact]
    public async Task Deadline_before_send_aborts_without_http_and_abandoned_response_is_disposed()
    {
        var clock = new ReliabilityClock();
        var token = TestContext.Current.CancellationToken;
        using var neverHttp = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("HTTP should not be sent after deadline.")));
        var budgetClient = new GeminiClient(neverHttp, new() { DefaultModel = new() { ModelId = "gemini-test" }, TimeProvider = clock, TotalTimeout = TimeSpan.FromSeconds(2) });
        var expiredBeforeSend = await budgetClient.GenerateTextAsync(new()
        {
            Request = new()
            {
                Input = "input",
                CredentialResolver = _ =>
                {
                    clock.Advance(TimeSpan.FromSeconds(2));
                    return ValueTask.FromResult<string?>("key");
                },
            },
        }, token);
        Assert.Equal(StructuredErrorKind.DeadlineExceeded, expiredBeforeSend.Error!.Kind);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slowHttp = new HttpClient(new Handler((_, _) =>
        {
            started.TrySetResult();
            return lateResponse.Task;
        }));
        var slowClient = new GeminiClient(slowHttp, new() { ApiKey = "key", DefaultModel = new() { ModelId = "gemini-test" }, TimeProvider = clock, TotalTimeout = TimeSpan.FromSeconds(2) });
        var pending = slowClient.GenerateTextAsync(new() { Request = new() { Input = "input" } }, token);
        await started.Task.WaitAsync(token);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(StructuredErrorKind.DeadlineExceeded, (await pending).Error!.Kind);

        var probe = new ProbeContent();
        lateResponse.SetResult(new(HttpStatusCode.OK) { Content = probe });
        await probe.Disposed.Task.WaitAsync(token);
    }

    [Fact]
    public async Task Caller_cancellation_throws_and_usage_observer_failure_records_warning()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        using var neverHttp = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("Unexpected HTTP request.")));
        await Assert.ThrowsAsync<StructuredOperationCanceledException>(() =>
            Client(neverHttp).GenerateTextAsync(new() { Request = new() { Input = "input" } }, cancelled.Token));

        using var okHttp = new HttpClient(new Handler((_, _) => Task.FromResult(ResponseEnvelopes.ToHttpResponse(Completed("answer")))));
        var result = await Client(okHttp).GenerateTextAsync(new()
        {
            Request = new()
            {
                Input = "input",
                UsageObserver = (_, _) => throw new InvalidOperationException("private observer error"),
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.EnsureSuccess());
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("UsageObserverFailed", warning.Code);
        Assert.DoesNotContain("private observer error", warning.Message, StringComparison.Ordinal);
    }

    static HttpMessageHandler UnwrapPrimary(HttpMessageHandler handler)
    {
        while(handler is DelegatingHandler delegating && delegating.InnerHandler is not null)
            handler = delegating.InnerHandler;

        return handler;
    }

    [Fact]
    public async Task Reasoning_effort_and_summary_map_to_generation_config_and_metadata()
    {
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var config = document.RootElement.GetProperty("generation_config");
            Assert.Equal("high", config.GetProperty("thinking_level").GetString());
            Assert.Equal("auto", config.GetProperty("thinking_summaries").GetString());
            return ResponseEnvelopes.ToHttpResponse(Interaction("completed",
                new { type = "thought", signature = "sig", summary = new[] { new { type = "text", text = "fir" }, new { type = "text", text = "st" } } },
                new { type = "thought", signature = "sig", summary = new[] { new { type = "text", text = "second\n\n\n" } } },
                new { type = "thought", signature = "sig", summary = Array.Empty<object>() },
                new { type = "model_output", content = new[] { new { type = "text", text = "answer" } } }));
        }));
        var client = new GeminiClient(http, new()
        {
            ApiKey = "client-key",
            Profiles = new() { ["deep"] = new() { ModelId = "gemini-test", ReasoningEffort = ReasoningEffort.Low } },
        });
        var result = await client.GenerateTextAsync(new()
        {
            Request = new()
            {
                Input = "input",
                IncludeReasoningSummary = true,
                ModelSelection = new() { ProfileName = "deep", ReasoningEffort = ReasoningEffort.High },
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.EnsureSuccess());
        Assert.Equal("first\nsecond", result.Metadata.ReasoningSummary);
    }

    [Fact]
    public async Task Streaming_reports_ordered_progress_and_validates_typed_output()
    {
        var task = StructuredTask.Create<Answer>("Extract the value.");
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal("https://generativelanguage.googleapis.com/v1/interactions", request.RequestUri!.AbsoluteUri);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.True(document.RootElement.GetProperty("stream").GetBoolean());
            Assert.False(document.RootElement.GetProperty("store").GetBoolean());
            Assert.Equal("auto", document.RootElement.GetProperty("generation_config").GetProperty("thinking_summaries").GetString());
            return Sse(
                """{"event_type":"interaction.created","event_id":"e1","interaction":{"id":"int-1","model":"gemini-v","status":"in_progress"}}""",
                """{"event_type":"step.start","index":0,"step":{"type":"thought"}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Plan"}}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"ning\n\n\n"}}}""",
                """{"event_type":"step.delta","index":0,"delta":{"type":"thought_signature","signature":"sig"}}""",
                """{"event_type":"step.stop","index":0}""",
                """{"event_type":"some.future_event"}""",
                """{"event_type":"step.start","index":1,"step":{"type":"model_output"}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"{\"value\":"}}""",
                """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"\"42\"}"}}""",
                """{"event_type":"step.stop","index":1,"usage":{"total_input_tokens":2,"total_output_tokens":5,"total_tokens":7}}""",
                """{"event_type":"interaction.completed","interaction":{"id":"int-1","status":"completed"}}""",
                "[DONE]");
        }));
        var progress = new List<StructuredProgress>();
        var result = await Client(http).ExecuteAsync(task, new StructuredRequest
        {
            Input = "input",
            Stream = true,
            IncludeReasoningSummary = true,
            CaptureOutputText = true,
            InactivityTimeout = TimeSpan.FromSeconds(5),
            Progress = (item, _) =>
            {
                progress.Add(item);
                return ValueTask.CompletedTask;
            },
        }, TestContext.Current.CancellationToken);

        Assert.Equal("42", result.EnsureSuccess().Value);
        Assert.Equal("int-1", result.Metadata.ResponseId);
        Assert.Equal("gemini-v", result.Metadata.ResolvedModel);
        Assert.Equal("{\"value\":\"42\"}", result.Metadata.OutputText);
        Assert.Equal("Planning", result.Metadata.ReasoningSummary);
        Assert.Equal(7, result.Metadata.Usage!.TotalTokens);
        StructuredProgressKind[] expected =
        [
            StructuredProgressKind.Started,
            StructuredProgressKind.ReasoningSummaryDelta,
            StructuredProgressKind.ReasoningSummaryDelta,
            StructuredProgressKind.OutputTextDelta,
            StructuredProgressKind.OutputTextDelta,
            StructuredProgressKind.Completed,
        ];
        Assert.Equal(expected, progress.Select(x => x.Kind).ToArray());
        Assert.All(progress.Where(x => x.Kind == StructuredProgressKind.ReasoningSummaryDelta), x =>
        {
            Assert.Equal(0, x.SummaryIndex);
            Assert.Equal(0, x.OutputIndex);
        });
        Assert.Equal(1, progress[4].OutputIndex);
        Assert.Equal("\"42\"}", progress[4].TextDelta);
        Assert.Equal("int-1", progress[^1].ResponseId);
    }

    [Fact]
    public async Task Streaming_omits_thought_progress_without_summary_request()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Sse(
            """{"event_type":"step.start","index":0,"step":{"type":"thought","summary":[{"type":"text","text":"hidden"}]}}""",
            """{"event_type":"step.start","index":1,"step":{"type":"model_output","content":[{"type":"text","text":"ans"}]}}""",
            """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"wer"}}""",
            """{"event_type":"interaction.completed","interaction":{"status":"completed"}}"""))));
        var progress = new List<StructuredProgress>();
        var result = await Client(http).GenerateTextAsync(new()
        {
            Request = new()
            {
                Input = "input",
                Stream = true,
                Progress = (item, _) =>
                {
                    progress.Add(item);
                    return ValueTask.CompletedTask;
                },
            },
        }, TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.EnsureSuccess());
        Assert.Null(result.Metadata.ReasoningSummary);
        Assert.DoesNotContain(progress, x => x.Kind == StructuredProgressKind.ReasoningSummaryDelta);
        Assert.Equal(["ans", "wer"], progress.Where(x => x.Kind == StructuredProgressKind.OutputTextDelta).Select(x => x.TextDelta).ToArray());
    }

    [Theory]
    [InlineData(StructuredErrorKind.InvalidResponse, _textStep, _textDelta)]
    [InlineData(StructuredErrorKind.InvalidResponse, _textStep, _textDelta, """{"event_type":"error","error":{"code":"internal","message":"private"}}""")]
    [InlineData(StructuredErrorKind.InvalidResponse, """{"event_type":"step.start","index":0,"step":{"type":"function_call","id":"c","name":"f"}}""", _completedEvent)]
    [InlineData(StructuredErrorKind.InvalidResponse, _textStep, """{"event_type":"step.delta","index":1,"delta":{"type":"text","text":"x"}}""", _completedEvent)]
    [InlineData(StructuredErrorKind.InvalidResponse, _textStep, """{"event_type":"step.delta","index":0,"delta":{"type":"arguments_delta","arguments":"{"}}""", _completedEvent)]
    [InlineData(StructuredErrorKind.InvalidResponse, _textStep, _textDelta, "{\"event_type\":\"interaction.completed\",\"interaction\":{\"status\":\"requires_action\"}}")]
    [InlineData(StructuredErrorKind.IncompleteOutput, _textStep, _textDelta, "{\"event_type\":\"interaction.completed\",\"interaction\":{\"status\":\"incomplete\"}}")]
    [InlineData(StructuredErrorKind.ProviderRejected, _textStep, "{\"event_type\":\"interaction.status_update\",\"status\":\"failed\"}", "{\"event_type\":\"interaction.completed\",\"interaction\":{}}")]
    public async Task Streaming_classifies_terminal_states(StructuredErrorKind kind, params string[] frames)
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Sse(frames))));
        var result = await Client(http).GenerateTextAsync(new() { Request = new() { Input = "input", Stream = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal(kind, result.Error!.Kind);
        Assert.DoesNotContain("private", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_rejects_mismatched_sse_event_name()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent($"event: step.stop\ndata: {_textStep}\n\n", Encoding.UTF8, "text/event-stream"),
        })));
        var result = await Client(http).GenerateTextAsync(new() { Request = new() { Input = "input", Stream = true } },
            TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.InvalidResponse, result.Error!.Kind);
    }

    const string _textStep = """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""";
    const string _textDelta = """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"a"}}""";
    const string _completedEvent = """{"event_type":"interaction.completed","interaction":{"status":"completed"}}""";

    static HttpResponseMessage Sse(params string[] frames) => new()
    {
        Content = new StringContent(String.Concat(frames.Select(x => $"data: {x}\r\n\r\n")), Encoding.UTF8, "text/event-stream"),
    };

    static JsonElement Interaction(string status, params object[] steps) => JsonSerializer.SerializeToElement(new
    {
        id = "interaction-id",
        model = "gemini-test-version",
        @object = "interaction",
        status,
        steps,
    });

    static GeminiClient Client(HttpClient http) => new(http, new() { ApiKey = "client-key", DefaultModel = new() { ModelId = "gemini-test" } });

    static JsonElement Completed(string text) => JsonSerializer.SerializeToElement(new
    {
        id = "response-id",
        model = "gemini-test-version",
        status = "completed",
        usage = new { total_input_tokens = 3, total_output_tokens = 4, total_thought_tokens = 1, total_tokens = 8 },
        steps = new object[]
        {
            new { type = "thought", signature = "sig", summary = new[] { new { type = "text", text = "internal thought" } } },
            new { type = "model_output", content = new[] { new { type = "text", text } } },
        },
    });

    public sealed record Answer(string Value);

    public sealed record TaggedAnswer([property: DynamicVocabulary("tags")] string Tag);

    sealed class RecordingUsageObserver(ConcurrentBag<StructuredUsageEvent> observed) : IStructuredUsageObserver
    {
        public ValueTask ObserveAsync(StructuredUsageEvent usage, CancellationToken cancellationToken)
        {
            observed.Add(usage);
            return ValueTask.CompletedTask;
        }
    }

    sealed class ProbeContent : HttpContent
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Disposed.TrySetResult();
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
