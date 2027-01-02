// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Repositories;

/// <summary>Ownership metadata for compatibility aliases. Composers may redirect aliases
/// contributed by a provider without removing application services or another contract's aliases.</summary>
public sealed record RepositoryCompatibilityAlias(Type ContractType, string DatabaseKey, ServiceDescriptor Descriptor)
{
    public static void Record(IServiceCollection services, Type contractType, string databaseKey,
        HashSet<ServiceDescriptor> before)
    {
        foreach (var descriptor in services.Where(d => !d.IsKeyedService && !before.Contains(d)).ToArray())
            services.AddSingleton(new RepositoryCompatibilityAlias(contractType, databaseKey, descriptor));
    }
}
