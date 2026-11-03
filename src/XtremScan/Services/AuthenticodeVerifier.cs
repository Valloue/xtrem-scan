using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace XtremScan.Services;

/// <summary>État de la signature Authenticode d'un fichier.</summary>
public enum AuthenticodeStatus
{
    /// <summary>Signature présente, intacte, chaîne de confiance reconnue par Windows.</summary>
    Valid,

    /// <summary>Aucune signature.</summary>
    NotSigned,

    /// <summary>Signature intacte mais certificat non reconnu sur ce PC (racine inconnue, chaîne incomplète, expiré).</summary>
    Untrusted,

    /// <summary>Signature présente mais invalide (fichier modifié, certificat révoqué ou explicitement refusé…).</summary>
    Invalid,

    /// <summary>Vérification impossible (fichier absent ou illisible).</summary>
    Error
}

/// <summary>
/// Résultat d'une vérification. <see cref="Detail"/> et <see cref="Subject"/> sont journalisables (pas de chemin).
/// <see cref="CertificateSha256"/> : empreinte SHA-256 (64 hex majuscules) du certificat signataire, null sans signature.
/// </summary>
public sealed record AuthenticodeResult(AuthenticodeStatus Status, int HResult, string? Subject, string Detail,
    string? CertificateSha256 = null)
{
    public string HResultHex => "0x" + HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Vérifie la signature Authenticode d'un exécutable (Setup de mise à jour) via <c>WinVerifyTrust</c>,
/// hors ligne (pas de contrôle de révocation réseau). La politique d'acceptation est dans <c>UpdateService</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public static class AuthenticodeVerifier
{
    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    private const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    private const int CertEUntrustedRoot = unchecked((int)0x800B0109);
    private const int CertEChaining = unchecked((int)0x800B010A);
    private const int CertEExpired = unchecked((int)0x800B0101);
    private const int CertEUntrustedTestRoot = unchecked((int)0x800B010D);

    public static AuthenticodeResult Verify(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new AuthenticodeResult(AuthenticodeStatus.Error, 0, null, "fichier absent");

        var (subject, certificateSha256) = TryReadSigner(filePath);
        int trust;
        try
        {
            trust = WinVerifyTrustFile(filePath);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return new AuthenticodeResult(AuthenticodeStatus.Error, ex.HResult, subject, "WinVerifyTrust indisponible");
        }

        if (trust == 0)
            return new AuthenticodeResult(AuthenticodeStatus.Valid, 0, subject, "signature valide", certificateSha256);

        // « Pas de signature » n'est cru que si aucun certificat n'est extractible du fichier :
        // une signature présente mais refusée avec ce code est traitée comme invalide.
        if (trust is TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown)
        {
            return subject is null
                ? new AuthenticodeResult(AuthenticodeStatus.NotSigned, trust, null, "fichier non signé")
                : new AuthenticodeResult(AuthenticodeStatus.Invalid, trust, subject, "signature présente mais refusée", certificateSha256);
        }

        // WinVerifyTrust contrôle le hachage du fichier avant la chaîne : un fichier modifié rend TRUST_E_BAD_DIGEST
        // (Invalid ci-dessous), jamais ces codes. Untrusted = signature intacte, seul le certificat est inconnu de ce PC
        // (cas du certificat auto-signé de la suite, reconnu par son empreinte dans UpdateService).
        if (trust is CertEUntrustedRoot or CertEChaining or CertEExpired or CertEUntrustedTestRoot)
            return new AuthenticodeResult(AuthenticodeStatus.Untrusted, trust, subject, "certificat non reconnu sur ce PC", certificateSha256);

        return new AuthenticodeResult(AuthenticodeStatus.Invalid, trust, subject, "signature invalide", certificateSha256);
    }

    /// <summary>Sujet (nom simple) et empreinte SHA-256 du certificat de signature, ou (null, null) sans signature.</summary>
    private static (string? Subject, string? Sha256) TryReadSigner(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // API dédiée Authenticode : pas d'équivalent X509CertificateLoader pour un fichier signé
            using var signer = X509Certificate.CreateFromSignedFile(filePath);
            using var certificate = new X509Certificate2(signer);
#pragma warning restore SYSLIB0057
            return (certificate.GetNameInfo(X509NameType.SimpleName, false),
                certificate.GetCertHashString(HashAlgorithmName.SHA256));
        }
        catch (CryptographicException)
        {
            return (null, null);
        }
    }

    private static int WinVerifyTrustFile(string filePath)
    {
        var fileInfo = new WinTrustFileInfo
        {
            cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            pcwszFilePath = filePath,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,              // WTD_UI_NONE
                fdwRevocationChecks = 0,     // WTD_REVOKE_NONE : pas de latence réseau
                dwUnionChoice = 1,           // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 0,           // WTD_STATEACTION_IGNORE : aucun état à libérer
                dwProvFlags = 0x00000080     // WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WinTrustData pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
    }
}
