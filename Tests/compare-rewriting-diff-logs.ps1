# Copyright (c) Microsoft Corporation.
# Licensed under the MIT License.

param(
    [ValidateSet("net11.0", "net10.0", "net8.0")]
    [string]$framework = "net11.0"
)

Import-Module $PSScriptRoot/../Scripts/common.psm1 -Force

$targets = [ordered]@{
    "rewriting" = "Tests.Rewriting"
    "rewriting-helpers" = "Tests.Rewriting.Helpers"
    "testing" = "Tests.BugFinding"
    "actors" = "Tests.Actors"
    "actors-testing" = "Tests.Actors.BugFinding"
}

$expected_hashes = [ordered]@{
    "net11.0|rewriting" = "E4147CBBE60C55DDD25A4CB47A0DBE99570F4B2BEB9F84A912A03C154A8D45C8"
    "net11.0|rewriting-helpers" = "6C25B8F64593309BD37E258A2C59683FB56B63B281AA20A9B41015D2BFDD2D85"
    "net11.0|testing" = "F159C634F2275FE331CAA33935E8C6E6BC5D93352BB36A30837B1284ABE525C4"
    "net11.0|actors" = "0BEB197078977C20D19F1C03344DBE57250D66D2286FE757E73C4B62E4A82AA5"
    "net11.0|actors-testing" = "BF0AE7141AEA3DF280E97B8311D68D8CF53786238A383C3C90C20E58775327B5"
    "net10.0|rewriting" = "E4147CBBE60C55DDD25A4CB47A0DBE99570F4B2BEB9F84A912A03C154A8D45C8"
    "net10.0|rewriting-helpers" = "6C25B8F64593309BD37E258A2C59683FB56B63B281AA20A9B41015D2BFDD2D85"
    "net10.0|testing" = "F159C634F2275FE331CAA33935E8C6E6BC5D93352BB36A30837B1284ABE525C4"
    "net10.0|actors" = "0BEB197078977C20D19F1C03344DBE57250D66D2286FE757E73C4B62E4A82AA5"
    "net10.0|actors-testing" = "BF0AE7141AEA3DF280E97B8311D68D8CF53786238A383C3C90C20E58775327B5"
    "net8.0|rewriting" = "BF6707F40AF0257AFAD07EDA8E9BF3E60349F347E7B52127847834C682DF72A3"
    "net8.0|rewriting-helpers" = "6C25B8F64593309BD37E258A2C59683FB56B63B281AA20A9B41015D2BFDD2D85"
    "net8.0|testing" = "1394ACE4EA80451E62CBCC85CDDE5015190DADD344FE2A6460F3DD5980EB6486"
    "net8.0|actors" = "9A5264A89FF0421B6DBB9493713A5F80CB1C9730A5B7CABAC7886FA7FAF258A8"
    "net8.0|actors-testing" = "F1E6C4150A7E83DDBA74CF6C7199D94FBC040EB69CBFA5277583C27DB16A0AA9"
}

Write-Comment -prefix "." -text "Comparing the test rewriting diff logs" -color "yellow"

# Compare all IL diff logs.
$succeeded = $true
foreach ($kvp in $targets.GetEnumerator()) {
    $project = $($kvp.Value)
    if ($project -eq $targets["actors"]) {
        $project = $targets["actors-testing"]
    } elseif ($project -eq $targets["rewriting-helpers"]) {
        $project = $targets["rewriting"]
    }

    $new = "$PSScriptRoot/$project/bin/$framework/Microsoft.Coyote.$($kvp.Value).diff.json"
    $new_hash = $(Get-FileHash $new).Hash
    Write-Comment -prefix "..." -text "Computed IL diff hash '$new_hash' for '$($kvp.Value)' project"
    $expected_hash = $expected_hashes["$framework|$($kvp.Key)"]
    if ($new_hash -ne $expected_hash) {
        Write-Error "The '$($kvp.Value)' project's IL diff hash '$new_hash' is not the expected '$expected_hash'."
        $succeeded = $false
    }
}

if (-not $succeeded) {
    exit 1
}

Write-Comment -prefix "." -text "Done" -color "green"
