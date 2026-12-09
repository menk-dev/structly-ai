namespace Structly.AI;

/// <summary>Selects one or more providers for a registration.</summary>
public class AiProviderBuilder
{
    readonly List<(string Name, Type ClientType, Action<IAiProviderVisitor> Register)> _registrations = [];
    string? _defaultProvider;
    bool _frozen;

    /// <summary>Gets the explicitly selected default provider name, if any.</summary>
    public string? DefaultProvider => _defaultProvider;

    /// <summary>Gets the number of registered providers.</summary>
    public int ProviderCount => _registrations.Count;

    /// <summary>Selects a provider and defers its options callback.</summary>
    public void ConfigureProvider<TClient, TOptions>(AiProviderDescriptor<TClient, TOptions> descriptor, Action<TOptions>? configure = null)
        where TClient : class, IStructuredClient where TOptions : class, new()
    {
        if(_frozen)
            throw new InvalidOperationException("Provider configuration has completed.");

        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.SectionName);
        ArgumentNullException.ThrowIfNull(descriptor.Factory);
        if(_registrations.Any(x => String.Equals(x.Name, descriptor.SectionName, StringComparison.OrdinalIgnoreCase) || x.ClientType == typeof(TClient)))
            throw new InvalidOperationException("A provider with this name or client type is already selected.");

        _registrations.Add((descriptor.SectionName, typeof(TClient), visitor => visitor.Visit(descriptor, configure)));
    }

    /// <summary>Selects which registered provider is used when no provider name is specified.</summary>
    public void UseDefaultProvider(string name)
    {
        if(_frozen)
            throw new InvalidOperationException("Provider configuration has completed.");

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _defaultProvider = name;
    }

    /// <summary>Prevents further provider selection.</summary>
    public void FreezeProvider() => _frozen = true;

    /// <summary>Dispatches a single selected provider to a registration visitor.</summary>
    public void VisitProvider(IAiProviderVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if(!_frozen)
            throw new InvalidOperationException("Provider configuration has not completed.");

        if(_registrations.Count != 1)
            throw new InvalidOperationException("Select exactly one provider.");

        if(_defaultProvider is not null && !String.Equals(_registrations[0].Name, _defaultProvider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The configured default provider is not registered.");

        _registrations[0].Register(visitor);
    }

    /// <summary>Dispatches all selected providers to a registration visitor in registration order.</summary>
    public void VisitProviders(IAiProviderVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        if(!_frozen)
            throw new InvalidOperationException("Provider configuration has not completed.");

        if(_registrations.Count == 0)
            throw new InvalidOperationException("Select at least one provider.");

        if(_defaultProvider is not null && !_registrations.Any(x => String.Equals(x.Name, _defaultProvider, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The configured default provider is not registered.");

        foreach(var registration in _registrations)
            registration.Register(visitor);
    }
}
