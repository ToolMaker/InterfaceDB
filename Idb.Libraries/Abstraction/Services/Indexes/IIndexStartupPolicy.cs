// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>Recovery of persisted search indexes. Live maintenance continues with every choice.</summary>
public enum IndexStartupStrategy
{
    /// <summary>Verify the saved copy against the source. Apply tracked changes where available.
    /// Rebuild when the copy cannot be verified.</summary>
    ValidateAndRepair = 0,

    /// <summary>Ignore the saved copy and build from the current authorized source.
    /// A new checkpoint can still be written.</summary>
    Rebuild = 1,

    /// <summary>Resume a verified checkpoint through the source change feed. If the provider
    /// has no restart cursor, use a verified source identity. Rebuild on missing history.</summary>
    ReplayChanges = 2
}

/// <summary>Describes the index owner at startup. HasChangeFeed indicates that the provider
/// can attempt replay. Every resumed cursor still requires validation against the current source.</summary>
public readonly record struct IndexStartupContext(Type Contract, object? Store, bool HasChangeFeed);

/// <summary>Chooses a recovery strategy once for an eligible persistent index owner.
/// A keyed service takes precedence over a global service. Explicit settings override both.</summary>
public interface IIndexStartupPolicy
{
    IndexStartupStrategy Select(in IndexStartupContext context);
}
