// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Runtime.CompilerServices;

namespace InterfaceDB.Contracts;

internal interface IChangeBindingSlot
{
    IObjectBinding? ChangeBinding { get; set; }
}

internal static class BindingTransitions
{
    // Serialize changes to the same draft across envelopes. Never lock a public
    // object, allocate a lock per result or execute a user setter under a lock.
    private static readonly Lock[] Gates = Enumerable.Range(0, 256).Select(static _ => new Lock()).ToArray();
    internal static Lock For(object entity) => Gates[RuntimeHelpers.GetHashCode(entity) & (Gates.Length - 1)];
}

internal struct EnvelopeInstance<T> where T : class, IStoredContract<T>
{
    private T? _value;
    private IObjectBinding? _binding;

    internal IObjectBinding? Binding
    {
        get => Volatile.Read(ref _binding);
        set => Volatile.Write(ref _binding, value);
    }

    internal T? Value
    {
        get => Volatile.Read(ref _value);
        set
        {
            while (true)
            {
                var prior = Volatile.Read(ref _value);
                if (ReferenceEquals(prior, value)) return;
                if (prior is null)
                {
                    if (Interlocked.CompareExchange(ref _value, value, null) is null) return;
                    continue;
                }

                lock (BindingTransitions.For(prior))
                {
                    if (!ReferenceEquals(Volatile.Read(ref _value), prior)) continue;
                    if (Binding is { } binding)
                    {
                        StoredContractChangeTracking.Retain(prior, binding);
                        Binding = null;
                    }
                    Volatile.Write(ref _value, value);
                    return;
                }
            }
        }
    }
}
