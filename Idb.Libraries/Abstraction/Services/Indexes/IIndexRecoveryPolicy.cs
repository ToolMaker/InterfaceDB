// Copyright (c) 2027 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Indexes;

/// <summary>The operation that found a discrepancy. No record or caller data is supplied.</summary>
public enum IndexRecoveryKind { Scalar, Ranked, Relationship, Placement, Remote }

/// <summary>Decides whether a verified recovery may run. The engine retains all safety and retry limits.</summary>
public interface IIndexRecoveryPolicy
{
    bool ShouldRecover(IndexRecoveryKind kind, int attempt);
}
