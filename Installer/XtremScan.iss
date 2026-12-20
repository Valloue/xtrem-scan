; Script Inno Setup 6 - Xtrem Scan
; Ne pas compiler a la main : utiliser BUILD-SETUP.bat a la racine (il passe /DMyAppVersion, /DPublishDir,
; /DMyAppSrcDir et /O).
; Encodage : UTF-8 avec BOM (Inno Setup 6), pour les textes accentues de l'assistant. Commentaires en ASCII.
; App autonome de la suite Xtrem : AppId propre, aucun fichier partage avec les autres apps.
; Mise a jour automatique (D-UPDATE, rule auto-update.md) : l'app lance ce Setup avec
;   /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS
; SANS verbe "runas" : ce Setup demande lui-meme l'UAC (PrivilegesRequired=admin) et garde un process non eleve,
; d'ou l'entree [Run] "skipifnotsilent runasoriginaluser" relance l'app non elevee, sous le compte de l'utilisateur.

#ifndef MyAppVersion
#define MyAppVersion "0.12.1"
#endif

#define MyAppName "Xtrem Scan"
#define MyAppPublisher "valloue.fr"
#define MyAppURL "https://xtrem.valloue.fr/xtremscan/"
#define MyAppExeName "XtremScan.exe"
#define MySetupPrefix "XtremScan"
; Regles d'utilisation a accepter dans l'assistant (D-CGU, rule cgu-setup.md) : URL communes a la suite.
#define MyCguUrl "https://xtrem.valloue.fr/legal/cgu"
#define MyPrivacyUrl "https://xtrem.valloue.fr/legal/confidentialite"
; Dossier de publication (dotnet publish Release win-x64 self-contained) ; surchargeable par /DPublishDir=...
#ifndef PublishDir
#define PublishDir "..\artifacts\publish\win-x64"
#endif
; Dossier du projet de l'app (celui du .csproj) : BUILD-SETUP.bat le passe en absolu (/DMyAppSrcDir=...,
; trouve par tools\setup\Find-AppLayout.ps1) ; a defaut, disposition du modele.
#ifndef MyAppSrcDir
#define MyAppSrcDir AddBackslash(SourcePath) + "..\src\XtremScan"
#endif
; Icone de l'installeur : utilisee seulement si elle existe (une app neuve peut ne pas encore l'avoir).
; Xtrem Scan : icone de l'app Assets\XtremScan.ico (celle de l'exe et de la fenetre), pas App.ico du modele.
#define MySetupIcon AddBackslash(MyAppSrcDir) + "Assets\XtremScan.ico"

[Setup]
; AppId propre a l'app : ne jamais le changer apres la premiere publication (sinon double installation).
AppId={{77F23E8A-1642-4675-80A1-098E1D36A425}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Sortie par defaut ; BUILD-SETUP.bat la redirige dans %TEMP% (/O) pour eviter les verrous Nextcloud.
OutputDir=.\Output
OutputBaseFilename={#MySetupPrefix}-Setup-{#MyAppVersion}
#if FileExists(MySetupIcon)
SetupIconFile={#MySetupIcon}
#endif
; Signature (D-SIGN) : BUILD-SETUP.bat passe toujours /DSignSetup=1 et l'outil "xtremsign" (/S), certificat de la
; suite (XTREM_SIGN_THUMBPRINT) : Setup et desinstalleur signes. L'app n'installe qu'un Setup signe par ce certificat.
#ifdef SignSetup
SignTool=xtremsign
SignedUninstaller=yes
#endif
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Ferme l'app si elle tourne encore pendant la copie des fichiers (Restart Manager).
CloseApplications=yes
; Pas de relance par le Restart Manager : la relance est faite par [Run] (evite deux instances).
RestartApplications=no
RestartIfNeededByRun=no

[Languages]
Name: "french"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Raccourci de desinstallation des versions 0.11.x, nomme sans accent : retire a la mise a niveau, sinon le menu
; Demarrer garde deux entrees (tests n. 23, D-1). Propre a l'app (le modele de Commun a toujours eu "Désinstaller").
Type: files; Name: "{group}\Desinstaller {#MyAppName}.lnk"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{group}\Désinstaller {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; Assistant interactif : case "Lancer ..." (ignoree en /VERYSILENT).
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser
; Mise a jour silencieuse : relance l'app apres /VERYSILENT (rule auto-update.md, D-UPDATE).
Filename: "{app}\{#MyAppExeName}"; Flags: nowait postinstall skipifnotsilent runasoriginaluser

[Code]
// Acceptation des CGU (D-CGU, rule cgu-setup.md) : tant que la case n'est pas cochee, "Suivant" est
// desactive. Aucune page en /VERYSILENT : la mise a jour automatique ne redemande pas l'acceptation.
var
  CguPage: TWizardPage;
  CguCheck: TNewCheckBox;

procedure OpenUrl(const Url: String);
var
  ErrorCode: Integer;
begin
  ShellExec('open', Url, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;

procedure CguLinkClick(Sender: TObject);
begin
  OpenUrl('{#MyCguUrl}');
end;

procedure PrivacyLinkClick(Sender: TObject);
begin
  OpenUrl('{#MyPrivacyUrl}');
end;

procedure CguCheckClick(Sender: TObject);
begin
  WizardForm.NextButton.Enabled := CguCheck.Checked;
end;

function AddLink(const Caption: String; Top: Integer; OnClick: TNotifyEvent): Integer;
var
  Link: TNewStaticText;
begin
  Link := TNewStaticText.Create(CguPage);
  Link.Parent := CguPage.Surface;
  Link.Caption := Caption;
  Link.Cursor := crHand;
  Link.Font.Style := Link.Font.Style + [fsUnderline];
  Link.Font.Color := clBlue;
  Link.Left := 0;
  Link.Top := Top;
  Link.OnClick := OnClick;
  Result := Link.Top + Link.Height;
end;

procedure InitializeWizard;
var
  Bottom: Integer;
  Intro: TNewStaticText;
begin
  CguPage := CreateCustomPage(wpWelcome, 'Conditions d''utilisation',
    'Veuillez lire et accepter les règles d''utilisation avant d''installer.');

  Intro := TNewStaticText.Create(CguPage);
  Intro.Parent := CguPage.Surface;
  Intro.Left := 0;
  Intro.Top := 0;
  Intro.Width := CguPage.SurfaceWidth;
  Intro.AutoSize := False;
  Intro.WordWrap := True;
  Intro.Height := ScaleY(32);
  Intro.Caption := 'Cliquez sur un lien pour le lire dans votre navigateur, puis cochez la case pour continuer.';

  Bottom := AddLink('Conditions d''utilisation', Intro.Top + Intro.Height + ScaleY(8), @CguLinkClick);
  Bottom := AddLink('Politique de confidentialité', Bottom + ScaleY(8), @PrivacyLinkClick);

  CguCheck := TNewCheckBox.Create(CguPage);
  CguCheck.Parent := CguPage.Surface;
  CguCheck.Left := 0;
  CguCheck.Top := Bottom + ScaleY(24);
  CguCheck.Width := CguPage.SurfaceWidth;
  CguCheck.Checked := False;
  CguCheck.Caption := 'J''ai lu et j''accepte les conditions d''utilisation et la politique de confidentialité.';
  CguCheck.OnClick := @CguCheckClick;
end;

// Mise a jour silencieuse (/VERYSILENT, D-UPDATE) : la page est sautee. Sans cela, Inno appelle quand meme
// NextButtonClick sur cette page, la case n'est pas cochee, et l'installation s'arrete ("Failed to proceed to
// next wizard page; aborting", code 1) : aucune mise a jour automatique ne s'installerait.
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = CguPage.ID) and WizardSilent;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = CguPage.ID then
    WizardForm.NextButton.Enabled := CguCheck.Checked;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = CguPage.ID) and not CguCheck.Checked and not WizardSilent then
  begin
    MsgBox('Vous devez accepter les conditions pour installer le logiciel.', mbInformation, MB_OK);
    Result := False;
  end;
end;
