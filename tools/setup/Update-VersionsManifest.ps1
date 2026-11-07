<#
  Ecrit web/downloads/versions.json (manifeste de mise a jour, D-UPDATE, rule auto-update.md).
  Ne jamais ecrire ce fichier a la main.

  Mode normal (appele par BUILD-SETUP.bat apres la compilation du Setup) :
    Update-VersionsManifest.ps1 -VersionsPath <versions.json> -Version 1.2.3 -FileName <App>-Setup-1.2.3.exe
                                -SetupPrefix <App> [-ProductName "<Nom affiche>"] [-SetupPath <chemin du Setup>]
    - calcule le SHA-256 du Setup (defaut : <dossier de versions.json>\files\<FileName>) ;
    - ajoute l'entree de cette version, ou la remplace si elle existe deja ;
    - garde l'historique des autres versions ;
    - latest = plus haute version SemVer ; recommended = true seulement sur latest ;
    - trie les versions par SemVer decroissant.
    -ProductName est facultatif : a defaut, le "product" deja present dans le manifeste est garde
    (utile depuis un .bat, ou cmd ne transmet pas bien les accents).

  Mode initialisation (appele par le generateur de nouvelle app) :
    Update-VersionsManifest.ps1 -Init -VersionsPath <versions.json> -Version 0.1.0 -ProductName "<Nom affiche>" [-Force]
    - cree { product, latest, platform, versions: [] } ;
    - refuse d'ecraser un vrai manifeste deja rempli (au moins une version reelle) sauf -Force ;
    - le modele a jetons de Commun (valeurs non remplacees) est remplacable sans -Force.

  Code de sortie : 0 = OK, 1 = erreur (message sur la sortie d'erreur).
  ASCII uniquement : Windows PowerShell 5.1 lit les .ps1 sans BOM en ANSI.
#>
param(
    [string]$VersionsPath,
    [string]$Version,
    [string]$FileName,
    [string]$ProductName,
    [string]$SetupPrefix,
    [string]$SetupPath,
    [switch]$Init,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

$Platform = 'Windows 10/11 (x64)'
$Notes = 'Installateur Windows x64 (Inno)'

# Jetons du modele Commun (ecrits en morceaux pour ne pas etre remplaces a l'instanciation
# ni detectes par tools/check-tokens.ps1).
$TemplateTokens = @(
    ('product' + '_name'), ('version' + '_number'), ('label' + '_name'), ('date' + '_name'),
    ('file' + '_name'), ('notes' + '_name'), ('sha256' + '_hash'), ('app' + '_name'), ('app' + '_slug')
)
$TemplatePattern = '\b(' + ($TemplateTokens -join '|') + ')\b|^true/false$'

function Fail([string]$message) {
    [Console]::Error.WriteLine("Update-VersionsManifest : $message")
    exit 1
}

function Test-SemVer([string]$value) {
    return ($value -match '^\d+\.\d+\.\d+$')
}

function Get-SemVerKey([string]$value) {
    # Cle de tri numerique major.minor.patch (System.Version accepte 3 segments).
    return [System.Version]::new($value)
}

function Test-TemplateValue($value) {
    if ($null -eq $value) { return $false }
    if ($value -is [string]) { return ($value -match $TemplatePattern) }
    return $false
}

function Test-TemplateEntry($entry) {
    # Une entree est "modele" si une de ses valeurs est encore un jeton du modele.
    foreach ($p in $entry.PSObject.Properties) {
        if (Test-TemplateValue $p.Value) { return $true }
    }
    return $false
}

function Read-Manifest([string]$path) {
    # Renvoie $null si absent ; leve une erreur si illisible.
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    $raw = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    return ($raw | ConvertFrom-Json)
}

function Get-RealEntries($catalog) {
    # Entrees reelles = version SemVer et aucun jeton du modele.
    $result = @()
    if ($null -eq $catalog) { return $result }
    if ($null -eq $catalog.PSObject.Properties['versions']) { return $result }
    foreach ($e in @($catalog.versions)) {
        if ($null -eq $e) { continue }
        if (Test-TemplateEntry $e) { continue }
        if (-not (Test-SemVer ([string]$e.version))) { continue }
        $result += $e
    }
    return $result
}

function Write-Manifest([string]$path, $catalog) {
    $dir = Split-Path -Parent $path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $json = $catalog | ConvertTo-Json -Depth 6
    # PowerShell 5.1 transforme un tableau vide en "{}" dans certains cas : on force "[]".
    $json = $json -replace '"versions":\s*\{\s*\}', '"versions":  [ ]'
    $tmp = "$path.tmp"
    [System.IO.File]::WriteAllText($tmp, $json + "`r`n", [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $path -Force
}

function ConvertTo-Entry($e) {
    # Recopie une entree existante dans l'ordre canonique des champs.
    $entry = [ordered]@{}
    foreach ($name in @('version', 'label', 'date', 'file', 'available', 'recommended', 'notes', 'sha256')) {
        $prop = $e.PSObject.Properties[$name]
        if ($null -ne $prop) { $entry[$name] = $prop.Value }
    }
    foreach ($p in $e.PSObject.Properties) {
        if (-not $entry.Contains($p.Name)) { $entry[$p.Name] = $p.Value }
    }
    return $entry
}

# --- Controles communs -------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($VersionsPath)) { Fail 'parametre -VersionsPath obligatoire.' }
if ([string]::IsNullOrWhiteSpace($Version)) { Fail 'parametre -Version obligatoire.' }
if (-not (Test-SemVer $Version)) { Fail "version '$Version' invalide (attendu major.minor.patch)." }
$VersionsPath = [System.IO.Path]::GetFullPath($VersionsPath)

# --- Mode initialisation -----------------------------------------------------
if ($Init) {
    if ([string]::IsNullOrWhiteSpace($ProductName)) { Fail 'parametre -ProductName obligatoire avec -Init.' }
    if (Test-TemplateValue $ProductName) { Fail "nom de produit '$ProductName' invalide (jeton du modele)." }

    $existing = $null
    $readError = $null
    try { $existing = Read-Manifest $VersionsPath } catch { $readError = $_.Exception.Message }

    if ($readError -and -not $Force) {
        Fail "manifeste existant illisible ($readError) : refus d'ecraser sans -Force."
    }
    $real = @(Get-RealEntries $existing)
    if ($real.Count -gt 0 -and -not $Force) {
        Fail ("manifeste deja rempli ({0} version(s) publiee(s), latest={1}) : refus d'ecraser sans -Force." -f $real.Count, $existing.latest)
    }

    $catalog = [ordered]@{
        product  = $ProductName
        latest   = $Version
        platform = $Platform
        versions = @()
    }
    try { Write-Manifest $VersionsPath $catalog } catch { Fail "ecriture impossible : $($_.Exception.Message)" }
    Write-Host "      versions.json initialise ($ProductName, latest=$Version, aucune version publiee)"
    exit 0
}

# --- Mode normal -------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($FileName)) { Fail 'parametre -FileName obligatoire.' }
if ([string]::IsNullOrWhiteSpace($SetupPrefix)) { Fail 'parametre -SetupPrefix obligatoire.' }
if ($SetupPrefix -notmatch '^[A-Za-z][A-Za-z0-9]*$') { Fail "prefixe de Setup '$SetupPrefix' invalide." }

$expectedName = "$SetupPrefix-Setup-$Version.exe"
if ($FileName -ne $expectedName) {
    Fail "nom de Setup inattendu : $FileName (attendu : $expectedName)."
}

if ([string]::IsNullOrWhiteSpace($SetupPath)) {
    $SetupPath = Join-Path (Split-Path -Parent $VersionsPath) (Join-Path 'files' $FileName)
}
if (-not (Test-Path -LiteralPath $SetupPath -PathType Leaf)) {
    Fail "Setup introuvable pour le SHA-256 : $SetupPath"
}
if ((Get-Item -LiteralPath $SetupPath).Length -eq 0) {
    Fail "Setup vide (0 octet, stub Nextcloud ?) : $SetupPath"
}

$existing = $null
try { $existing = Read-Manifest $VersionsPath } catch { Fail "manifeste existant illisible : $($_.Exception.Message)" }

if ([string]::IsNullOrWhiteSpace($ProductName)) {
    if ($null -ne $existing -and $existing.product -and -not (Test-TemplateValue ([string]$existing.product))) {
        $ProductName = [string]$existing.product
    }
    else {
        Fail 'parametre -ProductName obligatoire (aucun nom de produit valide dans le manifeste existant).'
    }
}
if (Test-TemplateValue $ProductName) { Fail "nom de produit '$ProductName' invalide (jeton du modele)." }

$sha256 = (Get-FileHash -LiteralPath $SetupPath -Algorithm SHA256).Hash.ToLowerInvariant()

$entries = @()
foreach ($e in @(Get-RealEntries $existing)) {
    if ([string]$e.version -eq $Version) { continue }   # remplacee par la nouvelle entree
    $entries += ,(ConvertTo-Entry $e)
}

$newEntry = [ordered]@{
    version     = $Version
    label       = $ProductName
    date        = (Get-Date -Format 'yyyy-MM-dd')
    file        = "downloads/files/$FileName"
    available   = $true
    recommended = $true
    notes       = $Notes
    sha256      = $sha256
}
$entries += ,$newEntry

# Tri SemVer decroissant ; latest = plus haute version ; recommended seulement sur latest.
$sorted = @($entries | Sort-Object -Property @{ Expression = { Get-SemVerKey ([string]$_['version']) } } -Descending)
$latest = [string]$sorted[0]['version']
foreach ($e in $sorted) {
    $e['recommended'] = ([string]$e['version'] -eq $latest)
}

if ($latest -ne $Version) {
    Write-Warning "La version compilee ($Version) est inferieure a latest ($latest) : latest reste $latest."
}

$catalog = [ordered]@{
    product  = $ProductName
    latest   = $latest
    platform = $Platform
    versions = $sorted
}

try { Write-Manifest $VersionsPath $catalog } catch { Fail "ecriture impossible : $($_.Exception.Message)" }
Write-Host "      versions.json mis a jour ($Version, sha256=$sha256, $($sorted.Count) version(s), latest=$latest)"
exit 0
