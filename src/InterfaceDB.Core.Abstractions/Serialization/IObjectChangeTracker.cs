// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.ComponentModel;

namespace InterfaceDB.Contracts;

/// <summary>Creates an independent tracker for each draft returned by a repository.</summary>
public interface IObjectChangeTrackerFactory<T> where T : class, IStoredContract<T>
{
    IObjectChangeTracker<T> Create(IObjectChangeContext<T> context);
}

/// <summary>Provides the draft and a fresh read through its original authorized repository.</summary>
public interface IObjectChangeContext<T> where T : class, IStoredContract<T>
{
    T Entity { get; }
    ValueTask<T> ReloadAsync(CancellationToken cancellationToken = default);
}

/// <summary>Local edit state. A repository owns the tracker, including acceptance after a successful save.</summary>
public interface IObjectChangeTracker<T> : IChangeTracking where T : class, IStoredContract<T>
{
    void MarkChanged();

    /// <summary>Called before the assignment, allowing lazy capture of the previous value.</summary>
    void PropertyChanging(string propertyName) => MarkChanged();

    /// <summary>Returns the restored or reloaded object. May return a different instance.</summary>
    ValueTask<T> RejectChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Opt a sealed partial class into storing its repository binding on the object.
/// The model must support a private, non-serialized field. Use a fresh instance for copies.
/// Tracking behavior is still selected by the repository's tracker factory.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class TrackedObjectAttribute : Attribute;

/// <summary>Generates the implementation of a partial C# get/set property with edit notification.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class TrackedPropertyAttribute : Attribute;

/// <summary>Identifies a setter that always sends a change notification before assignment.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class GeneratedChangeSetterAttribute : Attribute;

/// <summary>Result of an awaited single-object save. Use Entity for subsequent edits.</summary>
/// <param name="WasStored">True if the repository accepted a write under its configured durability policy.</param>
/// <param name="Entity">The accepted object, or the original draft for a local no-op.</param>
/// <param name="Exception">The original save failure, or null for a write or a clean skip.</param>
public readonly record struct PersistChangesResult<T>(T Entity, bool WasStored, Exception? Exception = null)
    where T : class, IStoredContract<T>
{
    public bool HasException => Exception is not null;
    public bool WasSkipped => !WasStored && Exception is null;
}
