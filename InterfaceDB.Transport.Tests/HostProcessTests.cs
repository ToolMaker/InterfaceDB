// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using InterfaceDB.Development.Samples.TcpRepository;
using InterfaceDB.Engine.Storage.SegmentCore;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Networking.Tcp;

[TestClass]
public sealed class HostProcessTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private string _temporaryDirectory = null!;

    [TestInitialize]
    public void Initialize()
    {
        _temporaryDirectory = Path.Combine(Path.GetTempPath(), "InterfaceDB.Transport.HostTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_temporaryDirectory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        // This exact, newly generated per-test directory is the only deletion target.
        if (Directory.Exists(_temporaryDirectory)) Directory.Delete(_temporaryDirectory, recursive: true);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredHostProcessAuthenticatesPersistsAndStopsGracefully(bool describeContract)
    {
        using var certificates = new TestCertificates();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(Path.Combine(_temporaryDirectory, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_temporaryDirectory, "secrets", "server.pfx"),
            CreateServerPfx(certificates.Root, password));
        var port = AvailablePort();
        var configuration = await WriteConfigurationAsync(port, certificates.Client.GetCertHashString(HashAlgorithmName.SHA256));
        var manifest = Manifest();
        var descriptor = new ContractDescriptor(manifest.ContractIdentity, manifest.ContractVersion, manifest.ContractSchemaHash,
            "text/x-protobuf", """syntax = "proto3"; message ProcessRecord { bytes data = 1; }""");
        if (describeContract)
        {
            var settings = JsonNode.Parse(await File.ReadAllTextAsync(configuration))!.AsObject();
            settings["contractDescription"] = JsonSerializer.SerializeToNode(descriptor);
            await File.WriteAllTextAsync(configuration, settings.ToJsonString());
        }
        var payload = new byte[] { 0xc1, 0xff, 0x80, 0, 17 };

        using (var process = StartHost(configuration, password))
        {
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                var firstLine = await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
                if (firstLine is null) Assert.Fail(await errors.WaitAsync(Deadline));
                StringAssert.Contains(firstLine, "host listening", "The configured host must start before the client connects.");
                var output = process.StandardOutput.ReadToEndAsync();
                var connection = new TcpStoreClientOptions
                {
                    Host = "127.0.0.1", TargetHost = "localhost", Port = port,
                    StoreAlias = "process-test", Manifest = Manifest(), ClientCertificate = certificates.Client,
                    ServerCertificateValidation = certificates.ValidateServer
                };
                if (describeContract)
                {
                    var published = await TcpEncodedEnvelopeStore.DescribeContractAsync(connection);
                    Assert.AreEqual(manifest, published.Manifest);
                    Assert.AreEqual(descriptor, published.Descriptor);
                }
                await using (var client = await TcpEncodedEnvelopeStore.ConnectAsync(connection))
                {
                    await client.PutAsync("persisted", payload);
                    CollectionAssert.AreEqual(payload, await client.GetAsync("persisted"));
                }

                await process.StandardInput.WriteLineAsync("stop");
                await process.StandardInput.FlushAsync();
                await process.WaitForExitAsync().WaitAsync(Deadline);
                Assert.AreEqual(0, process.ExitCode, "The host must exit cleanly after the console stop command.");
                Assert.AreEqual("", await errors, "Successful host lifecycle should not report connection errors.");
                Assert.IsFalse((await output).Contains(password, StringComparison.Ordinal), "The host must never print its PFX password.");
            }
            finally { await KillIfRunningAsync(process); }
        }

        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(Path.Combine(_temporaryDirectory, "database"));
        CollectionAssert.AreEqual(payload, await reopened.GetAsync("persisted"));
    }

    [TestMethod]
    public async Task ConfiguredHost_MutationWalRecoversAcknowledgedBatchAfterProcessLoss()
    {
        using var certificates = new TestCertificates();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(Path.Combine(_temporaryDirectory, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_temporaryDirectory, "secrets", "server.pfx"),
            CreateServerPfx(certificates.Root, password));
        var port = AvailablePort();
        var configuration = await WriteConfigurationAsync(port, certificates.Client.GetCertHashString(HashAlgorithmName.SHA256));
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(configuration))!.AsObject();
        settings["transactionProtocol"] = nameof(SegmentCoreTransactionProtocol.MutationWriteAheadLog);
        await File.WriteAllTextAsync(configuration, settings.ToJsonString());
        var connection = new TcpStoreClientOptions
        {
            Host = "127.0.0.1", TargetHost = "localhost", Port = port,
            StoreAlias = "process-test", Manifest = Manifest(), ClientCertificate = certificates.Client,
            ServerCertificateValidation = certificates.ValidateServer
        };
        string cursor;
        using (var process = StartHost(configuration, password))
        {
            try
            {
                var firstLine = await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
                if (firstLine is null) Assert.Fail(await process.StandardError.ReadToEndAsync().WaitAsync(Deadline));
                StringAssert.Contains(firstLine, "host listening");
                await using var client = await TcpEncodedEnvelopeStore.ConnectAsync(connection);
                await client.PutAsync("old", [3]);
                var changes = await client.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, PageSize = 10 });
                cursor = System.Text.Encoding.UTF8.GetString(changes.Payload!);
                var result = await client.ApplyBatchAsync([new("one", [1]), new("two", [2]), new("old", null)]);
                Assert.AreEqual(3, result.AffectedCount);
                await KillIfRunningAsync(process); // No stop command, disposal or checkpoint.
            }
            finally { await KillIfRunningAsync(process); }
        }
        var path = Path.Combine(_temporaryDirectory, "database");
        Assert.IsTrue(File.Exists(Path.Combine(path, "transactions", "mutation-wal.idbwal")));
        if (OperatingSystem.IsWindows()) await WaitForHostWriterHandlesAsync(path);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
        {
            await using var incompatible = await SegmentCoreEncodedEnvelopeStore.OpenAsync(path);
        });
        await using var reopened = await SegmentCoreEncodedEnvelopeStore.OpenAsync(path,
            transactionProtocol: SegmentCoreTransactionProtocol.MutationWriteAheadLog);
        CollectionAssert.AreEqual(new byte[] { 1 }, await reopened.GetAsync("one"));
        CollectionAssert.AreEqual(new byte[] { 2 }, await reopened.GetAsync("two"));
        Assert.IsNull(await reopened.GetAsync("old"));
        var delta = await reopened.ExecuteAsync(new() { Command = EncodedStoreCommand.Changes, AfterKey = cursor, PageSize = 10 });
        Assert.IsFalse(delta.Found);
        CollectionAssert.AreEqual(new[] { "one", "two", "old" }, delta.Records!.Select(r => r.Key).ToArray());
    }

    [TestMethod]
    public async Task InvalidClientPinConfigurationFailsBeforeOpeningStoreOrListener()
    {
        var port = AvailablePort();
        var configuration = await WriteConfigurationAsync(port, "invalid-pin");
        using var process = StartHost(configuration, "test-only-password-not-a-secret");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains(await errors, "SHA-256 fingerprint");
            Assert.IsFalse((await output).Contains("listening", StringComparison.Ordinal));
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "database")));
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start(); // The rejected configuration must not retain the listening port.
        }
        finally { await KillIfRunningAsync(process); }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("MutualTls")]
    public async Task JwtSettingsCannotBeSilentlyIgnoredByCertificateOnlyMode(string? mode)
    {
        var port = AvailablePort();
        var path = await WriteConfigurationAsync(port, new string('0', 64));
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        if (mode is not null) configuration["authenticationMode"] = mode;
        configuration["jwtValidation"] = JsonNode.Parse("""
            {"authorities":[{"id":"primary","issuer":"https://identity.example.test/realm",
              "audiences":["storage"],"jwksAddress":"https://identity.example.test/realm/keys"}]}
            """);
        await File.WriteAllTextAsync(path, configuration.ToJsonString());
        using var process = StartHost(path, "test-only-password-not-a-secret");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains(await errors, "JWT validation settings require");
            Assert.IsFalse((await output).Contains("listening", StringComparison.Ordinal));
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "database")));
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
        }
        finally { await KillIfRunningAsync(process); }
    }

    [TestMethod]
    public async Task IdentityProviderCaCannotBeSilentlyIgnoredByCertificateOnlyMode()
    {
        var port = AvailablePort();
        var path = await WriteConfigurationAsync(port, new string('0', 64));
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        configuration["identityProviderCaCertificatePath"] = "missing-ca.pem";
        await File.WriteAllTextAsync(path, configuration.ToJsonString());
        using var process = StartHost(path, "test-only-password-not-a-secret");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains(await errors, "JWT validation settings require");
            Assert.IsFalse((await output).Contains("listening", StringComparison.Ordinal));
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "database")));
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
        }
        finally { await KillIfRunningAsync(process); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RecordAccess_HostRefusesMissingFlagOrWrongProfilePolicyBeforeOpeningStorage(bool enabled)
    {
        var path = await WriteNativeConfiguration(AvailablePort());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        config["manifest"] = JsonSerializer.SerializeToNode(ExampleProfileConfig.RecordManifest);
        if (enabled)
        {
            config["profileRecordAccess"] = true;
            config["dataAccessPolicy"] = "none";
        }
        await File.WriteAllTextAsync(path, config.ToJsonString());
        using var process = StartHost(path, "test-only-password-not-a-secret");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains(await errors, enabled ? "subject isolation" : "requires profileRecordAccess");
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "database")));
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "credentials")));
        }
        finally { await KillIfRunningAsync(process); }
    }

    private static JsonObject LocalIndexConfiguration() => new()
    {
        ["directory"] = "./local-index",
        ["datasetVersion"] = "profile-test-v1",
        ["encryptionKeyEnvironmentVariable"] = "IDB_TEST_INDEX_KEY",
        ["writeBehindInterval"] = "00:01:00",
        ["maximumCachedPartitions"] = 2,
        ["maximumStoredPartitions"] = 8
    };

    [TestMethod]
    [DataRow("search", "requires profileServerSearch")]
    [DataRow("credentials", "separate from data")]
    [DataRow("nested", "separate from data")]
    [DataRow("same-variable", "dedicated environment variable")]
    [DataRow("same-key", "dedicated local index encryption key")]
    [DataRow("missing-key", "256-bit local index encryption key")]
    [DataRow("zero-interval", "write interval")]
    public async Task RecordAccess_LocalIndexRejectsUnsafeSettingsBeforeOpeningStores(string fault, string message)
    {
        var path = await WriteNativeConfiguration(AvailablePort());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        config["profileRecordAccess"] = true;
        config["profileServerSearch"] = fault != "search";
        config["manifest"] = JsonSerializer.SerializeToNode(ExampleProfileConfig.RecordManifest);
        var index = LocalIndexConfiguration();
        if (fault == "credentials") index["directory"] = "./credentials/";
        if (fault == "nested") index["directory"] = "./other/../database/index";
        if (fault == "same-variable") index["encryptionKeyEnvironmentVariable"] = "IDB_TEST_NATIVE_KEY";
        if (fault == "zero-interval") index["writeBehindInterval"] = "00:00:00";
        config["localIndex"] = index;
        await File.WriteAllTextAsync(path, config.ToJsonString());
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var process = StartHost(path, "unused-test-secret", new()
        {
            ["IDB_TEST_NATIVE_KEY"] = secret,
            ["IDB_TEST_INDEX_KEY"] = fault == "missing-key" ? "" : secret
        });
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains(await errors, message);
            Assert.IsFalse((await errors).Contains(secret, StringComparison.Ordinal));
            Assert.IsEmpty(Directory.EnumerateDirectories(_temporaryDirectory));
        }
        finally { await KillIfRunningAsync(process); }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RecordAccess_HostProcessUsesServerImplementationAndReopensOnlyApprovedValues(
        bool localIndex, bool interruptAfterEdit)
    {
        using var certificates = new TestCertificates();
        var pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var password = "record-host-process-password-123";
        Directory.CreateDirectory(Path.Combine(_temporaryDirectory, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_temporaryDirectory, "secrets", "server.pfx"), CreateServerPfx(certificates.Root, pfxPassword));
        var port = AvailablePort();
        var path = await WriteNativeConfiguration(port);
        var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        config["profileRecordAccess"] = true;
        config["profileServerSearch"] = true;
        if (localIndex) config["localIndex"] = LocalIndexConfiguration();
        config["manifest"] = JsonSerializer.SerializeToNode(ExampleProfileConfig.RecordManifest);
        await File.WriteAllTextAsync(path, config.ToJsonString());
        var environment = new Dictionary<string, string> { ["IDB_TEST_NATIVE_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["IDB_TEST_NATIVE_PASSWORD"] = password };
        if (localIndex) environment["IDB_TEST_INDEX_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var root = Path.Combine(_temporaryDirectory, "local-index");
        long logBytes = 0;
        var finalRun = interruptAfterEdit ? 2 : 1;
        for (int run = 0; run <= finalRun; run++)
        {
            using var process = StartHost(path, pfxPassword, environment);
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                var first = await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
                if (first is null) Assert.Fail(await errors);
                StringAssert.Contains(first, "host listening");
                var options = new TcpRepositoryOptions<IExampleProfile>
                {
                    Contract = new ExampleProfileConfig(), RuntimeTypes = new(typeof(ExampleProfile)),
                    Connection = new()
                    {
                        Host = "127.0.0.1", Port = port, TargetHost = "localhost", StoreAlias = "process-test",
                        Manifest = ExampleProfileConfig.RecordManifest, AuthenticationMode = TcpStoreAuthenticationMode.Provider,
                        ServerCertificateValidation = certificates.ValidateServer,
                        CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ => ValueTask.FromResult(password))
                    }
                }.WithRecordAccess(ExampleProfileConfig.Fields);
                await using var client = new TcpRepository<IExampleProfile>(options);
                if (run == 0)
                {
                    var created = await client.SaveAsync(new ExampleProfile { DisplayName = " Alice ", Counter = 123 });
                    Assert.AreEqual(1, created.Counter);
                    Assert.AreEqual("Alice", created.DisplayName);
                    created.Counter = 9999;
                    created.DisplayName = "Renamed";
                    Assert.AreEqual(2, (await client.SaveAsync(created)).Counter);
                }
                if (run == 2)
                {
                    // Search first, before any other operation can refresh a client-side view.
                    Assert.IsNull(await client.SearchFirstAsync(p => p.DisplayName == "Renamed"));
                    var updated = await client.SearchFirstAsync(p => p.DisplayName == "Committed");
                    Assert.AreEqual(3, updated!.Counter);
                    Assert.IsTrue(await client.DeleteAsync(updated));
                }
                else
                {
                    var profile = await client.QuerySingleAsync(_ => true);
                    Assert.AreEqual("Renamed", profile.DisplayName);
                    Assert.AreEqual(2, profile.Counter);
                    var byName = await client.SearchFirstAsync(p => p.DisplayName == "Renamed");
                    Assert.AreEqual(2, byName!.Counter);
                    Assert.IsNull(await client.SearchFirstAsync(p => p.DisplayName == "Alice"));
                    if (run == 1 && interruptAfterEdit)
                    {
                        byName.DisplayName = "Committed";
                        Assert.AreEqual(3, (await client.SaveAsync(byName)).Counter);
                        await KillIfRunningAsync(process);
                        continue;
                    }
                    if (run == 1) Assert.IsTrue(await client.DeleteAsync(profile));
                }
                await process.StandardInput.WriteLineAsync("stop");
                await process.StandardInput.FlushAsync();
                await process.WaitForExitAsync().WaitAsync(Deadline);
                Assert.AreEqual(0, process.ExitCode, await errors);
                Assert.AreEqual(localIndex, Directory.Exists(root));
                if (localIndex)
                {
                    Assert.IsFalse((await errors).Contains("Local index checkpoint", StringComparison.Ordinal));
                    var currentBytes = Directory.EnumerateFiles(root, "*.idbseg", SearchOption.AllDirectories)
                        .Sum(file => new FileInfo(file).Length);
                    Assert.IsTrue(currentBytes > 0);
                    if (run == 0) logBytes = currentBytes;
                    else if (run == 1) Assert.AreEqual(logBytes, currentBytes, "Reopening the same search should reuse the checkpoint.");
                    else Assert.IsTrue(currentBytes > logBytes, "Recovery must advance the stale checkpoint.");
                }
            }
            finally { await KillIfRunningAsync(process); }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativePasswordConfigurationBootstrapsPersistsAndDoesNotResetAccountsOnRestart(bool concurrentUpdates)
    {
        using var certificates = new TestCertificates();
        var pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var password = "native-host-process-password-123";
        Directory.CreateDirectory(Path.Combine(_temporaryDirectory, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_temporaryDirectory, "secrets", "server.pfx"), CreateServerPfx(certificates.Root, pfxPassword));
        var port = AvailablePort(); var path = await WriteNativeConfiguration(port);
        if (concurrentUpdates)
        {
            var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            config["localAccounts"]!["accounts"]!["accountMode"] = "SingleAccount";
            config["dataAccessPolicy"] = "none";
            config["allowConnectionLogin"] = true;
            config["maximumConcurrentUpdates"] = 8;
            await File.WriteAllTextAsync(path, config.ToJsonString());
        }
        var environment = new Dictionary<string, string> { ["IDB_TEST_NATIVE_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["IDB_TEST_NATIVE_PASSWORD"] = password };
        for (var run = 0; run < 2; run++)
        {
            using var process = StartHost(path, pfxPassword, environment);
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                var first = await process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
                if (first is null) Assert.Fail(await errors);
                StringAssert.Contains(first, "host listening");
                var output = process.StandardOutput.ReadToEndAsync();
                var options = new TcpStoreClientOptions { Host = "127.0.0.1", Port = port, TargetHost = "localhost", StoreAlias = "process-test", Manifest = Manifest(),
                    AuthenticationMode = TcpStoreAuthenticationMode.Provider, ServerCertificateValidation = certificates.ValidateServer,
                    CredentialsProvider = new UsernamePasswordCredentialsProvider("admin", _ => ValueTask.FromResult(password)) };
                await using (var session = await TcpEncodedEnvelopeStore.ConnectAsync(options))
                {
                    if (run == 0) await session.PutAsync("persisted", [8, 2]);
                    CollectionAssert.AreEqual(new byte[] { 8, 2 }, await session.GetAsync("persisted"));
                }
                await process.StandardInput.WriteLineAsync("stop"); await process.StandardInput.FlushAsync();
                await process.WaitForExitAsync().WaitAsync(Deadline);
                Assert.AreEqual(0, process.ExitCode, await errors);
                Assert.IsFalse((await output).Contains(password, StringComparison.Ordinal));
                Assert.IsFalse((await errors).Contains(password, StringComparison.Ordinal));
                // A changed bootstrap environment must never overwrite an already created account.
                environment["IDB_TEST_NATIVE_PASSWORD"] = "different-unused-bootstrap-password";
            }
            finally { await KillIfRunningAsync(process); }
        }
    }

    [TestMethod]
    [DataRow("encryption")]
    [DataRow("key")]
    [DataRow("policy")]
    [DataRow("storage")]
    public async Task NativePasswordConfigurationRejectsMissingProtectionBeforeListening(string defect)
    {
        using var certificates = new TestCertificates();
        var pfxPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Directory.CreateDirectory(Path.Combine(_temporaryDirectory, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_temporaryDirectory, "secrets", "server.pfx"), CreateServerPfx(certificates.Root, pfxPassword));
        var port = AvailablePort(); var path = await WriteNativeConfiguration(port);
        var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        if (defect == "encryption") config["localAccounts"]!["encryptionMethod"] = "None";
        if (defect == "policy") config["dataAccessPolicy"] = "none";
        if (defect == "storage") config["localAccounts"]!["storageDirectory"] = "database";
        await File.WriteAllTextAsync(path, config.ToJsonString());
        var environment = new Dictionary<string, string> { ["IDB_TEST_NATIVE_KEY"] = defect == "key" ? "" : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["IDB_TEST_NATIVE_PASSWORD"] = "process-test-native-password" };
        using var process = StartHost(path, pfxPassword, environment);
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(1, process.ExitCode);
            Assert.IsFalse((await output).Contains("listening", StringComparison.Ordinal));
            Assert.IsFalse(Directory.Exists(Path.Combine(_temporaryDirectory, "database")));
            using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
            Assert.IsFalse((await errors).Contains(environment["IDB_TEST_NATIVE_PASSWORD"], StringComparison.Ordinal));
        }
        finally { await KillIfRunningAsync(process); }
    }

    private async Task<string> WriteNativeConfiguration(int port)
    {
        var path = await WriteConfigurationAsync(port, new string('0', 64));
        var config = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        config["authenticationMode"] = "Provider"; config["trustedClientCertificateSha256"] = new JsonArray(); config["dataAccessPolicy"] = "subject";
        config["localAccounts"] = JsonNode.Parse("""
            {"accounts":{"authority":"idb-local:process-test","accountMode":"MultipleAccounts","creationMode":"Administrators"},
             "storageProvider":"SegmentCore","storageDirectory":"credentials","encryptionMethod":"AesGcm",
             "encryptionKeyEnvironmentVariable":"IDB_TEST_NATIVE_KEY","passwordHashingMethod":"Pbkdf2Sha256",
             "bootstrapUsername":"admin","bootstrapPasswordEnvironmentVariable":"IDB_TEST_NATIVE_PASSWORD"}
            """);
        await File.WriteAllTextAsync(path, config.ToJsonString()); return path;
    }

    private async Task<string> WriteConfigurationAsync(int port, string pin)
    {
        var path = Path.Combine(_temporaryDirectory, "hostsettings.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            bindAddress = "127.0.0.1", port, storeAlias = "process-test", dataDirectory = "database",
            serverCertificatePath = "secrets/server.pfx",
            serverCertificatePasswordEnvironmentVariable = "IDB_PROCESS_TEST_PFX_PASSWORD",
            trustedClientCertificateSha256 = new[] { pin }, manifest = Manifest()
        }));
        return path;
    }

    private static Process StartHost(string configuration, string password, Dictionary<string, string>? environment = null)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InterfaceDB.sln")))
            directory = directory.Parent;
        Assert.IsNotNull(directory);
        var buildConfiguration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var assembly = Path.Combine(directory.FullName, "samples", "InterfaceDB.TcpStore.Host", "bin",
            buildConfiguration, "net10.0", "InterfaceDB.TcpStore.Host.dll");
        Assert.IsTrue(File.Exists(assembly), "The sample host must be built with the test project.");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // Relative data/certificate paths must resolve against config, not this unrelated directory.
            WorkingDirectory = directory.FullName
        };
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(configuration);
        start.ArgumentList.Add("--console");
        start.Environment["IDB_PROCESS_TEST_PFX_PASSWORD"] = password;
        if (environment is not null) foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start the host process.");
    }

    private static int AvailablePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static byte[] CreateServerPfx(X509Certificate2 root, string password)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var signed = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddHours(1),
            RandomNumberGenerator.GetBytes(16));
        using var certificate = signed.CopyWithPrivateKey(key);
        return certificate.Export(X509ContentType.Pfx, password);
    }

    // An abruptly terminated process can leave a transient Windows sharing
    // violation on a stripe. Confirm the old handles have drained before
    // starting recovery. Do not modify locks, retry recovery or retry writes.
    private static async Task WaitForHostWriterHandlesAsync(string path)
    {
        var started = Stopwatch.StartNew();
        await WaitForHandleAsync(Path.Combine(path, "segment-core.writer.lock"));
        foreach (var stripe in Directory.EnumerateDirectories(Path.Combine(path, "stripes")))
            await WaitForHandleAsync(Path.Combine(stripe, "writer.lock"));

        async Task WaitForHandleAsync(string file)
        {
            for (var delay = 10; ; delay *= 2)
            {
                try
                {
                    using var probe = File.OpenHandle(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException error) when (error.HResult == unchecked((int)0x80070020)
                    && delay <= 160 && started.Elapsed < TimeSpan.FromSeconds(1))
                {
                    await Task.Delay(delay);
                }
            }
        }
    }

    private static async Task KillIfRunningAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(Deadline);
        }
    }

    private static CompatibilityManifest Manifest() => new()
    {
        ApiVersion = "test-api-1", StorageEngine = "SegmentCore", StorageFormat = "test-store-1",
        EnvelopeFormat = "test-envelope-1", ContractIdentity = "HostProcessTests", ContractVersion = "1",
        ContractSchemaHash = "test-schema", ImplementationManifestHash = "test-implementations", IndexDefinitionHash = "test-index"
    };
}
