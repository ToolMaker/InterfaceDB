namespace Idb.Libraries.Abstractions.Services.PubSub;

/// <summary>
/// An application-supplied observer. The subscriber owns its lifetime and chooses the
/// destination, such as a view dispatcher. Completion refers to handling this notification.
/// </summary>
public interface INotificationHandler<in TEvent>
{
    ValueTask HandleAsync(TEvent notification, CancellationToken cancellationToken);
}
