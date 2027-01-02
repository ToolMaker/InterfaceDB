// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Frozen;
using System.Reflection;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Only the approved fields belong to the schema. Resolve the caller, store and snapshot on each request.</summary>
internal sealed class StudioLayerFields
{
    public FrozenDictionary<string, PropertyInfo> Dimensions { get; }
    public FrozenDictionary<string, PropertyInfo> Measures { get; }

    public StudioLayerFields(StudioLayerOptions settings, bool canRead, IEnumerable<PropertyInfo> approvedFields)
    {
        if (!StudioLayerInfo.ValidDefault(settings.DefaultRecordRead, settings.AllowRecordCache) ||
            !StudioLayerInfo.ValidDefault(settings.DefaultReportRead, settings.AllowReportCache) ||
            settings.MaximumRows is < 1 or > 1_000_000 || settings.MaximumGroups is < 1 or > 1_000 ||
            settings.LifetimeSeconds is < 1 or > 3_600 || settings.Dimensions.Length > 64 || settings.Measures.Length > 64 ||
            (settings.Dimensions.Length == 0 && (settings.AllowReportCache || settings.Measures.Length > 0)))
            throw new ArgumentException("Invalid Studio layer options.");
        if ((settings.AllowRecordCache || settings.Dimensions.Length != 0) &&
            (settings.SnapshotId is null || !canRead))
            throw new ArgumentException("Studio caches and reports require a readable source and a stable snapshot identity.");

        var properties = approvedFields.ToDictionary(p => p.Name, StringComparer.Ordinal);
        FrozenDictionary<string, PropertyInfo> Resolve(string[] names, bool measure)
        {
            var result = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (!StudioLimits.ValidAlias(name) || !properties.TryGetValue(name, out var field) ||
                    !result.TryAdd(name, field))
                    throw new ArgumentException("Studio layers only accept approved scalar fields.");
                var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
                var numeric = !type.IsEnum && Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.UInt16
                    or TypeCode.Int16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal;
                if (!numeric && (measure || !(type.IsEnum || type == typeof(string) || type == typeof(bool) ||
                    type == typeof(DateOnly) || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(Guid))))
                    throw new ArgumentException("Choose scalar dimensions and integer or decimal measures.");
            }
            return result.ToFrozenDictionary(StringComparer.Ordinal);
        }

        Dimensions = Resolve(settings.Dimensions, false);
        Measures = Resolve(settings.Measures, true);
    }
}
