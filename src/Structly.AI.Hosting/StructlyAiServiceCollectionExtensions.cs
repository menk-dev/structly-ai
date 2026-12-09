using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Collections.Frozen;

namespace Structly.AI.Hosting;

/// <summary>Registers provider clients and named structured tasks.</summary>
public static class StructlyAiServiceCollectionExtensions
{
    /// <summary>Registers one or more providers and immutable named tasks.</summary>
    public static IHttpClientBuilder AddStructlyAi(this IServiceCollection services, Action<StructlyAiBuilder> configure)
        => AddStructlyAi(services, new ConfigurationBuilder().Build(), configure);

    /// <summary>Registers one or more providers and immutable named tasks.</summary>
    public static IHttpClientBuilder AddStructlyAi(this IServiceCollection services, IConfiguration configuration,
        Action<StructlyAiBuilder> configure, string sectionName = "Structly")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);
        if(services.Any(x => x.ServiceType == typeof(StructlyAi)))
            throw new InvalidOperationException("StructlyAi is already registered.");

        var builder = new StructlyAiBuilder();
        FrozenDictionary<string, object> tasks;
        try
        {
            configure(builder);
        }
        finally
        {
            tasks = builder.Freeze();
        }

        var visitor = new ProviderVisitor(services, configuration.GetSection(sectionName));
        builder.VisitProviders(visitor);
        foreach(var (providerName, configureHttp) in builder.HttpConfigurations)
        {
            if(providerName is null)
            {
                foreach(var registered in visitor.Registered)
                    configureHttp(registered.HttpBuilder);
            }
            else if(visitor.TryGetBuilder(providerName, out var target))
                configureHttp(target);
            else
                throw new InvalidOperationException($"No Structly provider named '{providerName}' is registered.");
        }

        builder.RegisterUsageObserver(services);

        var defaultEntry = builder.DefaultProvider is { } defaultName
            ? visitor.Registered.Single(x => String.Equals(x.Name, defaultName, StringComparison.OrdinalIgnoreCase))
            : visitor.Registered.Count == 1 ? visitor.Registered[0] : default;

        if(defaultEntry.ClientType is not null)
            services.AddTransient<IStructuredClient>(provider => (IStructuredClient)provider.GetRequiredService(defaultEntry.ClientType));

        var providerMap = visitor.Registered.ToFrozenDictionary(x => x.Name, x => x.ClientType, StringComparer.OrdinalIgnoreCase);
        var providerNames = Array.AsReadOnly(visitor.Registered.Select(x => x.Name).ToArray());
        services.AddSingleton(provider => new StructlyAi(provider.GetRequiredService<IServiceScopeFactory>(), tasks, providerMap, providerNames, defaultEntry.Name));
        return defaultEntry.HttpBuilder ?? visitor.Registered[0].HttpBuilder;
    }

    sealed class ProviderVisitor(IServiceCollection services, IConfiguration section) : IAiProviderVisitor
    {
        public List<(string Name, Type ClientType, IHttpClientBuilder HttpBuilder)> Registered { get; } = [];

        public bool TryGetBuilder(string providerName, out IHttpClientBuilder builder)
        {
            foreach(var entry in Registered)
            {
                if(String.Equals(entry.Name, providerName, StringComparison.OrdinalIgnoreCase))
                {
                    builder = entry.HttpBuilder;
                    return true;
                }
            }

            builder = null!;
            return false;
        }

        /// <summary>Registers the selected concrete provider types.</summary>
        public void Visit<TClient, TOptions>(AiProviderDescriptor<TClient, TOptions> descriptor, Action<TOptions>? configure)
            where TClient : class, IStructuredClient where TOptions : class, new()
        {
            var options = services.AddOptions<TOptions>().Bind(section.GetSection(descriptor.SectionName));
            if(configure is not null)
                options.Configure(configure);

            options.PostConfigure<IServiceProvider>((settings, provider) =>
            {
                if(settings is IStructuredUsageOptions usage && provider.GetService<ScopedUsageObserver>() is { } observer)
                    usage.UsageObserver = observer.CreateCallback(provider.GetRequiredService<IServiceScopeFactory>());
            });

            options.ValidateOnStart();
            services.AddSingleton<IValidateOptions<TOptions>>(new ProviderValidator<TClient, TOptions>(descriptor.Factory));
            var httpBuilder = services.AddHttpClient(typeof(TClient).FullName!, http => http.Timeout = Timeout.InfiniteTimeSpan)
                .AddTypedClient<TClient>((http, provider) => descriptor.Factory.Create(http, provider.GetRequiredService<IOptionsMonitor<TOptions>>().CurrentValue));
            if(descriptor.DisableAutomaticRedirects)
                httpBuilder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

            services.AddKeyedTransient<IStructuredClient>(descriptor.SectionName, (provider, _) => provider.GetRequiredService<TClient>());
            Registered.Add((descriptor.SectionName, typeof(TClient), httpBuilder));
        }
    }

    sealed class ProviderValidator<TClient, TOptions>(IStructuredClientFactory<TClient, TOptions> factory) : IValidateOptions<TOptions>
        where TClient : class, IStructuredClient where TOptions : class
    {
        /// <summary>Validates settings without resolving credentials.</summary>
        public ValidateOptionsResult Validate(string? name, TOptions options)
        {
            try
            {
                factory.Validate(options);
                return ValidateOptionsResult.Success;
            }
            catch(ArgumentException)
            {
                return ValidateOptionsResult.Fail("Invalid Structly provider settings. Check model selections, profiles, deadlines and response limits.");
            }
        }
    }
}
