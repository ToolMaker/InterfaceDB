// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Networking.Tcp.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Samples.TcpRepository;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("Usage: <config.json> create|read|exact|prefix|suffix|rename|update|delete [value] [ready-file release-file]"); return 1; }
        try
        {
            var config = JsonSerializer.Deserialize<ExampleClientConfiguration>(File.ReadAllText(args[0]),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new ArgumentException("Configuration is missing.");
            var token = Environment.GetEnvironmentVariable(config.AccessTokenEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A signed-in user's access token must be supplied through the configured environment variable.");
            using var root = config.ServerCaCertificatePath is null ? null : X509CertificateLoader.LoadCertificateFromFile(
                Path.GetFullPath(config.ServerCaCertificatePath, Path.GetDirectoryName(Path.GetFullPath(args[0]))!));
            bool Validate(object sender, X509Certificate? certificate, X509Chain? _, SslPolicyErrors errors)
            {
                if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
                using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root!);
                chain.ChainPolicy.RevocationMode = config.DevelopmentCaWithoutRevocation ? X509RevocationMode.NoCheck : X509RevocationMode.Online;
                chain.ChainPolicy.DisableCertificateDownloads = true;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                return chain.Build(leaf);
            }
            var options = new TcpRepositoryOptions<IExampleProfile>
            {
                Contract = new ExampleProfileConfig(), RuntimeTypes = new(typeof(ExampleProfile)),
                Connection = new()
                {
                    Host = config.Host, Port = config.Port, TargetHost = config.TargetHost, StoreAlias = config.StoreAlias,
                    Manifest = config.ProfileRecordAccess ? ExampleProfileConfig.RecordManifest : ExampleProfileConfig.Manifest,
                    AuthenticationMode = TcpStoreAuthenticationMode.JwtBearer,
                    TokenProvider = new FixedAccessTokenProvider(new AccessToken(token)),
                    ServerCertificateValidation = root is null ? null : Validate
                }
            };
            if (config.ProfileRecordAccess) options = options.WithRecordAccess(ExampleProfileConfig.Fields);
            await using var repository = new TcpRepository<IExampleProfile>(options);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IExampleProfile? profile;
            switch (args[1])
            {
                case "create":
                    profile = await repository.SaveAsync(new ExampleProfile { DisplayName = args.Length > 2 ? args[2] : "Example" }, deadline.Token);
                    break;
                case "read":
                    profile = await repository.QueryFirstAsync(_ => true, deadline.Token);
                    break;
                case "exact" or "prefix" or "suffix" when args.Length == 3:
                    var text = args[2];
                    profile = args[1] switch
                    {
                        "exact" => await repository.SearchFirstAsync(p => p.DisplayName == text, deadline.Token),
                        "prefix" => await repository.SearchFirstAsync(p => p.DisplayName.StartsWith(text, StringComparison.Ordinal), deadline.Token),
                        _ => await repository.SearchFirstAsync(p => p.DisplayName.EndsWith(text, StringComparison.Ordinal), deadline.Token)
                    };
                    break;
                case "rename":
                    profile = await repository.QuerySingleAsync(_ => true, deadline.Token);
                    profile.DisplayName = args[2];
                    profile = await repository.SaveAsync(profile, deadline.Token);
                    break;
                case "update":
                    if (config.ProfileRecordAccess)
                        throw new ArgumentException("The host owns the counter. Use rename to edit the profile.");
                    profile = await repository.QuerySingleAsync(_ => true, deadline.Token);
                    profile.Counter = int.Parse(args[2], CultureInfo.InvariantCulture);
                    if (args.Length == 5)
                    {
                        await File.WriteAllTextAsync(args[3], profile.Envelope!.RevisionTimestampUtcMicroseconds.ToString(CultureInfo.InvariantCulture), deadline.Token);
                        while (!File.Exists(args[4])) await Task.Delay(25, deadline.Token);
                    }
                    profile = await repository.SaveAsync(profile, deadline.Token);
                    break;
                case "delete":
                    profile = await repository.QueryFirstAsync(_ => true, deadline.Token);
                    if (profile is not null) await repository.DeleteAsync(profile, deadline.Token);
                    profile = null;
                    break;
                default: throw new ArgumentException("Unknown command.");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", found = profile is not null,
                name = profile?.DisplayName, counter = profile?.Counter, revision = profile?.Envelope?.RevisionTimestampUtcMicroseconds }));
            return 0;
        }
        catch (WriteConflictException<IExampleProfile> exception)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { status = "conflict", expected = exception.ExpectedRevision, current = exception.CurrentRevision }));
            return 2;
        }
        catch (RemoteRepositoryCommitOutcomeUnknownException)
        {
            Console.Error.WriteLine("Outcome unknown. Read fresh state and reconcile before another write.");
            return 3;
        }
        catch (Exception exception)
        {
            // Avoid dumping credentials, configuration or token-validation exception details.
            Console.Error.WriteLine("Repository operation failed: " + exception.GetType().Name);
            return 1;
        }
    }
}
