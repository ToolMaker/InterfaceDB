// Copyright (c) 2025-2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System;

namespace InterfaceDB.Repositories.Notifications;

/// <summary>
/// Represents an active subscription to a pub/sub channel.
/// Disposing the subscription unsubscribes the handler.
/// </summary>
public interface IContractSubscription : IDisposable
{
    /// <summary>
    /// True once the subscription has been disposed and the handler detached.
    /// </summary>
    bool IsDisposed { get; }
}
