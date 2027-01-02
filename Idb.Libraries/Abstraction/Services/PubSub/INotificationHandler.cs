// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Notifications;

/// <summary>
/// An application-supplied observer. The subscriber owns its lifetime and chooses the
/// destination, such as a view dispatcher. Completion refers to handling this notification.
/// </summary>
public interface INotificationHandler<in TEvent>
{
    ValueTask HandleAsync(TEvent notification, CancellationToken cancellationToken);
}
