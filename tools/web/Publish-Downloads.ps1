# Publie uniquement downloads/ (Setup latest + versions.json) vers
# /var/www/Xtrem/xtrem/xtremscan/downloads - sans toucher au reste du site.
# Auth : XTREM_SSH_PW (jamais dans le depot). Destination figee (rule auto-update.md,
# rule web-deploy.md, D-SETUP-PUBLISH, D-WEB-DEPLOY). Skill compiler_publier.
# Refuse de publier si versions.json n'a pas de sha256 valide pour latest, si le Setup
# manque ou si son SHA-256 ne correspond pas (D-UPDATE).
# ASCII + sans accents : Windows PowerShell 5.1 lit les .ps1 sans BOM en ANSI.
# -WebRoot = dossier qui contient downloads\ ; par defaut, trouve par tools\setup\Find-AppLayout.ps1
# (disposition du modele : web\downloads\ ; une app plus ancienne peut l'avoir ailleurs).
# Gardes propres a Xtrem Scan (rule xtremscan.md, reprises de l'ancien script au lot D8 de la grosse
# mise a jour) : destination xtremscan seulement, jamais le dossier downloads d'une autre app (xtremrec) ;
# un manifeste dont le produit n'est pas "Xtrem Scan" (ou qui cite Xtrem Rec) ne se publie jamais, controle fait
# avant PuTTY et le mot de passe ; controle distant apres envoi, avec son propre message.
param(
    [string]$WebRoot,
    [string]$Password = $env:XTREM_SSH_PW
)

$ErrorActionPreference = "Stop"

$appName = "XtremScan"

if ([string]::IsNullOrWhiteSpace($WebRoot)) {
    $layout = & (Join-Path $PSScriptRoot "..\setup\Find-AppLayout.ps1") -AppName $appName
    if (-not $layout.DownloadsDir) {
        throw "downloads\versions.json introuvable : $($layout.Problems['Versions'])"
    }
    $WebRoot = Split-Path -Parent $layout.DownloadsDir
}
$appSlug = "xtremscan"
$sshHost = "192.168.1.38"
$sshUser = "root"
$sshPort = 22
$hostKey = "SHA256:933FdE4oKnoMMuTVpqoj4ylCO7fj2zYYdlnjv/gHEEE"
$plink = "C:\Program Files\PuTTY\plink.exe"
$pscp = "C:\Program Files\PuTTY\pscp.exe"

# Garde : le modele non instancie (jetons) ou un nom invalide ne publie jamais.
if ($appSlug -notmatch '^[a-z][a-z0-9]*$' -or $appName -notmatch '^[A-Za-z][A-Za-z0-9]*$' -or $appSlug -ne $appName.ToLowerInvariant()) {
    throw "Nom d'app invalide ($appName / $appSlug) : script du modele non instancie ?"
}

$remoteRoot = "/var/www/Xtrem/xtrem/$appSlug"
$remoteDownloads = "$remoteRoot/downloads"

# Garde Xtrem Scan : cible figee (egalite exacte), donc jamais le dossier d'une autre app (xtremrec compris).
if ($remoteDownloads -cne '/var/www/Xtrem/xtrem/xtremscan/downloads') {
    throw "Cible refusee : $remoteDownloads"
}

if (-not (Test-Path -LiteralPath $WebRoot)) {
    throw "Dossier site introuvable : $WebRoot"
}

# Garde Xtrem Scan, avant PuTTY et le mot de passe (elle s'eprouve sans aucun secret) : une copie du manifeste
# d'une autre app (produit "Xtrem Rec", ou fichier qui la cite) ne se publie jamais.
$scanVersions = Join-Path (Join-Path $WebRoot "downloads") "versions.json"
if (Test-Path -LiteralPath $scanVersions -PathType Leaf) {
    $scanText = [System.IO.File]::ReadAllText($scanVersions, [System.Text.Encoding]::UTF8)
    $scanProduct = [string]($scanText | ConvertFrom-Json).product
    if ($scanProduct -cne 'Xtrem Scan') {
        throw "versions.json : produit '$scanProduct' au lieu de Xtrem Scan - publication interdite."
    }
    if ($scanText -match 'XtremRec|Xtrem Rec') {
        throw "versions.json : produit Xtrem Scan, mais le fichier cite Xtrem Rec - publication interdite."
    }
}

if (-not (Test-Path -LiteralPath $plink) -or -not (Test-Path -LiteralPath $pscp)) {
    throw "PuTTY plink/pscp introuvables."
}
if ([string]::IsNullOrWhiteSpace($Password)) {
    throw "Definir XTREM_SSH_PW (ne pas ecrire le mot de passe dans le depot)."
}

$webRoot = (Resolve-Path -LiteralPath $WebRoot).Path
$localDownloads = Join-Path $webRoot "downloads"
$versions = Join-Path $localDownloads "versions.json"
$filesDir = Join-Path $localDownloads "files"

if (-not (Test-Path -LiteralPath $versions)) {
    throw "versions.json manquant : $versions"
}
if (-not (Test-Path -LiteralPath $filesDir)) {
    throw "Dossier files manquant : $filesDir"
}

# Le manifeste doit porter un sha256 valide pour latest (D-UPDATE) : sinon publication refusee.
$catalog = [System.IO.File]::ReadAllText($versions, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$latest = [string]$catalog.latest
if ($latest -notmatch '^\d+\.\d+\.\d+$') {
    throw "versions.json : latest '$latest' invalide - publication interdite."
}
$latestEntry = @($catalog.versions) | Where-Object { $_ -and [string]$_.version -eq $latest } | Select-Object -First 1
if (-not $latestEntry) {
    throw "versions.json : aucune entree pour latest $latest - publication interdite (D-UPDATE)."
}
$sha = [string]$latestEntry.sha256
if ($sha -notmatch '^[0-9a-f]{64}$') {
    throw ("versions.json : sha256 manquant ou invalide pour {0} - publication interdite (D-UPDATE)." -f $latest)
}
$expectedName = "$appName-Setup-$latest.exe"
$latestFile = Split-Path -Leaf ([string]$latestEntry.file)
if ($latestFile -ne $expectedName) {
    throw "versions.json : fichier '$latestFile' inattendu (attendu $expectedName)."
}
$setupPath = Join-Path $filesDir $latestFile
if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) {
    throw "Setup latest introuvable : $setupPath (versions.json latest=$latest)"
}
$actual = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $sha) {
    throw "SHA-256 du Setup ($actual) different de versions.json ($sha) - publication interdite."
}
$exe = Get-Item -LiteralPath $setupPath

$remote = "${sshUser}@${sshHost}"
Write-Host "      downloads -> $remoteDownloads"

& $plink -ssh -pw $Password -P $sshPort -batch -hostkey $hostKey $remote "mkdir -p $remoteDownloads/files && test -d $remoteRoot"
if ($LASTEXITCODE -ne 0) { throw "Dossier distant inaccessible ($remoteRoot)." }

# Setup d'abord, manifeste ensuite : un client ne voit jamais une version dont le Setup n'est pas en ligne.
$sizeMo = [math]::Round($exe.Length / 1MB, 1)
Write-Host "      $($exe.Name) ($sizeMo Mo)"
& $pscp -pw $Password -P $sshPort -batch -hostkey $hostKey $exe.FullName "${remote}:${remoteDownloads}/files/$($exe.Name)"
if ($LASTEXITCODE -ne 0) { throw "pscp $($exe.Name) a echoue." }

& $pscp -pw $Password -P $sshPort -batch -hostkey $hostKey $versions "${remote}:${remoteDownloads}/versions.json"
if ($LASTEXITCODE -ne 0) { throw "pscp versions.json a echoue." }

# Droits poses d'abord : ils le sont meme si le controle ci-dessous echoue (revue n. 28, R-3).
& $plink -ssh -pw $Password -P $sshPort -batch -hostkey $hostKey $remote "chown -R www-data:www-data $remoteDownloads && chmod 755 $remoteDownloads $remoteDownloads/files && chmod 644 $remoteDownloads/versions.json $remoteDownloads/files/*.exe && ls -la $remoteDownloads $remoteDownloads/files && cat $remoteDownloads/versions.json"
if ($LASTEXITCODE -ne 0) { throw "Finalisation distante a echoue." }

# Controle Xtrem Scan apres envoi, a part, avec son propre message : le manifeste en ligne est deja remplace.
& $plink -ssh -pw $Password -P $sshPort -batch -hostkey $hostKey $remote "grep -q 'Xtrem Scan' $remoteDownloads/versions.json && ! grep -q 'Xtrem Rec' $remoteDownloads/versions.json"
if ($LASTEXITCODE -ne 0) { throw "Manifeste EN LIGNE ($remoteDownloads/versions.json) : il ne dit pas Xtrem Scan ou cite Xtrem Rec. Il est deja publie : le verifier et le remplacer tout de suite." }

Write-Host "      OK : https://xtrem.valloue.fr/$appSlug/downloads/"
