// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Atlas;
using InterfaceDB.Engine.Storage.Files;
using InterfaceDB.Engine.Storage.Files.Contracts;
using InterfaceDB.Engine.Storage.Orion;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Engine.Storage.Titan;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Adapters.Embedded;
using Microsoft.Win32.SafeHandles;
using Log = InterfaceDB.Engine.Storage.SegmentCore.ObjectLog;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed partial class CommitBarrierTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(CommitBarrierTests), Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void WindowsRejectsBarrierOnReadOnlyHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, "readonly");
        File.WriteAllBytes(path, [7]);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var error = Assert.ThrowsExactly<IOException>(() => DurableFileSystem.Instance.FlushFile(file));
        Assert.IsInstanceOfType<System.ComponentModel.Win32Exception>(error.InnerException);
        Assert.ThrowsExactly<IOException>(() => DurableFileSystem.Instance.FlushData(file));
    }

    [TestMethod]
    public void DefaultStoresAndBothTcpProtocolsUseExplicitFlush()
    {
        Assert.AreEqual(AtlasCoreDurabilityStrategy.ExplicitFlush, new AtlasCoreOptions().DurabilityStrategy);
        Assert.AreEqual(Log.ObjectLogDurabilityStrategy.ExplicitFlush, new SegmentCoreOptions().LogOptions.DurabilityStrategy);
        foreach (var protocol in Enum.GetValues<SegmentCoreTransactionProtocol>())
        {
            var options = SegmentCoreEncodedEnvelopeStore.CreateOptions(protocol, null);
            Assert.AreEqual(protocol, options.TransactionProtocol);
            Assert.AreEqual(Log.ObjectLogDurabilityStrategy.ExplicitFlush, options.LogOptions.DurabilityStrategy);
        }
    }

    [TestMethod]
    [DataRow(StorageHardwareProfile.Portable)]
    [DataRow(StorageHardwareProfile.HighThroughput)]
    [DataRow(StorageHardwareProfile.LowMemory)]
    [DataRow(StorageHardwareProfile.WindowsNvme)]
    public void OnlyExplicitNvmeProfileOptsIntoWriteThrough(StorageHardwareProfile profile)
    {
        var through = profile == StorageHardwareProfile.WindowsNvme;
        Assert.AreEqual(through ? AtlasCoreDurabilityStrategy.WriteThrough : AtlasCoreDurabilityStrategy.ExplicitFlush,
            AtlasCoreRepositoryOptions.ForHardwareProfile(profile).StoreOptions.DurabilityStrategy);
        Assert.AreEqual(through ? Log.ObjectLogDurabilityStrategy.WriteThrough : Log.ObjectLogDurabilityStrategy.ExplicitFlush,
            SegmentCoreRepositoryOptions.ForHardwareProfile(profile).StoreOptions.LogOptions.DurabilityStrategy);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BothBlockProvidersFlushHeaderBeforePublishingAndFlushEveryCommit(bool orion)
    {
        var files = new TraceFiles();
        if (orion)
        {
            await using var store = await new OrderedTreeStoreFactory(files).OpenAsync(_root, new());
            files.CheckPublication();
            await store.SaveOwnedAsync("key", [1]);
            files.CheckFlush();
        }
        else
        {
            await using var store = await new BlockStoreFactory(files).OpenAsync(_root, new());
            files.CheckPublication();
            await store.SaveOwnedAsync("key", [1]);
            files.CheckFlush();
        }
    }

    [TestMethod]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, false)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, false)]
    [DataRow(AtlasCoreTransactionProtocol.ParticipantCommitJournal, true)]
    [DataRow(AtlasCoreTransactionProtocol.MutationWriteAheadLog, true)]
    public async Task AtlasManifestAndCommitUseSelectedBarriers(AtlasCoreTransactionProtocol protocol, bool through)
    {
        var files = new TraceFiles();
        var options = new AtlasCoreOptions { TransactionProtocol = protocol, DurableFileSystem = files };
        if (through) options = options with { DurabilityStrategy = AtlasCoreDurabilityStrategy.WriteThrough };
        await using var store = await AtlasCoreStore.OpenAsync(_root, options);
        files.CheckPublication("storage-format.idbatlas");
        await store.SaveAsync("first", new byte[] { 1 });
        files.Events.Clear();
        await store.SaveAsync("first", new byte[] { 2 });
        files.CheckFlush(!through);
        await using var batch = await store.BeginTransactionAsync();
        await batch.SaveAsync("first", new byte[] { 3 });
        await batch.CommitAsync();
        files.CheckFlush(!through);
    }

    [TestMethod]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, false)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, false)]
    [DataRow(SegmentCoreTransactionProtocol.ParticipantCommit, true)]
    [DataRow(SegmentCoreTransactionProtocol.MutationWriteAheadLog, true)]
    public async Task SegmentManifestAndCommitUseSelectedBarriers(SegmentCoreTransactionProtocol protocol, bool through)
    {
        var files = new TraceFiles();
        var options = SegmentCoreEncodedEnvelopeStore.CreateOptions(protocol, null) with { DurableFileSystem = files };
        if (through) options = options with
        {
            LogOptions = options.LogOptions with { DurabilityStrategy = Log.ObjectLogDurabilityStrategy.WriteThrough }
        };
        await using var store = await SegmentCoreStore.OpenAsync(_root, options);
        files.CheckPublication("storage-format.manifest");
        await store.SaveAsync("first", new byte[] { 1 });
        files.Events.Clear();
        await store.SaveAsync("first", new byte[] { 2 });
        files.CheckFlush(!through);
        await using var batch = await store.BeginTransactionAsync();
        await batch.SaveAsync("first", new byte[] { 3 });
        await batch.CommitAsync();
        files.CheckFlush(!through);
    }

    [TestMethod]
    [DataRow("titan", StoreFileSystem.F2fs)]
    [DataRow("orion", StoreFileSystem.F2fs)]
    [DataRow("atlas", StoreFileSystem.F2fs)]
    [DataRow("segment", StoreFileSystem.F2fs)]
    [DataRow("titan", StoreFileSystem.Unknown)]
    [DataRow("orion", StoreFileSystem.Unknown)]
    [DataRow("atlas", StoreFileSystem.Unknown)]
    [DataRow("segment", StoreFileSystem.Unknown)]
    public async Task AutomaticCannotBypassQualificationEvenWhenTheFileSystemClaimsSupport(
        string engine, StoreFileSystem reported)
    {
        // Keep the injected provider independent of the machine running the test.
        var files = new TraceFiles { ReportedVolume = reported };
        await using IAsyncDisposable store = engine switch
        {
            "titan" => await new BlockStoreFactory(files).OpenAsync(_root, new() { CommitMethod = CommitMethod.Automatic }),
            "orion" => await new OrderedTreeStoreFactory(files).OpenAsync(_root, new() { CommitMethod = CommitMethod.Automatic }),
            "atlas" => await AtlasCoreStore.OpenAsync(_root, new() { CommitMethod = CommitMethod.Automatic, DurableFileSystem = files }),
            _ => await SegmentCoreEncodedEnvelopeStore.OpenWithCommitMethodAsync(_root, CommitMethod.Automatic, files: files)
        };
        var info = ((IStorageCommitDiagnostics)store).CommitInfo;
        Assert.IsNotNull(info);
        Assert.AreEqual(CommitMethod.Automatic, info.Requested);
        Assert.AreEqual(CommitBarrier.FullFlush, info.Barrier);
        Assert.IsGreaterThan(0, files.Inspections);
        Assert.AreEqual(reported, info.FileSystem);
        Assert.AreEqual(reported == StoreFileSystem.Unknown
            ? CommitSelectionReason.UnsupportedVolume : CommitSelectionReason.NotQualified, info.Reason);
        if (!OperatingSystem.IsWindows()) Assert.Contains("directory", files.Events);
        if (store is IEncodedEnvelopeStore tcp)
            await tcp.ExecuteAsync(new() { Command = EncodedStoreCommand.Put, Key = "key", Payload = [2] });
        else if (store is AtlasCoreStore atlas) await atlas.SaveAsync("key", new byte[] { 2 });
        else await ((Engine.Storage.Records.IRecordWriter)store).SaveOwnedAsync("key", [2]);
        files.CheckFlush();
        Assert.AreEqual(0, files.FastFlushes);
    }

    [TestMethod]
    public async Task OpenPublishesOnlyNumericSelectionCodesMatchingTheSession()
    {
        using var listener = new Selections();
        await using var store = await SegmentCoreEncodedEnvelopeStore.OpenWithCommitMethodAsync(
            _root, CommitMethod.Automatic);
        var commit = store.CommitInfo;
        Assert.IsNotNull(commit);
        var layout = store.JournalSelection;
        Assert.AreEqual(CommitBarrier.FullFlush, commit.Barrier);
        Assert.AreEqual(ChangeJournalReason.EmptyStore, layout.Reason);
        Assert.IsTrue(listener.Events.Any(e => e.Name == Selections.Storage && e.Id == 1 &&
            e.Values is [int, int, int, int, int] && e.Values.Cast<int>().SequenceEqual(
                [(int)StorageLog.SegmentCommit, (int)commit.Requested, (int)commit.Barrier,
                    (int)commit.FileSystem, (int)commit.Reason])));
        Assert.IsTrue(listener.Events.Any(e => e.Name == Selections.Transport && e.Id == 20 &&
            e.Values is [long, long, long] && e.Values.Cast<long>().SequenceEqual(
                [(long)layout.Requested, (long)layout.Effective, (long)layout.Reason])));
        Assert.IsFalse(listener.Events.Any(e => e.Id == 0), "EventSource rejected the manifest.");
    }

    private sealed class Selections : EventListener
    {
        internal const string Storage = "InterfaceDB-Storage-Selection";
        internal const string Transport = "InterfaceDB-Transport-Phases";
        internal readonly ConcurrentQueue<(string Name, int Id, object?[] Values)> Events = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is Storage or Transport) EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs item)
        {
            if (item.EventSource.Name is Storage or Transport)
                Events.Enqueue((item.EventSource.Name, item.EventId, item.Payload?.ToArray() ?? []));
        }
    }

    [TestMethod]
    public void LegacyInterfaceDefaultsRetainTheFullFlush()
    {
        IDurableFileSystem shared = new Legacy();
        Assert.AreEqual(CommitCapabilities.None, shared.GetCommitCapabilities(_root));
        using var handle = new SafeFileHandle();
        shared.FlushData(handle);
        Assert.AreEqual(1, ((Legacy)shared).Calls);
    }

    // Emulates an existing explicit implementation with no new members.
    private sealed class Legacy : Log.IDurableFileSystem
    {
        public int Calls;
        string Log.IDurableFileSystem.DirectoryFlushStrategy => "test";
        void Log.IDurableFileSystem.FlushFile(SafeFileHandle handle) => Calls++;
        void Log.IDurableFileSystem.FlushDirectory(string path) => throw new NotSupportedException();
        void Log.IDurableFileSystem.PublishFile(string from, string to) => throw new NotSupportedException();
        void Log.IDurableFileSystem.ReplaceFile(string from, string to) => throw new NotSupportedException();
    }

    private sealed class TraceFiles : Log.IDurableFileSystem, IJournalPreparation
    {
        internal StoreFileSystem ReportedVolume = StoreFileSystem.Unknown;
        internal int Inspections;
        public StoreFileSystem InspectVolume(string directory)
        {
            Interlocked.Increment(ref Inspections);
            return ReportedVolume;
        }

        internal int ExtentBytes;
        internal bool FailNextFlush;
        internal Action<SafeFileHandle>? BeforeFlush;
        int IJournalPreparation.NewJournalExtentBytes(StorageLog log) => ExtentBytes;
        internal readonly ConcurrentQueue<string> Events = new();
        public CommitCapabilities GetCommitCapabilities(string path) => CommitCapabilities.PreparedExtents;
        public int FastFlushes;
        public void FlushData(SafeFileHandle handle) => FastFlushes++;
        public string DirectoryFlushStrategy => DurableFileSystem.Instance.DirectoryFlushStrategy;
        public void FlushFile(SafeFileHandle handle)
        {
            BeforeFlush?.Invoke(handle);
            if (FailNextFlush)
            {
                FailNextFlush = false;
                throw new IOException("Injected flush failure.");
            }
            DurableFileSystem.Instance.FlushFile(handle);
            Events.Enqueue("flush");
        }
        public void FlushDirectory(string path)
        {
            DurableFileSystem.Instance.FlushDirectory(path);
            Events.Enqueue("directory");
        }
        public void PublishFile(string source, string destination)
        {
            DurableFileSystem.Instance.PublishFile(source, destination);
            Events.Enqueue("publish:" + Path.GetFileName(destination));
        }
        public void ReplaceFile(string source, string destination)
        {
            DurableFileSystem.Instance.ReplaceFile(source, destination);
            Events.Enqueue("replace:" + Path.GetFileName(destination));
        }
        public void CheckPublication(string? manifest = null)
        {
            var events = Events.ToArray();
            int index = Array.FindIndex(events, e => manifest is null
                ? e.StartsWith("publish:", StringComparison.Ordinal) : e == "publish:" + manifest);
            Assert.IsTrue(index > 0 && events[index - 1] == "flush", string.Join(", ", events));
            Events.Clear();
        }
        public void CheckFlush(bool expected = true)
        {
            Assert.AreEqual(expected, Events.Contains("flush"), string.Join(", ", Events));
            Events.Clear();
        }
    }
}
