// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Linq.Expressions;
using System.Reflection;

namespace InterfaceDB.Repositories.Relationships;

// Allow only projection shapes that cannot hand an entity, nested object, or
// envelope to application code. Constructors run after the validated window.
internal sealed record RelationshipProjection(HashSet<string> Source, HashSet<string> Target)
{
    internal static RelationshipProjection Parse(LambdaExpression selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var paths = new RelationshipProjection(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        if (selector.Body is NewExpression { Arguments.Count: > 0 and <= 128 } constructor)
        {
            foreach (var argument in constructor.Arguments) Add(argument);
        }
        else Add(selector.Body);
        return paths;

        void Add(Expression item)
        {
            if (item is not MemberExpression { Member: PropertyInfo property, Expression: ParameterExpression row }
                || (row != selector.Parameters[0] && row != selector.Parameters[1])
                || !RelationshipPredicate.IsScalar(property.PropertyType))
                throw new NotSupportedException("Select direct scalar properties or construct a result from those properties.");
            RelationshipPath.ValidateReadableProperty(row.Type, property);
            (row == selector.Parameters[0] ? paths.Source : paths.Target).Add(property.Name);
        }
    }
}
