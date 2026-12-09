using Microsoft.Extensions.DependencyInjection;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Structly.AI.Hosting;

/// <summary>Executes registered AI tasks with a fresh client and dependency injection scope per call.</summary>
public sealed class StructlyAi
{
    readonly IServiceScopeFactory _scopeFactory;
    readonly FrozenDictionary<string, object> _tasks;
    readonly FrozenDictionary<string, Type> _providers;

    internal StructlyAi(IServiceScopeFactory scopeFactory, FrozenDictionary<string, object> tasks,
        FrozenDictionary<string, Type> providers, IReadOnlyList<string> providerNames, string? defaultProvider)
    {
        _scopeFactory = scopeFactory;
        _tasks = tasks;
        _providers = providers;
        Providers = providerNames;
        DefaultProvider = defaultProvider;
    }

    /// <summary>Gets the registered provider names in registration order.</summary>
    public IReadOnlyList<string> Providers { get; }

    /// <summary>Gets the default provider name, or null when multiple providers are registered without a default.</summary>
    public string? DefaultProvider { get; }

    /// <summary>Executes a typed task reference on the default provider with text input.</summary>
    public Task<StructuredResult<T>> ExecuteAsync<T>(AiTaskReference<T> reference, string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return ExecuteTaskAsync<T>(reference.Name, input, cancellationToken);
    }

    /// <summary>Executes a typed task reference on the default provider with per-call settings.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteAsync<T>(AiTaskReference<T> reference, StructuredRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return ExecuteTaskAsync<T>(reference.Name, request, cancellationToken);
    }

    /// <summary>Executes a typed task reference on the named provider with text input.</summary>
    public Task<StructuredResult<T>> ExecuteAsync<T>(string provider, AiTaskReference<T> reference, string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return ExecuteTaskAsync<T>(provider, reference.Name, input, cancellationToken);
    }

    /// <summary>Executes a typed task reference on the named provider with per-call settings.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteAsync<T>(string provider, AiTaskReference<T> reference, StructuredRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return ExecuteTaskAsync<T>(provider, reference.Name, request, cancellationToken);
    }

    /// <summary>Executes a named task on the default provider with text input.</summary>
    public Task<StructuredResult<T>> ExecuteTaskAsync<T>(string name, string input, CancellationToken cancellationToken = default)
        => ExecuteTaskAsync<T>(name, new StructuredRequest { Input = input }, cancellationToken);

    /// <summary>Executes a named task on the default provider with per-call settings. Lookup and output-type errors throw before client resolution.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteTaskAsync<T>(string name, StructuredRequest request, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync<T>(null, name, request, cancellationToken);

    /// <summary>Executes a named task on the named provider with text input.</summary>
    public Task<StructuredResult<T>> ExecuteTaskAsync<T>(string provider, string name, string input, CancellationToken cancellationToken = default)
        => ExecuteTaskAsync<T>(provider, name, new StructuredRequest { Input = input }, cancellationToken);

    /// <summary>Executes a named task on the named provider with per-call settings. Lookup and output-type errors throw before client resolution.</summary>
    [OverloadResolutionPriority(1)]
    public Task<StructuredResult<T>> ExecuteTaskAsync<T>(string provider, string name, StructuredRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        return ExecuteCoreAsync<T>(provider, name, request, cancellationToken);
    }

    async Task<StructuredResult<T>> ExecuteCoreAsync<T>(string? provider, string name, StructuredRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(request);
        if(!_tasks.TryGetValue(name, out var definition))
            throw new KeyNotFoundException("No AI task is registered with this name.");

        if(definition is not NamedAiTask<T> task)
            throw new InvalidOperationException("The registered AI task has a different output type.");

        Type? clientType = null;
        if(provider is not null)
        {
            if(!_providers.TryGetValue(provider, out clientType))
                throw new KeyNotFoundException($"No AI provider is registered with the name '{provider}'.");
        }
        else if(DefaultProvider is null)
            throw new InvalidOperationException("Multiple providers are registered. Specify a provider name or configure a default provider.");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var client = clientType is not null
            ? (IStructuredClient)scope.ServiceProvider.GetRequiredService(clientType)
            : scope.ServiceProvider.GetRequiredService<IStructuredClient>();
        return await task.ExecuteAsync(client, request, cancellationToken).ConfigureAwait(false);
    }
}
