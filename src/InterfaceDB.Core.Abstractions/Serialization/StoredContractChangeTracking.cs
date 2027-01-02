// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace InterfaceDB.Contracts;

/// <summary>Generated implementation detail of <see cref="TrackedObjectAttribute"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IGeneratedChangeTracking
{
    /// <summary>Pass the generated instance slot to this synchronous request.</summary>
    void AccessChangeTracking(ref ChangeTrackingAccess request);
}

/// <summary>
/// Opaque access to a generated slot. Only InterfaceDB can create a write request.
/// A default request can neither change the slot nor expose the repository to application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public ref struct ChangeTrackingAccess
{
    /// <summary>Local state for one generated model. This field is excluded from storage.</summary>
    public struct Slot
    {
        internal IObjectBinding? Binding;
    }

    private readonly bool _write;
    internal IObjectBinding? Value { get; private set; }

    internal ChangeTrackingAccess(IObjectBinding? value)
    {
        Value = value;
        _write = true;
    }

    /// <summary>Called by the generated explicit interface implementation.</summary>
    public void Apply(ref Slot slot)
    {
        if (_write) Volatile.Write(ref slot.Binding, Value);
        else Value = Volatile.Read(ref slot.Binding);
    }
}

/// <summary>Local editing operations for objects returned by InterfaceDB.</summary>
public static class StoredContractChangeTracking
{
    // Fallback for custom lifetimes, mutable envelopes and uninspectable models.
    // The key is the application instance even if its contract implements equality.
    private static readonly ConditionalWeakTable<object, IObjectBinding> Bindings = new();

    extension<TContract>(IStoredContract<TContract> entity)
        where TContract : class, IStoredContract<TContract>
    {
        /// <summary>True for pending edits and new objects. Unknown changes are treated conservatively.</summary>
        public bool IsChanged
        {
            get
            {
                ArgumentNullException.ThrowIfNull(entity);
                return TryGet(entity, out var binding) ? binding.IsChanged
                    : entity.Envelope is not { Revision: > 0 } || entity is not IChangeTracking tracker || tracker.IsChanged;
            }
        }

        /// <summary>Save local changes through the originating repository and return its accepted object.</summary>
        public ValueTask<PersistChangesResult<TContract>> PersistChangesAsync(CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(entity);
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<PersistChangesResult<TContract>>(cancellationToken);
            if (entity is not TContract model)
                throw new InvalidOperationException("The model must implement its stored contract.");
            return Find(model) is { } binding
                ? binding.PersistAsync(cancellationToken)
                : ValueTask.FromResult(new PersistChangesResult<TContract>(model, false, NoRepository()));
        }

        /// <summary>Discard local edits using the configured tracker. Continue editing the returned instance.</summary>
        public ValueTask<TContract> RejectChangesAsync(bool reloadFromStore = false, CancellationToken cancellationToken = default)
            => Required(entity).RejectAsync(reloadFromStore, cancellationToken);

        public ValueTask<TContract> RejectChangesAsync(CancellationToken token)
            => Required(entity).RejectAsync(false, token);
    }

    /// <summary>Notify a tracker immediately before an assignment. Generated setters invoke this automatically.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void PropertyChanging(object entity, string propertyName)
    {
        if (TryGet(entity, out var binding))
            binding.PropertyChanging(propertyName);
    }

    internal static IObjectBinding<T>? Find<T>(T entity) where T : class, IStoredContract<T>
        => Find(entity, out _);

    internal static IObjectBinding<T>? Find<T>(T entity, out IGeneratedChangeTracking? host)
        where T : class, IStoredContract<T>
    {
        host = entity as IGeneratedChangeTracking;
        return TryGet(entity, host, out var binding) ? binding as IObjectBinding<T> : null;
    }

    // The repository already read the envelope. Its built-in slot is a
    // direct lookup, and a shared envelope must never identify another draft.
    internal static IObjectBinding<T>? Find<T>(T entity, IObjectEnvelope<T> envelope,
        out IGeneratedChangeTracking? host) where T : class, IStoredContract<T>
    {
        host = entity as IGeneratedChangeTracking;
        if (host is not null)
            return ReadGenerated(entity, host, out var generated) ? generated as IObjectBinding<T> : null;
        if (envelope is IChangeBindingSlot slot && slot.ChangeBinding is IObjectBinding<T> current &&
            ReferenceEquals(current.Target, entity)) return current;
        return Bindings.TryGetValue(entity, out var retained) ? retained as IObjectBinding<T> : null;
    }

    // Old engine assemblies cannot notify us about envelope replacement.
    internal static void Attach<T>(T entity, IObjectBinding<T> binding) where T : class, IStoredContract<T>
        => Attach(entity, binding, entity as IGeneratedChangeTracking);

    internal static void Attach<T>(T entity, IObjectBinding<T> binding, IGeneratedChangeTracking? host)
        where T : class, IStoredContract<T>
    {
        if (host is not null)
        {
            var request = new ChangeTrackingAccess(binding);
            host.AccessChangeTracking(ref request);
        }
        else Retain(entity, binding);
    }

    internal static void Attach<T>(T entity, IObjectBinding<T> binding, IGeneratedChangeTracking? host,
        IObjectEnvelope<T> envelope) where T : class, IStoredContract<T>
    {
        if (host is not null || !ReferenceEquals(binding.Target, entity) ||
            !EnvelopeBindingRoute<T>.Supports(entity))
        {
            Attach(entity, binding, host);
            return;
        }

        lock (BindingTransitions.For(entity))
        {
            // A released draft stays in the table. It must never have two
            // different owners, even if the original envelope is reused later.
            var current = entity.Envelope;
            if (!ReferenceEquals(current, envelope))
            {
                // A user tracker factory can re-enter the repository, and a save
                // can replace the envelope while that factory runs. Never hide
                // a newer association behind an older one.
                if (!(current is IChangeBindingSlot other && ReferenceEquals(other.ChangeBinding?.Target, entity)) &&
                    !Bindings.TryGetValue(entity, out _))
                    Retain(entity, binding);
                return;
            }
            if (envelope is IChangeBindingSlot slot && ReferenceEquals(envelope.ObjectInstance, entity) &&
                !Bindings.TryGetValue(entity, out _))
                slot.ChangeBinding = binding;
            else
                Retain(entity, binding);
        }
    }

    internal static void Retain(object entity, IObjectBinding binding) => Bindings.AddOrUpdate(entity, binding);

    internal static Action<object, IObjectEnvelope<T>?> ProtectReplacement<T>(Type type,
        Action<object, IObjectEnvelope<T>?> setter) where T : class, IStoredContract<T>
    {
        // Only a verified, compiler-generated field assignment is wrapped.
        if (!EnvelopeBindingRoute<T>.Supports(type)) return setter;
        return (entity, next) =>
        {
            lock (BindingTransitions.For(entity))
            {
                if (((T)entity).Envelope is IChangeBindingSlot old && !ReferenceEquals(old, next) &&
                    old.ChangeBinding is { } current && ReferenceEquals(current.Target, entity))
                {
                    Retain(entity, current);
                    old.ChangeBinding = null;
                }
                setter(entity, next);
            }
        };
    }

    private static bool TryGet(object entity,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IObjectBinding? binding)
        => TryGet(entity, entity as IGeneratedChangeTracking, out binding);

    private static bool TryGet(object entity, IGeneratedChangeTracking? host,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IObjectBinding? binding)
    {
        if (host is not null) return ReadGenerated(entity, host, out binding);
        binding = EnvelopeBindingRoute.Read(entity)?.ChangeBinding;
        return binding is not null && ReferenceEquals(binding.Target, entity) ||
            Bindings.TryGetValue(entity, out binding);
    }

    private static bool ReadGenerated(object entity, IGeneratedChangeTracking host,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IObjectBinding? binding)
    {
        var request = default(ChangeTrackingAccess);
        host.AccessChangeTracking(ref request);
        // Never let an application-created shallow copy edit the original draft.
        binding = request.Value;
        if (binding is not null && ReferenceEquals(binding.Target, entity)) return true;
        binding = null;
        return false;
    }

    // Called only on a fresh, unpublished MemberwiseClone. The original keeps its binding.
    internal static void ClearClonedBinding(object clone)
    {
        if (clone is not IGeneratedChangeTracking host) return;
        var clear = new ChangeTrackingAccess(null);
        host.AccessChangeTracking(ref clear);
    }

    // Layout checks run once per model. Ignore only the slot emitted by our generator.
    internal static bool HasExpectedFields(Type type, System.Reflection.FieldInfo[] fields, int count)
    {
        if (!typeof(IGeneratedChangeTracking).IsAssignableFrom(type)) return fields.Length == count;
        return fields.Length == count + 1 && fields.Count(IsGeneratedSlot) == 1;
    }

    internal static bool IsGeneratedSlot(System.Reflection.FieldInfo field) =>
        field.FieldType == typeof(ChangeTrackingAccess.Slot) && field.IsPrivate &&
        field.IsDefined(typeof(CompilerGeneratedAttribute), false) &&
        field.IsDefined(typeof(NonSerializedAttribute), false);

    private static IObjectBinding<T> Required<T>(IStoredContract<T> entity) where T : class, IStoredContract<T>
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity is T model && Find(model) is { } binding
            ? binding
            : throw NoRepository();
    }

    private static InvalidOperationException NoRepository()
        => new("This object has no originating repository. Use repository.SaveAsync for a new object and continue with the returned entity.");
}

internal interface IObjectBinding
{
    object? Target { get; }
    bool IsChanged { get; }
    void PropertyChanging(string propertyName);
}

internal interface IObjectBinding<T> : IObjectBinding where T : class, IStoredContract<T>
{
    // Bindings from the previous engine already expose their draft as a change context.
    object? IObjectBinding.Target => (this as IObjectChangeContext<T>)?.Entity;
    ValueTask<PersistChangesResult<T>> PersistAsync(CancellationToken cancellationToken);
    ValueTask<T> RejectAsync(bool reloadFromStore, CancellationToken cancellationToken);
}
