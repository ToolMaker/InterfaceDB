# Build outside the checkout with an empty package cache. Published copies of the
# same version must never be able to satisfy the release smoke test.
param([string] $PackageDirectory = 'artifacts/packages')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$feed = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$packages = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'PackageProjects.json') -Raw | ConvertFrom-Json
[xml] $metadata = Get-Content -LiteralPath (Join-Path $root $packages[0].project)
$version = [string] $metadata.Project.PropertyGroup.Version
$parent = if ($IsWindows) { 'C:\Temp' } else { [IO.Path]::GetTempPath() }
$name = 'InterfaceDB-Consumer-' + [guid]::NewGuid().ToString('N')
$run = (New-Item -ItemType Directory -Path (Join-Path $parent $name)).FullName
try {
    $sample = Join-Path $root 'samples/InterfaceDB.Relationships'
    Copy-Item -LiteralPath (Join-Path $sample 'Program.cs') -Destination $run
    Copy-Item -LiteralPath (Join-Path $root 'global.json') -Destination $run
    [xml] $project = Get-Content -LiteralPath (Join-Path $sample 'InterfaceDB.Relationships.csproj')
    foreach ($node in @($project.SelectNodes('//ProjectReference'))) {
        [void] $node.ParentNode.RemoveChild($node)
    }
    $references = $project.CreateElement('ItemGroup')
    foreach ($package in $packages) {
        $node = $project.CreateElement('PackageReference')
        $node.SetAttribute('Include', $package.id)
        $node.SetAttribute('Version', "[$version]")
        [void] $references.AppendChild($node)
    }
    [void] $project.DocumentElement.AppendChild($references)
    $project.Save((Join-Path $run 'Consumer.csproj'))
    $escapedFeed = [Security.SecurityElement]::Escape($feed)
    @"
<configuration>
  <packageSources>
    <clear />
    <add key="release" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="release"><package pattern="InterfaceDB*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $run 'NuGet.Config') -Encoding utf8
    Push-Location -LiteralPath $run
    try {
        dotnet restore Consumer.csproj --configfile NuGet.Config --packages ./cache -p:NuGetAudit=true -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905
        if ($LASTEXITCODE) { throw 'Consumer restore failed.' }
        foreach ($package in $packages) {
            $id = $package.id.ToLowerInvariant()
            $file = "$id.$version.nupkg"
            $actual = Get-FileHash -LiteralPath "cache/$id/$version/$file"
            $expected = Get-FileHash -LiteralPath (Join-Path $feed "$($package.id).$version.nupkg")
            if ($actual.Hash -ne $expected.Hash) { throw "Unexpected package contents for $id." }
        }
        # The shipped package must enforce indexed predicates without a separate
        # analyzer reference. Ordinary LINQ after the response must still build.
        @"
using InterfaceDB.Development.Samples.Relationships;
using InterfaceDB.Repositories;

internal static class FilterBoundary
{
    public static IAsyncEnumerable<IInvoice> Valid(IRepository<IInvoice> invoices)
        => invoices.QueryManyAsync(x => x.Number > 0).Where(x => x.AtPurchase != null);
#if INVALID_FILTER
    private static bool Inspect(IInvoice invoice) => invoice.AtPurchase != null;
    public static void Invalid(IRepository<IInvoice> invoices)
    {
        _ = invoices.QueryManyAsync(x => x.Open && x.AtPurchase != null);
        _ = invoices.SearchFirstAsync(x => Inspect(x));
    }
#endif
}
"@ | Set-Content -LiteralPath 'FilterBoundary.cs' -Encoding utf8
        $failure = & dotnet build Consumer.csproj -c Release --no-restore -p:DefineConstants=INVALID_FILTER 2>&1
        if (!$LASTEXITCODE -or !($failure -match 'FilterBoundary\.cs.*error IDB006') -or
            !($failure -match 'FilterBoundary\.cs.*error IDB007')) {
            $failure | Out-Host
            throw 'The packaged filter analyzer did not reject both invalid predicates.'
        }
        dotnet run --project Consumer.csproj -c Release --no-restore
        if ($LASTEXITCODE) { throw 'Packaged consumer failed.' }
        Write-Host "Verified $($packages.Count) packaged libraries at $version."
    }
    finally { Pop-Location }
}
finally {
    $owned = Get-Item -LiteralPath $run -Force
    if ($owned.FullName -ne [IO.Path]::GetFullPath((Join-Path $parent $name)) -or $owned.LinkType) {
        throw 'Consumer scratch directory changed. Cleanup refused.'
    }
    Remove-Item -LiteralPath $owned.FullName -Recurse -Force
}
