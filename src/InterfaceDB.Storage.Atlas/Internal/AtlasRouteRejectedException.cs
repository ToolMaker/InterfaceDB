namespace InterfaceDB.Engine.Storage.Atlas.Internal;

internal sealed class AtlasRouteRejectedException(string message) : InvalidOperationException(message);
