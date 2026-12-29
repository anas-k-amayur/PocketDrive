# Build-time only. Input is Natural Earth 5.1.2 ne_110m_admin_0_countries.geojson
param(
    [Parameter(Mandatory)][string]$Source,
    [string]$Towns,
    [string]$OutputDirectory = "$PSScriptRoot/../android/app/src/main/assets"
)
$ErrorActionPreference = "Stop"
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$world = Get-Content -Raw -Encoding UTF8 -LiteralPath $Source | ConvertFrom-Json
$lines = foreach ($feature in $world.features) {
    $rings = @(foreach ($polygon in $feature.geometry.coordinates) {
        if ($feature.geometry.type -eq 'Polygon') { ,$polygon } else { $polygon }
    })
    $encoded = foreach ($ring in $rings) {
        ($ring | ForEach-Object { "$([math]::Round($_[0]*10000)),$([math]::Round($_[1]*10000))" }) -join ' '
    }
    "$($feature.properties.ADMIN)`t$($encoded -join '`t')".Replace('`t',"`t")
}
[IO.File]::WriteAllLines((Join-Path $OutputDirectory world.tsv), $lines, [Text.UTF8Encoding]::new($false))


if ($Towns) {
    $places = Get-Content -Raw -Encoding UTF8 -LiteralPath $Towns | ConvertFrom-Json
    $rows = foreach ($feature in $places.features) {
        $p = $feature.properties
        $latitude = [math]::Round([double]$p.latitude * 10000)
        $longitude = [math]::Round([double]$p.longitude * 10000)
        @($latitude, $longitude, $p.name, $p.adm1name, $p.adm0name) -join "`t"
    }
    [IO.File]::WriteAllText((Join-Path $OutputDirectory towns.tsv), ($rows -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
}
