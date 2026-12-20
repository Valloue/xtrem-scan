namespace XtremScan;

/// <summary>
/// Codes d'événement de l'app (<c>{PREFIXE}-{DOMAINE}-{NNN}</c>), stables une fois publiés.
/// Toujours passés en PROPRIÉTÉ (<c>logger.LogEvt(...)</c> ou <c>log.Evt(...)</c>), jamais dans le texte du message.
/// Les domaines LIFE, SYS, CRASH, LOG et TEL sont réservés au module Xtrem.Logging.
/// Table complète : docs/files/Journalisation.md.
/// </summary>
internal static class LogEvents
{
    /// <summary>Préfixe des codes (passé à <c>XtremLogOptions.EventPrefix</c>).</summary>
    public const string Prefix = "SCAN";

    // Socle (codes de la référence Commun).
    public const string AppStart = "SCAN-APP-001";        // fenêtre principale affichée
    public const string AppClose = "SCAN-APP-002";        // fermeture demandée
    public const string ShutdownHook = "SCAN-APP-003";    // accroche « fin de session Windows » indisponible
    public const string DataMigration = "SCAN-APP-004";   // copie unique des anciennes données (%LOCALAPPDATA%\XtremScan, gabarit grosse-maj)
    public const string PreviewCleanup = "SCAN-APP-005";  // nettoyage de preview\ au démarrage (propre à l'app)
    public const string Navigate = "SCAN-NAV-001";
    public const string SettingChanged = "SCAN-SET-001";
    public const string SettingsLoad = "SCAN-SET-002";
    public const string SettingsSave = "SCAN-SET-003";
    public const string ThemeApplied = "SCAN-UI-001";
    public const string OpenLogsFolder = "SCAN-UI-002";
    public const string OpenWebsite = "SCAN-UI-003";
    public const string UpdateCheck = "SCAN-UPD-001";
    public const string UpdateDownload = "SCAN-UPD-002";
    public const string UpdateVerify = "SCAN-UPD-003";
    public const string UpdateInstall = "SCAN-UPD-004";
    public const string UpdatePostpone = "SCAN-UPD-005";
    public const string UpdateCache = "SCAN-UPD-006";

    // Propres à Xtrem Scan.
    public const string DeviceList = "SCAN-DEV-001";      // liste des scanners (Actualiser, démarrage)
    public const string DeviceSelect = "SCAN-DEV-002";    // scanner choisi par l'utilisateur
    public const string DeviceAddress = "SCAN-DEV-003";   // adresse réseau du scanner (jamais l'IP dans le journal)
    public const string Capabilities = "SCAN-CAP-001";    // lecture des capacités du pilote
    public const string CapabilitySource = "SCAN-CAP-002"; // détail par source (vitre, chargeur, recto verso)
    public const string ResolutionMax = "SCAN-CAP-003";   // action « Maximum »
    public const string ScanSetting = "SCAN-CAP-004";     // réglage de scan choisi ou appliqué (format, couleur, profondeur, source, résolution)
    public const string BrotherProbe = "SCAN-BRO-001";    // sonde du protocole Brother (port 54921)
    public const string BrotherBusy = "SCAN-BRO-002";     // scanner Brother occupé, reprise
    public const string BrotherBanner = "SCAN-BRO-003";   // bannière du port Brother (nombre d'octets seulement)
    public const string BrotherScan = "SCAN-BRO-004";     // acquisition par le protocole Brother
    public const string ScannerMemory = "SCAN-BRO-005";   // résolutions du port Brother mémorisées (state\scanners.json)
    public const string Acquire = "SCAN-ACQ-001";         // aperçu ou scan demandé
    public const string WiaTransfer = "SCAN-ACQ-002";     // transfert WIA
    public const string AcquireFile = "SCAN-ACQ-003";     // fichier écrit, dpi relu dans l'en-tête
    public const string Export = "SCAN-EXP-001";          // export PDF / PNG / TIFF depuis le JPEG
    public const string DocumentSave = "SCAN-DOC-001";    // PDF du document enregistré
    public const string PageRemove = "SCAN-DOC-002";      // page retirée
    public const string DocumentClear = "SCAN-DOC-003";   // Nouveau document
    public const string PageEdit = "SCAN-DOC-004";        // quart de tour, angle, zoom, ordre des pages, recadrage remis à zéro
    public const string Draft = "SCAN-DOC-005";           // brouillon sur disque (chargé, écrit, supprimé)
    public const string PageDisplay = "SCAN-DOC-006";     // affichage d'une page (aperçu écran)
    public const string Straighten = "SCAN-DOC-007";      // Redresser (zone figée D-SCAN-ALIGN : journal seulement)
    public const string PageOrient = "SCAN-DOC-008";      // orientation automatique d'une page ajoutée (zone figée, journal seulement)
    public const string OrientationEstimate = "SCAN-DOC-009"; // estimation du quart de tour et de l'inclinaison (PageDeskew, zone figée)
    public const string Ocr = "SCAN-OCR-001";             // reconnaissance du texte demandée
    public const string OcrEngine = "SCAN-OCR-002";       // chargement des modèles Tesseract
    public const string OcrRead = "SCAN-OCR-003";         // lecture Tesseract d'une image (mots, confiance)
    public const string OcrOrientation = "SCAN-OCR-004";  // modèle d'orientation Tesseract
    public const string ViewZoom = "SCAN-UI-004";         // zoom / déplacement de l'aperçu
    public const string NavPane = "SCAN-NAV-002";         // volet de navigation (hamburger) ouvert / fermé, DEBUG
    public const string FolderPick = "SCAN-UI-005";       // sélecteur de dossier en échec (dossier refusé par Windows), WARN géré
}

/// <summary>Catégories (champ <c>cat</c> du .clef). Le module utilise aussi <c>cycle</c>, <c>system</c>, <c>crash</c>, <c>log</c>.</summary>
internal static class LogCategories
{
    public const string App = "app";
    public const string Usage = "usage";
    public const string Settings = "reglages";
    public const string Ui = "ui";
    public const string Update = "update";
    public const string Security = "securite";
    public const string Scan = "scan";
    public const string Document = "document";
    public const string Ocr = "ocr";
}
