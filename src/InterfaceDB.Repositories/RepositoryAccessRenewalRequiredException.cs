// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Resilient;

/// <summary>A previously verified, account-bound approval expired. Access remains denied until
/// the authority grants a fresh approval; connection owners may retry renewal.</summary>
public sealed class RepositoryAccessRenewalRequiredException()
    : UnauthorizedAccessException("The repository approval expired. Reconnect to obtain a fresh approval.");
