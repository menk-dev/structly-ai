using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Structly.AI.Embeddings;
using Structly.AI.Hosting;
using Structly.AI.Imaging;
using Structly.AI.Mistral;
using Structly.AI.OpenAI;
using Structly.AI.Testing;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Structly.AI.Tests;

public sealed class ProviderRegistrationTests
{
    static readonly AiProviderDescriptor<FakeClient, FakeOptions> _descriptor = new("Fake", new FakeFactory());

    [Fact]
    public async Task Fake_provider_executes_tasks_and_bound_output_with_callback_precedence()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Structly:Fake:Value"] = "bound",
        }).Build();
        var services = new ServiceCollection();
        var task = StructuredTask.Create<Answer>("Extract");
        services.AddStructlyAi(configuration, builder =>
        {
            builder.ConfigureProvider(_descriptor, options => options.Value = "callback");
            builder.AddTask("task", task).AddTask("bound", task.BindOutput());
        });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.IsType<FakeClient>(scope.ServiceProvider.GetRequiredService<IStructuredClient>());
        Assert.NotSame(scope.ServiceProvider.GetRequiredService<FakeClient>(), scope.ServiceProvider.GetRequiredService<FakeClient>());
        var ai = provider.GetRequiredService<StructlyAi>();
        Assert.Equal(["Fake"], ai.Providers);
        Assert.Equal("Fake", ai.DefaultProvider);
        foreach(var name in new[] { "task", "bound" })
            Assert.Equal("callback", (await ai.ExecuteTaskAsync<Answer>(name, "input", TestContext.Current.CancellationToken)).EnsureSuccess().Value);
    }

    [Fact]
    public void Registration_requires_at_least_one_unique_provider_and_freezes_selection()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddStructlyAi(_ => { }));
        Assert.Throws<InvalidOperationException>(() => services.AddStructlyAi(builder =>
        {
            builder.ConfigureProvider(_descriptor);
            builder.ConfigureProvider(_descriptor);
        }));
        Assert.Throws<InvalidOperationException>(() => services.AddStructlyAi(builder =>
        {
            builder.ConfigureProvider(_descriptor);
            builder.UseDefaultProvider("Missing");
        }));
        Assert.Throws<InvalidOperationException>(() => services.AddStructlyAi(builder =>
        {
            builder.ConfigureProvider(_descriptor);
            builder.ConfigureHttpClient("Missing", _ => { });
        }));
        StructlyAiBuilder? retained = null;
        services.AddStructlyAi(builder =>
        {
            retained = builder;
            builder.ConfigureProvider(_descriptor);
        });
        Assert.Throws<InvalidOperationException>(() => retained!.ConfigureProvider(_descriptor));
        Assert.Throws<InvalidOperationException>(() => retained!.UseDefaultProvider("Fake"));
        Assert.Throws<InvalidOperationException>(() => retained!.ConfigureHttpClient("Fake", _ => { }));
        Assert.Throws<InvalidOperationException>(() => services.AddStructlyAi(builder => builder.ConfigureProvider(_descriptor)));
    }

    [Fact]
    public async Task Multi_provider_hosting_supports_byok_without_default_models_and_shared_usage_observer()
    {
        var observed = new ConcurrentBag<StructuredUsageEvent>();
        var openAiKeys = new ConcurrentBag<string?>();
        var mistralKeys = new ConcurrentBag<string?>();
        var services = new ServiceCollection();
        services.AddSingleton(observed);
        var reference = new AiTaskReference<Answer>("extract");
        services.AddStructlyAi(ai =>
        {
            // No DefaultModel and no ApiKey configured at startup: pure BYOK.
            ai.ConfigureOpenAiProvider();
            ai.ConfigureMistralProvider();
            ai.ConfigureHttpClient("OpenAI", http => http.ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(request =>
            {
                openAiKeys.Add(request.Headers.Authorization?.Parameter);
                return ResponseEnvelopes.ToHttpResponse(ResponseEnvelopes.CompletedText("{\"value\":\"from-openai\"}", usage: new() { TotalTokens = 11 }));
            })));
            ai.ConfigureHttpClient("Mistral", http => http.ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(request =>
            {
                mistralKeys.Add(request.Headers.Authorization?.Parameter);
                var envelope = JsonSerializer.SerializeToElement(new
                {
                    id = "m-1",
                    model = "mistral-user",
                    usage = new { prompt_tokens = 3, completion_tokens = 4, total_tokens = 7 },
                    choices = new[] { new { finish_reason = "stop", message = new { content = "{\"value\":\"from-mistral\"}" } } },
                });
                return ResponseEnvelopes.ToHttpResponse(envelope);
            })));
            ai.AddUsageObserver<RecordingObserver>();
            ai.AddTask(reference, "Extract");
        });

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var ai = provider.GetRequiredService<StructlyAi>();
        Assert.Equal(["OpenAI", "Mistral"], ai.Providers);
        Assert.Null(ai.DefaultProvider);

        // Multiple providers with no default rejects un-keyed execution and unknown provider names.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ai.ExecuteAsync(reference, "input", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ai.ExecuteAsync("Gemini", reference, "input", TestContext.Current.CancellationToken));

        var openAiResult = await ai.ExecuteAsync("openai", reference, new()
        {
            Input = "hello",
            ModelSelection = new() { ModelId = "gpt-user" },
            CredentialResolver = Credentials.FromStatic("user-openai-key"),
            CaptureOutputText = true,
            CaptureRawResponse = true,
        }, TestContext.Current.CancellationToken);
        Assert.Equal("from-openai", openAiResult.EnsureSuccess().Value);
        Assert.Equal("{\"value\":\"from-openai\"}", openAiResult.Metadata.OutputText);
        Assert.True(openAiResult.Metadata.RawResponse.HasValue);

        var mistralResult = await ai.ExecuteTaskAsync<Answer>("MISTRAL", "extract", new()
        {
            Input = "hello",
            ModelSelection = new() { ModelId = "mistral-user" },
            CredentialResolver = Credentials.FromStatic("user-mistral-key"),
            CaptureOutputText = true,
            CaptureRawResponse = true,
        }, TestContext.Current.CancellationToken);
        Assert.Equal("from-mistral", mistralResult.EnsureSuccess().Value);
        Assert.Equal("{\"value\":\"from-mistral\"}", mistralResult.Metadata.OutputText);
        Assert.True(mistralResult.Metadata.RawResponse.HasValue);

        Assert.Equal(["user-openai-key"], openAiKeys);
        Assert.Equal(["user-mistral-key"], mistralKeys);
        Assert.Equal(2, observed.Count);

        // Missing model on a BYOK client without DefaultModel returns InvalidRequest without resolving credentials.
        var missingModel = await ai.ExecuteAsync("OpenAI", reference, new()
        {
            Input = "hello",
            CredentialResolver = _ => throw new InvalidOperationException("Must not resolve credentials when model is missing."),
        }, TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.InvalidRequest, missingModel.Error!.Kind);

        var missingMistralModel = await ai.ExecuteAsync("Mistral", reference, new()
        {
            Input = "hello",
            CredentialResolver = _ => throw new InvalidOperationException("Must not resolve credentials when model is missing."),
        }, TestContext.Current.CancellationToken);
        Assert.Equal(StructuredErrorKind.InvalidRequest, missingMistralModel.Error!.Kind);
    }

    [Fact]
    public async Task Multi_provider_default_provider_routes_unqualified_calls_and_keyed_clients()
    {
        var services = new ServiceCollection();
        services.AddStructlyAi(ai =>
        {
            ai.ConfigureOpenAiProvider(options =>
            {
                options.DefaultModel = new() { ModelId = "openai-model" };
                options.ApiKey = "openai-key";
            });
            ai.ConfigureMistralProvider(options =>
            {
                options.DefaultModel = new() { ModelId = "mistral-model" };
                options.ApiKey = "mistral-key";
            });
            ai.UseDefaultProvider("Mistral");
            ai.ConfigureHttpClients(http => http.ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler(_ =>
            {
                var envelope = JsonSerializer.SerializeToElement(new
                {
                    id = "m-1",
                    model = "mistral-model",
                    choices = new[] { new { finish_reason = "stop", message = new { content = "{\"value\":\"default-mistral\"}" } } },
                });
                return ResponseEnvelopes.ToHttpResponse(envelope);
            })));
            ai.AddTask<Answer>("extract", "Extract");
        });

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<MistralClient>(scope.ServiceProvider.GetRequiredService<IStructuredClient>());
        Assert.IsType<OpenAiClient>(scope.ServiceProvider.GetRequiredKeyedService<IStructuredClient>("OpenAI"));
        Assert.IsType<MistralClient>(scope.ServiceProvider.GetRequiredKeyedService<IStructuredClient>("Mistral"));

        var ai = provider.GetRequiredService<StructlyAi>();
        Assert.Equal("Mistral", ai.DefaultProvider);
        var result = await ai.ExecuteTaskAsync<Answer>("extract", "input", TestContext.Current.CancellationToken);
        Assert.Equal("default-mistral", result.EnsureSuccess().Value);
    }

    [Fact]
    public void Provider_clients_implement_shared_capability_interfaces_and_optional_default_model()
    {
        using var http = new HttpClient();
        var openAi = new OpenAiClient(http, new());
        var mistral = new MistralClient(http, new());
        foreach(object client in new object[] { openAi, mistral })
        {
            Assert.IsAssignableFrom<IStructuredClient>(client);
            Assert.IsAssignableFrom<ITextClient>(client);
            Assert.IsAssignableFrom<IConversationClient>(client);
            Assert.IsAssignableFrom<IEmbeddingClient>(client);
            Assert.IsAssignableFrom<IImageClient>(client);
        }
    }

    [Fact]
    public void Request_cloning_and_execution_defaults_preserve_provider_settings()
    {
        var request = new OpenAiRequest { Input = "input", OpenAi = new() { Store = true, CaptureOutputText = true } };
        var cloned = request with { CorrelationId = "clone" };
        var applied = new TaskExecutionDefaults { MaxOutputTokens = 30 }.Apply(cloned);
        var advanced = Assert.IsType<OpenAiRequest>(applied);
        Assert.True(advanced.OpenAi.Store);
        Assert.True(advanced.OpenAi.CaptureOutputText);
        Assert.Equal(30, advanced.MaxOutputTokens);
        Assert.Equal("clone", advanced.CorrelationId);
    }

    [Fact]
    public void Factory_validation_does_not_resolve_credentials()
    {
        var options = new OpenAiOptions
        {
            DefaultModel = new() { ModelId = "offline" },
            CredentialResolver = _ => throw new InvalidOperationException("Credentials must not be read during validation."),
        };
        new OpenAiClientFactory().Validate(options);
    }

    public sealed record Answer(string Value);
    public sealed class FakeOptions
    {
        public string Value { get; set; } = "default";
    }
    sealed class FakeFactory : IStructuredClientFactory<FakeClient, FakeOptions>
    {
        public void Validate(FakeOptions options) { }
        public FakeClient Create(HttpClient http, FakeOptions options) => new(options.Value);
    }
    sealed class FakeClient(string value) : IStructuredClient
    {
        public Task<StructuredResult<T>> ExecuteAsync<T>(StructuredTask<T> task, StructuredRequest request, CancellationToken cancellationToken = default)
            => ExecuteAsync(task.BindOutput(), request, cancellationToken);
        public Task<StructuredResult<T>> ExecuteAsync<T>(BoundOutput<T> output, StructuredRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(output.ReadOutput(JsonSerializer.Serialize(new { value })));
    }
    sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
    sealed class RecordingObserver(ConcurrentBag<StructuredUsageEvent> observed) : IStructuredUsageObserver
    {
        public ValueTask ObserveAsync(StructuredUsageEvent usage, CancellationToken cancellationToken)
        {
            observed.Add(usage);
            return ValueTask.CompletedTask;
        }
    }
}
