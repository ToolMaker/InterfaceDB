// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Contracts;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Repositories.Resilient;
using InterfaceDB.Serialization;

namespace InterfaceDB.Networking.Tcp.Managed;

/// <summary>Maps a tombstone to its logical application key, even when the physical record ID differs.
/// Select the same key as IResilientEntityMapper and create a detached object containing only that key.</summary>
public sealed record TcpRecordIdentity<T>(string Version, Func<T, string> GetKey, Func<string, T> CreateDeleted)
    where T : class, IStoredContract<T>;

/// <summary>Record access for the remote side of a local and remote repository.
/// The sync protocol carries an operation ID and a deletion marker for reconciliation.</summary>
public static class SynchronizedRecordAccess
{
    public static TcpStoreRegistration WithSynchronizedRecordAccess<T>(this TcpStoreRegistration registration,
        IDbContractConfigDto<T> contract, IRevisionObjectSerializer<T> serializer,
        ITcpRecordProjection<T> projection, ITcpRecordWritePolicy<T> writes, TcpRecordIdentity<T> identity,
        IRepositoryKeyResolver? scopedKeys = null)
        where T : class, IStoredContract<T>
        => TcpRecordProtocol.BindHost(registration, contract, serializer, projection, writes, scopedKeys,
            new ReceiptCodec<T>(projection, identity));

    public static TcpRepositoryOptions<T> WithSynchronizedRecordAccess<T>(this TcpRepositoryOptions<T> options,
        ITcpRecordProjection<T> projection, TcpRecordIdentity<T> identity) where T : class, IStoredContract<T>
        => TcpRecordProtocol.BindClient(options, projection, new ReceiptCodec<T>(projection, identity));

    private sealed class ReceiptCodec<T> : ITcpRecordSync<T> where T : class, IStoredContract<T>
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly TcpRecordIdentity<T> _identity;
        public string SchemaId { get; }

        internal ReceiptCodec(ITcpRecordProjection<T> projection, TcpRecordIdentity<T> identity)
        {
            ArgumentNullException.ThrowIfNull(projection);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(identity.GetKey);
            ArgumentNullException.ThrowIfNull(identity.CreateDeleted);
            TransportValidation.ControlString(identity.Version, false);
            TransportValidation.ControlString(projection.SchemaId, false);
            _identity = identity;
            SchemaId = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { "sync-id-v1", projection.SchemaId, identity.Version })));
        }

        public byte[] EncodeId(T item)
        {
            var key = _identity.GetKey(item);
            if (string.IsNullOrWhiteSpace(key) || key.Length > 1024)
                throw new InvalidDataException("Invalid logical record ID.");
            return Utf8.GetBytes(key);
        }

        public T DecodeId(ReadOnlyMemory<byte> identity)
        {
            if (identity.Length is 0 or > 4096) throw new InvalidDataException("Invalid logical record ID.");
            var key = Utf8.GetString(identity.Span);
            if (string.IsNullOrWhiteSpace(key) || key.Length > 1024)
                throw new InvalidDataException("Invalid logical record ID.");
            var item = _identity.CreateDeleted(key);
            if (item is null || item.Envelope is not null || _identity.GetKey(item) != key)
                throw new InvalidDataException("The deleted record must retain its logical ID.");
            return item;
        }

        public RecordReceipt Read(byte[]? metadata)
        {
            var value = ResilientEnvelopeMetadataCodec.Decode(metadata);
            if (value.HasPendingMutation || value.CacheScope is not null || value.RemoteIdentity is not null)
                throw new InvalidDataException("Device-local state cannot be used as a remote receipt.");
            return new(value.LastAppliedMutationId, value.IsTombstone);
        }

        public byte[] Write(RecordReceipt receipt)
            => ResilientEnvelopeMetadataCodec.Encode(ResilientEnvelopeMetadata.Empty with
            {
                BasePeerRevision = 0, LastAppliedMutationId = receipt.OperationId, IsTombstone = receipt.Deleted
            });
    }
}
