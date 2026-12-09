namespace Structly.AI.Providers;

/// <summary>Shared validation, profile snapshotting and credential resolution helpers for provider clients.</summary>
public static class ProviderSettings
{
    /// <summary>Validates common provider transport settings, clock and response ceilings.</summary>
    public static void ValidateTransport(Uri? baseAddress, TimeProvider? clock, TimeSpan totalTimeout,
        TimeSpan? inactivityTimeout, int maxResponseBytes, int maxImageResponseBytes)
    {
        if(clock is null || !ProviderExecution.ValidTimeout(totalTimeout) || inactivityTimeout is { } idle && idle <= TimeSpan.Zero)
            throw new ArgumentException("Invalid execution clock or deadlines.");

        if(baseAddress is null || !baseAddress.IsAbsoluteUri ||
            baseAddress.Scheme is not ("https" or "http") || !baseAddress.AbsolutePath.EndsWith('/') ||
            baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0 || baseAddress.UserInfo.Length != 0 ||
            maxResponseBytes <= 0 || maxImageResponseBytes <= 0)
            throw new ArgumentException("Invalid API directory URI or response size ceiling.");
    }

    /// <summary>Validates and copies named model profiles into a detached dictionary.</summary>
    public static Dictionary<string, ModelSelection> SnapshotProfiles(IReadOnlyDictionary<string, ModelSelection> profiles, bool allowReasoning)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var snapshot = new Dictionary<string, ModelSelection>(profiles, StringComparer.Ordinal);
        foreach(var (name, profile) in snapshot)
        {
            if(String.IsNullOrWhiteSpace(name) || profile is null)
                throw new ArgumentException("Invalid model profile.");

            profile.Validate();
            if(profile.ModelId is null || !allowReasoning && profile.ReasoningEffort is not null)
                throw new ArgumentException(allowReasoning
                    ? "Profiles must select explicit model IDs."
                    : "Auxiliary profiles require explicit model IDs without reasoning.");
        }

        return snapshot;
    }

    /// <summary>Validates a model selection and resolves named profiles against the supplied map.</summary>
    public static ModelSelection SelectModel(ModelSelection? selection, IReadOnlyDictionary<string, ModelSelection> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if(selection is null)
            throw new ArgumentException("Select a model or profile.");

        selection.Validate();
        if(selection.ProfileName is not { } name)
            return selection;

        if(!profiles.TryGetValue(name, out var profile))
            throw new ArgumentException("Unknown model profile.");

        return profile with { ReasoningEffort = selection.ReasoningEffort ?? profile.ReasoningEffort };
    }

    /// <summary>Resolves the effective credential factory from an explicit resolver, static key or environment variable opt-in.</summary>
    public static Func<CancellationToken, ValueTask<string?>>? ResolveCredentialResolver(
        Func<CancellationToken, ValueTask<string?>>? resolver, string? apiKey, bool useEnvironmentApiKey, string environmentVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        return resolver ?? (String.IsNullOrWhiteSpace(apiKey)
            ? useEnvironmentApiKey ? Credentials.FromEnvironment(environmentVariable) : null
            : Credentials.FromStatic(apiKey));
    }
}
