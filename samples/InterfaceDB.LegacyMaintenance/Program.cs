using System.Security.Cryptography;
using System.Text.Json;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Enums;
using Idb.Libraries.Abstractions.Options;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Libraries.Abstractions.Services.Migrations;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Encryption;
using Idb.Libraries.Implementation.Maintenance;
using Idb.Libraries.Implementation.Serialization;
using Idb.Storage.AtlasCore;
using Idb.Storage.SegmentCore;

// Compile this program with your own contract, allowed implementations and key provider.
// Never take CLR type names, assemblies or key material from a store or command line.
if (args is ["demo"])
{
    foreach (var adapter in new ILegacyStoreAdapter[]
             { new LegacyFileStoreAdapter(), new LegacySegmentCoreStoreAdapter(), new LegacyAtlasCoreStoreAdapter() })
        await DemonstrateAsync(adapter);
    return 0;
}

if (args is ["inventory", _, _, _] or ["convert", _, _, _, _, _])
{
    try
    {
        ILegacyStoreAdapter adapter = args[1] switch
        {
            "file" => new LegacyFileStoreAdapter(),
            "segment" => new LegacySegmentCoreStoreAdapter(),
            "atlas" => new LegacyAtlasCoreStoreAdapter(),
            _ => throw new ArgumentException("Unknown provider.")
        };
        // This template accepts plaintext MessagePack for the example contract only.
        // Replace null with your existing IKeyProvider for an encrypted application.
        var command = CreateTool(adapter, args[2], args[3], keys: null);
        if (args[0] == "inventory")
        {
            var inventory = await command.InventoryAsync();
            Console.WriteLine(JsonSerializer.Serialize(inventory, JsonSettings()));
            return inventory.CanConvert ? 0 : 2;
        }
        var result = await command.ConvertAsync(args[4], args[5]);
        Console.WriteLine(JsonSerializer.Serialize(new { result.Converted, result.Unchanged, result.Verified }));
        return 0;
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
        Console.Error.WriteLine($"Stopped ({error.GetType().Name}). Inspect the snapshot, configuration and any destination before retrying.");
        return 1;
    }
}
Console.Error.WriteLine("""
    demo
    inventory <file|segment|atlas> <offline-source-root> <private-work-directory>
    convert   <file|segment|atlas> <offline-source-root> <private-work-directory> <new-root> <approved-inventory-sha256>
    """);
return 1;

static JsonSerializerOptions JsonSettings() => new()
{
    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter<LegacyRecordStatus>() }
};

static LegacyStoreMigration<INote> CreateTool(ILegacyStoreAdapter adapter, string source, string work, IKeyProvider? keys)
    => new(new Notes(source, adapter.RepositoryType), adapter, new(typeof(Note)), work, keys);

static async Task DemonstrateAsync(ILegacyStoreAdapter adapter)
{
    // Synthetic records only. The ephemeral key exists exclusively for this demonstration.
    var parent = OperatingSystem.IsWindows() ? @"C:\Temp" : Path.GetTempPath();
    var root = Path.GetFullPath(Path.Combine(parent, "InterfaceDB-Legacy-" + Guid.NewGuid().ToString("N")));
    var work = Path.Combine(root, "work");
    var source = Path.Combine(root, "original");
    var target = Path.Combine(root, "converted");
    var settings = new Notes(source, adapter.RepositoryType);
    var keys = new DemoKeys();
    var encryptor = new AesGcmEncryptor(keys);
    var serializer = new BinaryObjectSerializer<INote>(runtimeTypeAllowlist: new(typeof(Note)));
    var original = encryptor.Encrypt(serializer.Serialize(new FileObjectEnvelope<INote>
    {
        VersionTag = settings.ActiveVersion, ObjectInstance = new Note { Text = "offline example" },
        EnvelopeCacheKey = "note-1", RevisionTimestampUtcMicroseconds = 7
    }));
    if (Directory.Exists(root)) throw new IOException("Demo path already exists.");
    Directory.CreateDirectory(work);
    try
    {
        var version = Directory.CreateDirectory(Path.Combine(source, adapter.ProviderDirectory ?? "", settings.ActiveVersion));
        await using (var writer = await adapter.CreateDestinationAsync(version.FullName, default))
            await writer.AddAsync("note-1", original, default);

        var tool = CreateTool(adapter, source, work, keys);
        var inventory = await tool.InventoryAsync();
        if (!inventory.CanConvert || inventory.Records.Single().EncryptionVersion != 1)
            throw new InvalidDataException("Incorrect demo inventory.");

        // The demo owns its synthetic input. Operators must review a real inventory
        // in a separate step and supply the previously approved digest to convert.
        var result = await tool.ConvertAsync(target, inventory.InventorySha256);
        var current = Path.Combine(target, adapter.ProviderDirectory ?? "", settings.ActiveVersion);
        await using var verified = await adapter.OpenSourceAsync(current, default);
        var encoded = await verified.ReadAsync("note-1", default);
        var context = StorageEncryptionContext.Create(settings, adapter.ContextProvider, "note-1");
        var row = serializer.Deserialize(encryptor.Decrypt(encoded, context));
        if (result.Verified != 1 || row.RevisionTimestampUtcMicroseconds != 7 || row.ObjectInstance?.Text != "offline example")
            throw new InvalidDataException("Incorrect demo result.");
        Console.WriteLine($"{adapter.RepositoryType} verified one converted record under strict encryption.");
    }
    finally
    {
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) ||
            new DirectoryInfo(root).LinkTarget is not null)
            throw new IOException("Demo directory identity changed.");
        Directory.Delete(root, recursive: true);
    }
}

public interface INote : IStoredContract<INote>
{
    string Text { get; set; }
}

public sealed class Note : INote
{
    public string Text { get; set; } = "";
    public IObjectEnvelope<INote>? Envelope => null;
}

internal sealed record Notes(string DataRoot, ContractRepositoryType RepositoryType) : IDbContractConfigDto<INote>
{
    public string EnvelopeDICacheKey => "notes";
    public string ContractName => "Notes";
    public string FileExtension => ".mpk";
    public string ActiveVersion => "1.0.0";
    public string? ImplementationsPath => null;
    public string? ContractPath => null;
    public string? MigrationsPath => null;
    public StoragePolicy StoragePolicy => StoragePolicy.Default;
}

internal sealed class DemoKeys : IKeyProvider
{
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    public ReadOnlyMemory<byte> GetCurrentKey() => _secret;
}
