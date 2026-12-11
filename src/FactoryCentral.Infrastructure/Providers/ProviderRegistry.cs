using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using FactoryCentral.Domain.Workers;

namespace FactoryCentral.Infrastructure.Providers;

public class ProviderRegistry
{
    private readonly ConcurrentDictionary<string, IWorkerProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    public ProviderRegistry(IEnumerable<IWorkerProvider> providers)
    {
        foreach (var p in providers)
        {
            _providers[p.Key] = p;
        }
    }

    public IEnumerable<string> Keys => _providers.Keys;

    public IReadOnlyCollection<IWorkerProvider> GetAll() => _providers.Values.ToList();

    public IWorkerProvider GetProvider(string key)
    {
        if (_providers.TryGetValue(key, out var provider))
        {
            return provider;
        }
        throw new KeyNotFoundException($"Provider '{key}' is not registered.");
    }

    public bool TryGetProvider(string key, out IWorkerProvider? provider)
    {
        return _providers.TryGetValue(key, out provider);
    }
}
