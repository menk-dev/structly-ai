using Structly.AI.Providers;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Structly.AI.Gemini;

/// <summary>Executes text and structured output requests against the Gemini Developer API Interactions endpoint.</summary>
public sealed partial class GeminiClient : IStructuredClient, ITextClient, IConversationClient
{
    readonly HttpClient _http;
    readonly Uri _baseAddress;
    readonly ModelSelection? _defaultModel;
    readonly Dictionary<string, ModelSelection> _profiles;
    readonly TimeSpan _totalTimeout;
    readonly TimeSpan? _inactivityTimeout;
    readonly TimeProvider _clock;
    readonly int _maxResponseBytes;
    readonly Func<CancellationToken, ValueTask<string?>>? _credentials;
    readonly Func<StructuredUsageEvent, CancellationToken, ValueTask>? _usageObserver;

    /// <summary>Validates and snapshots settings without resolving credentials.</summary>
    /// <remarks>The caller owns the HTTP client and must disable automatic redirects on its handler to keep API keys on the configured origin.</remarks>
    public GeminiClient(HttpClient httpClient, GeminiOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Profiles);
        ProviderSettings.ValidateTransport(options.BaseAddress, options.TimeProvider, options.TotalTimeout, options.InactivityTimeout,
            options.MaxResponseBytes, options.MaxResponseBytes);
        if(options.BaseAddress.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Gemini requires an HTTPS API directory.", nameof(options));

        _profiles = ProviderSettings.SnapshotProfiles(options.Profiles, allowReasoning: true);
        foreach(var profile in _profiles.Values)
            _ = ModelId(profile);

        _defaultModel = options.DefaultModel;
        if(_defaultModel is not null)
            _ = ModelId(ProviderSettings.SelectModel(_defaultModel, _profiles));

        _http = httpClient;
        _baseAddress = options.BaseAddress;
        _totalTimeout = options.TotalTimeout;
        _inactivityTimeout = options.InactivityTimeout;
        _clock = options.TimeProvider;
        _maxResponseBytes = options.MaxResponseBytes;
        _credentials = ProviderSettings.ResolveCredentialResolver(options.CredentialResolver, options.ApiKey, options.UseEnvironmentApiKey, "GEMINI_API_KEY");
        _usageObserver = options.UsageObserver;
    }

    /// <summary>Executes a typed task with text input.</summary>
    public Task<StructuredResult<T>> ExecuteAsync<T>(StructuredTask<T> task, string input, CancellationToken cancellationToken = default)
        => ExecuteAsync(task, new StructuredRequest { Input = input }, cancellationToken);

    /// <summary>Executes a typed task with per-request output settings.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteAsync<T>(StructuredTask<T> task, StructuredRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(request);
        request = task.ExecutionDefaults.Apply(request);
        return Run(request, task.ModelSelection, task.CredentialResolver, task.SchemaName, task.Instructions,
            () => task.BindOutput(new() { Vocabularies = request.Vocabularies, OutputSpecification = request.OutputSpecification }),
            isBound: false, null, cancellationToken);
    }

    /// <summary>Executes pre-bound output settings with text input.</summary>
    public Task<StructuredResult<T>> ExecuteAsync<T>(BoundOutput<T> output, string input, CancellationToken cancellationToken = default)
        => ExecuteAsync(output, new StructuredRequest { Input = input }, cancellationToken);

    /// <summary>Executes a typed task with pre-bound output settings.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteAsync<T>(BoundOutput<T> output, StructuredRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(request);
        var task = output.Task;
        request = task.ExecutionDefaults.Apply(request);
        return Run(request, task.ModelSelection, task.CredentialResolver, output.SchemaName, task.Instructions,
            () => output, isBound: true, null, cancellationToken);
    }

    /// <summary>Generates free text using the same execution controls as typed output.</summary>
    public Task<StructuredResult<string>> GenerateTextAsync(TextRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        return Run<string>(request.Request, null, null, null, request.Instructions, null, isBound: false, null, cancellationToken);
    }

    Task<StructuredResult<T>> Run<T>(StructuredRequest request, ModelSelection? taskModel,
        Func<CancellationToken, ValueTask<string?>>? taskCredentials, string? schemaName, string? instructions,
        Func<BoundOutput<T>>? bind, bool isBound, GeminiContinuation? continuation, CancellationToken cancellationToken)
        => ProviderExecution.RunAsync(GeminiOptions.SectionName, bind is null ? "Text" : "Structured", request,
            _clock, _totalTimeout, _usageObserver, async execution =>
            {
                execution.CheckCancellation();
                var effectiveInstructions = request.Instructions ?? instructions;
                BoundOutput<T>? output;
                Uri endpoint;
                Dictionary<string, object> payload;
                try
                {
                    if(request.GetType() != typeof(StructuredRequest) ||
                        request.InactivityTimeout is { } inactivity && (!request.Stream || inactivity <= TimeSpan.Zero) ||
                        request.Progress is not null && !request.Stream || request.CaptureRawResponse && request.Stream ||
                        request.TotalTimeout is { } timeout && !ProviderExecution.ValidTimeout(timeout) ||
                        request.MaxOutputTokens is <= 0 ||
                        (bind is null || isBound) && (request.OutputSpecification is not null || request.Vocabularies is not null) ||
                        bind is null && effectiveInstructions is not null && String.IsNullOrWhiteSpace(effectiveInstructions))
                        throw new ArgumentException("Invalid Gemini generation settings.");

                    if(continuation is not null && request.Messages?.Any(message => message is null || message.Role != MessageRole.User) == true)
                        throw new ArgumentException("Conversation turns accept only user messages.");

                    if(bind is not null && String.IsNullOrWhiteSpace(effectiveInstructions))
                        return execution.CreateFailure<T>(StructuredErrorKind.InvalidRequest,
                            issues: [new("$.instructions", "InstructionsRequired", "Provide nonblank instructions on the task or request.")]);

                    var selection = ProviderSettings.SelectModel(request.ModelSelection ?? taskModel ?? _defaultModel, _profiles);
                    var model = ModelId(selection);
                    endpoint = new Uri(_baseAddress, "interactions");
                    execution.Metadata = execution.Metadata with { RequestedModel = selection.ModelId };
                    output = bind?.Invoke();
                    payload = CreatePayload(request, model, selection.ReasoningEffort, effectiveInstructions, output, continuation);
                }
                catch(StructuredSchemaException exception)
                {
                    return execution.CreateFailure<T>(StructuredErrorKind.UnsupportedSchema, issues: exception.Issues);
                }
                catch(ArgumentException)
                {
                    return execution.CreateFailure<T>(StructuredErrorKind.InvalidRequest);
                }

                var result = await Send(endpoint, payload, request, taskCredentials, output, execution).ConfigureAwait(false);
                // A stored turn without an interaction ID cannot be continued.
                return continuation is not null && result.IsSuccess && String.IsNullOrWhiteSpace(result.Metadata.ResponseId)
                    ? execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse) : result;
            }, cancellationToken, schemaName);

    async Task<StructuredResult<T>> Send<T>(Uri endpoint, Dictionary<string, object> payload, StructuredRequest request,
        Func<CancellationToken, ValueTask<string?>>? taskCredentials, BoundOutput<T>? output, ProviderExecution execution)
    {
        execution.CheckCancellation();
        var (key, failure) = await ProviderTransport.ResolveCredentialAsync(
            execution, request.CredentialResolver ?? taskCredentials ?? _credentials).ConfigureAwait(false);
        if(failure is { } kind)
            return execution.CreateFailure<T>(kind);

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(payload) };
        message.Headers.Add("x-goog-api-key", key!);
        execution.CheckCancellation();
        try
        {
            using var response = await execution.Await(_http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, execution.Token),
                response => response.Dispose()).ConfigureAwait(false);
            if(!response.IsSuccessStatusCode)
            {
                var error = response.StatusCode == HttpStatusCode.BadRequest &&
                    await IsInvalidApiKey(response, execution).ConfigureAwait(false)
                    ? StructuredErrorKind.Authentication : ProviderTransport.ClassifyHttpStatus(response.StatusCode);
                return execution.CreateFailure<T>(error, transient: error is StructuredErrorKind.RateLimited or StructuredErrorKind.ProviderUnavailable,
                    status: response.StatusCode, retryAfter: ProviderTransport.GetRetryAfter(response, _clock));
            }

            if(request.Stream)
                return await ReadStream(response, request, output, execution).ConfigureAwait(false);

            using var document = await ProviderTransport.ReadJsonDocumentAsync(response, _maxResponseBytes, execution).ConfigureAwait(false);
            execution.CheckCancellation();
            return ReadResponse(document.RootElement, request, output, execution);
        }
        catch(Exception exception) when(exception is HttpRequestException or IOException)
        {
            return execution.CreateFailure<T>(StructuredErrorKind.TransportFailure, transient: true);
        }
        catch(JsonException)
        {
            return execution.CreateFailure<T>(StructuredErrorKind.InvalidResponse);
        }
    }

    ModelSelection SelectModel(ModelSelection? selection)
    {
        var selected = ProviderSettings.SelectModel(selection, _profiles);
        _ = ModelId(selected);
        return selected;
    }

    static string ModelId(ModelSelection selection)
    {
        var id = selection.ModelId!;
        if(id.StartsWith("models/", StringComparison.Ordinal))
            id = id["models/".Length..];

        if(id.Length == 0 || !Char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !Char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Select a valid Gemini model ID.");

        return id;
    }
}
