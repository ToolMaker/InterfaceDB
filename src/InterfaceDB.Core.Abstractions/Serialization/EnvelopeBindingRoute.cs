// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace InterfaceDB.Contracts;

// Only call an application's Envelope getter after verifying that it is a plain
// field read. In particular, never call a proxy or an explicit second getter.
internal static class EnvelopeBindingRoute
{
    internal static readonly ConditionalWeakTable<Type, Func<object, IChangeBindingSlot?>> Readers = new();

    internal static IChangeBindingSlot? Read(object entity) =>
        Readers.TryGetValue(entity.GetType(), out var read) ? read(entity) : null;
}

internal static class EnvelopeBindingRoute<T> where T : class, IStoredContract<T>
{
    private static readonly ConditionalWeakTable<Type, object> Decisions = new();
    private static readonly object Allowed = new(), Denied = new();
    private static Type? _last, _lastDenied;

    internal static bool Supports(T entity) => Supports(entity.GetType());

    internal static bool Supports(Type type)
    {
        if (ReferenceEquals(Volatile.Read(ref _last), type)) return true;
        if (ReferenceEquals(Volatile.Read(ref _lastDenied), type)) return false;
        if (!ReferenceEquals(Decisions.GetValue(type, static t => Inspect(t) ? Allowed : Denied), Allowed))
        {
            if (!type.IsCollectible) Volatile.Write(ref _lastDenied, type);
            return false;
        }
        EnvelopeBindingRoute.Readers.GetValue(type, static _ => static item => ((T)item).Envelope as IChangeBindingSlot);
        // Do not root a collectible application assembly for a shared contract.
        if (!type.IsCollectible) Volatile.Write(ref _last, type);
        return true;
    }

    // This inspection is optional. Do not ask the linker to keep an application's
    // private members just to optimize tracking. Missing metadata or IL means no.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Missing IL disables the optimization.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Inspection is optional and fails closed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2080", Justification = "Inspection is optional and fails closed.")]
    private static bool Inspect(Type type)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !type.IsSealed || type.IsGenericType ||
            type.Assembly.IsDynamic || type.BaseType != typeof(object) ||
            typeof(IGeneratedChangeTracking).IsAssignableFrom(type) ||
            AppContext.TryGetSwitch("InterfaceDB.DisableEnvelopeTracking", out bool disabled) && disabled)
            return false;
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        try
        {
            if (type.GetInterfaces().Count(static i => i.IsGenericType &&
                    i.GetGenericTypeDefinition() == typeof(IStoredContract<>)) != 1 ||
                type.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public).Length != 0)
                return false;

            var property = type.GetProperty(nameof(IStoredContract<T>.Envelope), members);
            if (property?.PropertyType != typeof(IObjectEnvelope<T>) ||
                property.GetMethod is not { IsPublic: true, IsStatic: false } get ||
                property.SetMethod is not { IsPrivate: true, IsStatic: false } set ||
                !get.IsDefined(typeof(CompilerGeneratedAttribute)) ||
                !set.IsDefined(typeof(CompilerGeneratedAttribute)) ||
                type.GetField("<Envelope>k__BackingField", members) is not { IsPrivate: true, IsStatic: false } field ||
                !field.IsDefined(typeof(CompilerGeneratedAttribute)) || field.FieldType != property.PropertyType)
                return false;

            var map = type.GetInterfaceMap(typeof(IStoredContract<T>));
            int index = Array.FindIndex(map.InterfaceMethods, static m => m.Name == "get_Envelope");
            if (index < 0 || map.TargetMethods[index] != get) return false;

            // Require exactly ldarg.0, [ldarg.1], ldfld/stfld <field>, ret.
            if (get.GetMethodBody()?.GetILAsByteArray() is not [0x02, 0x7b, .. var read, 0x2a] ||
                set.GetMethodBody()?.GetILAsByteArray() is not [0x02, 0x03, 0x7d, .. var write, 0x2a] ||
                read.Length != 4 || write.Length != 4 ||
                BinaryPrimitives.ReadInt32LittleEndian(read) != field.MetadataToken ||
                BinaryPrimitives.ReadInt32LittleEndian(write) != field.MetadataToken)
                return false;

            // A false positive only sends the type to the identity table. Include
            // constructors, record copy constructors, closures and static methods.
            foreach (var member in type.GetMethods(members).Cast<MethodBase>().Concat(type.GetConstructors(members)))
            {
                if (member == get || member == set) continue;
                if (member.GetMethodBody()?.GetILAsByteArray() is not { } bytes) return false;
                for (int i = 0; i <= bytes.Length - sizeof(int); i++)
                {
                    int token = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i));
                    if (token == set.MetadataToken || token == field.MetadataToken) return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or
            AmbiguousMatchException or TypeLoadException or BadImageFormatException or ArgumentException or
            MemberAccessException or System.Security.SecurityException or FileNotFoundException)
        {
            return false;
        }
    }
}
