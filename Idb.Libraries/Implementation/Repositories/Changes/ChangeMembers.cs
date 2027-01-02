// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories;

// Bind once per actual implementation. Only read auto-properties and our generated
// properties. A custom getter may perform I/O, decrypt or return computed values.
internal sealed class ChangeMembers<T> where T : class, IStoredContract<T>
{
    private static readonly ConditionalWeakTable<Type, ChangeMembers<T>> Types = new();
    internal static ChangeMembers<T> For(T entity) => Types.GetValue(entity.GetType(), static type => new(type));

    internal readonly ChangeMember<T>[] All = [];
    internal readonly ChangeMember<T>[] Unobserved = [];
    internal readonly bool Complete;

    private ChangeMembers(Type type)
    {
        if (type.Assembly.IsDynamic || type.BaseType != typeof(object)) return;
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var properties = new List<ChangeMember<T>>();
        foreach (var property in type.GetProperties(members))
        {
            if (property.Name == nameof(IStoredContract<T>.Envelope) && property.PropertyType == typeof(IObjectEnvelope<T>))
                continue;
            if (property.GetMethod is not { IsPublic: true } get || property.SetMethod is not { IsPublic: true } set ||
                property.GetIndexParameters().Length != 0) return;
            bool generated = set.IsDefined(typeof(GeneratedChangeSetterAttribute));
            if (!generated && (!get.IsDefined(typeof(CompilerGeneratedAttribute)) ||
                !set.IsDefined(typeof(CompilerGeneratedAttribute)) ||
                type.GetField($"<{property.Name}>k__BackingField", members)?.IsDefined(typeof(CompilerGeneratedAttribute)) != true))
                return;
            var value = property.PropertyType;
            bool array = value.IsSZArray;
            bool list = value.IsGenericType && value.GetGenericTypeDefinition() == typeof(List<>);
            var element = array ? value.GetElementType()! : list ? value.GetGenericArguments()[0] : value;
            var scalar = Nullable.GetUnderlyingType(element) ?? element;
            if (!(scalar.IsPrimitive || scalar.IsEnum || scalar == typeof(string) || scalar == typeof(decimal) ||
                  scalar == typeof(DateTime) || scalar == typeof(DateTimeOffset) || scalar == typeof(Guid) ||
                  scalar == typeof(TimeSpan) || scalar == typeof(DateOnly) || scalar == typeof(TimeOnly))) return;

            bool observed = generated && !array && !list;
            if (RuntimeFeature.IsDynamicCodeSupported)
            {
                var member = array ? typeof(ArrayChangeMember<,,>) : list ? typeof(ListChangeMember<,,>) : typeof(ScalarChangeMember<,,>);
                properties.Add((ChangeMember<T>)Activator.CreateInstance(member.MakeGenericType(typeof(T), type, element),
                    property, observed)!);
            }
            else
            {
                // NativeAOT cannot instantiate an arbitrary closed generic reader.
                // Keep the same member eligibility, snapshots and setter callbacks.
                var constructor = list ? value.GetConstructor(Type.EmptyTypes) : null;
                if (list && constructor is null) return;
                properties.Add(new ReflectedChangeMember<T>(property, observed, constructor));
            }
        }
        if (!StoredContractChangeTracking.HasExpectedFields(type, type.GetFields(members), properties.Count + 1)) return;
        All = properties.ToArray();
        Unobserved = All.Where(static m => !m.Observed).ToArray();
        Complete = true;
    }
}

internal abstract class ChangeMember<T>(PropertyInfo member, bool observed)
{
    internal readonly string Name = member.Name;
    internal readonly bool Observed = observed;
    internal abstract object? Capture(T entity);
    internal abstract bool Differs(T entity, object? original);
    internal abstract void Restore(T entity, object? original);
}

// Used only on runtimes without dynamic code. The validated property is a
// scalar, a one-dimensional array or a List<> of the supported scalar types.
internal sealed class ReflectedChangeMember<T> : ChangeMember<T>
{
    private readonly PropertyInfo _property;
    private readonly ConstructorInfo? _listConstructor;

    internal ReflectedChangeMember(PropertyInfo property, bool observed, ConstructorInfo? listConstructor)
        : base(property, observed) => (_property, _listConstructor) = (property, listConstructor);

    internal override object? Capture(T entity) => Snapshot(_property.GetValue(entity));

    private object? Snapshot(object? value)
    {
        if (value is Array array) return array.Clone();
        if (value is not IList list) return value;
        var copy = (IList)_listConstructor!.Invoke(null);
        for (int i = 0; i < list.Count; i++) copy.Add(list[i]);
        return copy;
    }

    internal override bool Differs(T entity, object? original)
    {
        var current = _property.GetValue(entity);
        if (original is not IList before) return !Equals(original, current);
        if (current is not IList after || before.Count != after.Count) return true;
        for (int i = 0; i < before.Count; i++)
            if (!Equals(before[i], after[i])) return true;
        return false;
    }

    internal override void Restore(T entity, object? original) => _property.SetValue(entity, Snapshot(original));
}

internal class ScalarChangeMember<T, TModel, TValue>(PropertyInfo member, bool observed)
    : ChangeMember<T>(member, observed) where TModel : class, T
{
    private readonly Func<TModel, TValue> _read = member.GetMethod!.CreateDelegate<Func<TModel, TValue>>();
    private readonly Action<TModel, TValue> _write = member.SetMethod!.CreateDelegate<Action<TModel, TValue>>();
    protected TValue Read(T entity) => _read((TModel)entity!);
    protected void Write(T entity, TValue value) => _write((TModel)entity!, value);
    internal override object? Capture(T entity) => Read(entity);
    internal override bool Differs(T entity, object? original) =>
        !EqualityComparer<TValue>.Default.Equals(Read(entity), (TValue)original!);
    internal override void Restore(T entity, object? original) => Write(entity, (TValue)original!);
}

internal sealed class ArrayChangeMember<T, TModel, TItem>(PropertyInfo member, bool observed)
    : ScalarChangeMember<T, TModel, TItem[]?>(member, observed) where TModel : class, T
{
    internal override object? Capture(T entity) => Read(entity)?.AsSpan().ToArray();
    internal override bool Differs(T entity, object? original)
    {
        var current = Read(entity);
        return original is TItem[] before ? current is null || !before.AsSpan().SequenceEqual(current)
            : current is not null;
    }
    internal override void Restore(T entity, object? original) => Write(entity, ((TItem[]?)original)?.AsSpan().ToArray());
}

internal sealed class ListChangeMember<T, TModel, TItem>(PropertyInfo member, bool observed)
    : ScalarChangeMember<T, TModel, List<TItem>?>(member, observed) where TModel : class, T
{
    internal override object? Capture(T entity) => Read(entity)?.ToArray();
    internal override bool Differs(T entity, object? original)
    {
        var current = Read(entity);
        return original is TItem[] before ? current is null || !before.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(current))
            : current is not null;
    }
    internal override void Restore(T entity, object? original) => Write(entity, original is TItem[] values ? new(values) : null);
}
