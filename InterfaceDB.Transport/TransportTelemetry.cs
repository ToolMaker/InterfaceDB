// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Diagnostics;
using InterfaceDB.Networking.Tcp.Protocol;

namespace InterfaceDB.Networking.Tcp;

internal static class TransportTelemetry
{
    internal static async ValueTask<T> ObserveAsync<T>(IDatabaseTelemetry? telemetry, DatabaseComponent component,
        DatabaseOperation operation, Func<ValueTask<T>> action, bool log = false, long bytes = 0, Guid connectionId = default)
    {
        var scope = DatabaseTelemetryScope.Start(telemetry, component, operation, log).WithConnection(connectionId);
        try { var result = await action().ConfigureAwait(false); scope.Complete(bytes); return result; }
        catch (Exception exception) { Fail(scope, exception); throw; }
    }

    internal static DatabaseOperation Operation(EncodedStoreCommand command) => command switch
    {
        EncodedStoreCommand.Get or EncodedStoreCommand.GetMany => DatabaseOperation.Read,
        EncodedStoreCommand.Put => DatabaseOperation.Save,
        EncodedStoreCommand.Delete or EncodedStoreCommand.CommitTombstones => DatabaseOperation.Delete,
        EncodedStoreCommand.ApplyBatch or EncodedStoreCommand.CommitRecords => DatabaseOperation.SaveBatch,
        EncodedStoreCommand.Enumerate or EncodedStoreCommand.Changes or EncodedStoreCommand.Search => DatabaseOperation.Query,
        EncodedStoreCommand.Checkpoint => DatabaseOperation.Checkpoint,
        EncodedStoreCommand.ReserveRevisions => DatabaseOperation.Execute,
        _ => DatabaseOperation.Unknown
    };
    internal static DatabaseError Error(RemoteErrorCode code) => code switch
    {
        RemoteErrorCode.None => DatabaseError.None,
        RemoteErrorCode.Unauthorized or RemoteErrorCode.AccountChanged or RemoteErrorCode.AuthenticationRequired or RemoteErrorCode.AuthenticationExpired => DatabaseError.Denied,
        RemoteErrorCode.DeadlineExceeded => DatabaseError.Timeout,
        RemoteErrorCode.OutcomeUnknown => DatabaseError.OutcomeUnknown,
        RemoteErrorCode.RevisionConflict => DatabaseError.Conflict,
        RemoteErrorCode.InvalidRequest or RemoteErrorCode.ProtocolError => DatabaseError.InvalidInput,
        _ => DatabaseError.RemoteRejected
    };
    internal static void Fail(DatabaseTelemetryScope scope, Exception exception)
    {
        if (exception is RemoteStoreException remote)
            scope.FailWithReason(exception, Error(remote.Code), Reason(remote.Code), remote.Code == RemoteErrorCode.Busy);
        else if (exception is InterfaceDB.Security.Authentication.TokenAcquisitionException token)
            scope.FailWithReason(exception, token.Failure switch {
                InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Timeout => DatabaseError.Timeout,
                InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Network => DatabaseError.Unavailable,
                _ => DatabaseError.Denied }, TokenReason(token.Failure),
                token.Failure is InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Timeout or InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Network);
        else scope.FailWithReason(exception, DatabaseTelemetryScope.Classify(exception), exception switch {
            System.Security.Authentication.AuthenticationException => DatabaseFailureReason.Tls,
            EndOfStreamException => DatabaseFailureReason.ConnectionClosed,
            System.Net.Sockets.SocketException => DatabaseFailureReason.Socket,
            IOException { InnerException: System.Net.Sockets.SocketException } => DatabaseFailureReason.Socket,
            _ => DatabaseFailureReason.None });
    }
    internal static DatabaseFailureReason Reason(RemoteErrorCode code) => code switch {
        RemoteErrorCode.InvalidRequest => DatabaseFailureReason.InvalidRequest,
        RemoteErrorCode.IncompatibleManifest => DatabaseFailureReason.IncompatibleManifest,
        RemoteErrorCode.Unauthorized or RemoteErrorCode.AccountChanged => DatabaseFailureReason.Unauthorized,
        RemoteErrorCode.UnknownStore => DatabaseFailureReason.UnknownStore,
        RemoteErrorCode.Busy => DatabaseFailureReason.Busy,
        RemoteErrorCode.UnsupportedCapability => DatabaseFailureReason.UnsupportedCapability,
        RemoteErrorCode.LimitExceeded => DatabaseFailureReason.LimitExceeded,
        RemoteErrorCode.StorageFailure => DatabaseFailureReason.StorageFailure,
        RemoteErrorCode.OutcomeUnknown => DatabaseFailureReason.OutcomeUnknown,
        RemoteErrorCode.DeadlineExceeded => DatabaseFailureReason.DeadlineExceeded,
        RemoteErrorCode.ProtocolError => DatabaseFailureReason.ProtocolError,
        RemoteErrorCode.AuthenticationRequired => DatabaseFailureReason.AuthenticationRequired,
        RemoteErrorCode.AuthenticationExpired => DatabaseFailureReason.AuthenticationExpired,
        RemoteErrorCode.RevisionConflict => DatabaseFailureReason.RevisionConflict,
        _ => DatabaseFailureReason.None };
    private static DatabaseFailureReason TokenReason(InterfaceDB.Security.Authentication.TokenAcquisitionFailure failure) => failure switch {
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Timeout => DatabaseFailureReason.TokenTimeout,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Network => DatabaseFailureReason.TokenNetwork,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Tls => DatabaseFailureReason.TokenTls,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Credentials => DatabaseFailureReason.TokenCredentials,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Metadata => DatabaseFailureReason.TokenMetadata,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.Http => DatabaseFailureReason.TokenHttp,
        InterfaceDB.Security.Authentication.TokenAcquisitionFailure.TokenResponse => DatabaseFailureReason.TokenResponse,
        _ => DatabaseFailureReason.TokenUnavailable };
}
