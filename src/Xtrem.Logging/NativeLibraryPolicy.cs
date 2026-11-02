using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Xtrem.Logging;

/// <summary>
/// DLL système des <c>DllImport</c> chargées depuis System32, jamais depuis le dossier de l'exe.
/// Sans résolveur, .NET cherche un <c>DllImport("dwmapi.dll")</c> d'abord à côté de l'assembly : une DLL du même nom
/// posée là serait chargée (et <c>[DefaultDllImportSearchPaths(System32)]</c> seul ne s'est pas montré suffisant).
/// Le résolveur ne vaut que pour les assemblys inscrits (le module s'inscrit dans <see cref="XtremLog.Initialize"/>,
/// l'app inscrit le sien au tout début de <c>App()</c>) : la recherche du processus reste celle par défaut, que WinUI 3
/// exige (<c>SetDefaultDllDirectories</c> sur tout le processus casse le chargement de ses ressources, 0xc000027b).
/// Limite : une DLL chargée par Windows lui-même (dépendance d'une DLL système) n'est pas concernée ; le dossier
/// d'installation (Program Files) n'est inscriptible que par un administrateur.
/// </summary>
public static class NativeLibraryPolicy
{
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    private static readonly ConcurrentDictionary<Assembly, byte> Installed = new();
    private static readonly Lazy<LoadLibraryExWDelegate> LoadLibraryExW = new(BindLoadLibraryExW);

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)]
    private delegate IntPtr LoadLibraryExWDelegate(string fileName, IntPtr file, uint flags);

    /// <summary>
    /// Inscrit <paramref name="assembly"/> : à appeler avant son premier <c>DllImport</c>. Sans effet la deuxième fois,
    /// ni si l'app a déjà posé son propre résolveur sur cet assembly.
    /// </summary>
    public static void Install(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!Installed.TryAdd(assembly, 0))
            return;

        try
        {
            NativeLibrary.SetDllImportResolver(assembly, Resolve);
        }
        catch (InvalidOperationException)
        {
            // Résolveur déjà posé pour cet assembly (par l'app) : le sien est gardé.
        }
    }

    /// <summary>
    /// Nom simple d'une DLL présente dans System32 → chargée depuis System32 (échec = exception, jamais de repli
    /// sur le dossier de l'exe). Autre nom (DLL propre à l'app, chemin) → <see cref="IntPtr.Zero"/> : recherche normale.
    /// </summary>
    internal static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var name = SystemDllName(libraryName);
        if (name is null)
            return IntPtr.Zero;

        // Nom simple + LOAD_LIBRARY_SEARCH_SYSTEM32 : KnownDLLs et redirection WinSxS du contexte d'activation actif
        // respectés, là où un chemin complet contournerait cette redirection. Même résultat que la recherche par défaut
        // de .NET pour comctl32 : le manifeste du modèle (app.manifest) ne déclare pas Common-Controls 6, donc
        // comctl32 se résout en 5.82 (copie WinSxS), comme sans résolveur. WinUI 3 charge de son côté sa 6.0 (manifeste
        // de ses DLL) : deux copies dans le processus, voulues par Windows. Leurs sous-classements sont indépendants
        // (propriétés de fenêtre « CC32SubclassInfo » et « UxSubclassInfo », vues par un programme d'essai) : la 5.82 de
        // HostShutdownHook se pose au-dessus de la chaîne de WinUI (6.0) sans la toucher. 2026-11-02, module 1.4.1 :
        // accroche, WM_ENDSESSION simulé, défilement et fermeture contrôlés dans une app, sans conflit.
        var handle = LoadLibraryExW.Value(name, IntPtr.Zero, LoadLibrarySearchSystem32);
        if (handle != IntPtr.Zero)
            return handle;

        throw new DllNotFoundException(
            $"{name} : chargement depuis System32 impossible (code Win32 {Marshal.GetLastPInvokeError()}), dossier de l'exe non essayé.");
    }

    /// <summary><c>dwmapi</c> / <c>dwmapi.dll</c> présent dans System32 → <c>dwmapi.dll</c> ; sinon null.</summary>
    internal static string? SystemDllName(string libraryName)
    {
        if (string.IsNullOrWhiteSpace(libraryName) || libraryName.IndexOfAny(['\\', '/', ':']) >= 0)
            return null;

        var name = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? libraryName : libraryName + ".dll";
        return File.Exists(Path.Combine(Environment.SystemDirectory, name)) ? name : null;
    }

    // LoadLibraryExW lié à la main : un DllImport de kernel32 passerait lui-même par ce résolveur.
    // kernel32 est une KnownDLL déjà chargée dans tout processus : son nom simple ne peut pas être détourné.
    private static LoadLibraryExWDelegate BindLoadLibraryExW()
    {
        var kernel32 = NativeLibrary.Load("kernel32.dll");
        var export = NativeLibrary.GetExport(kernel32, "LoadLibraryExW");
        return Marshal.GetDelegateForFunctionPointer<LoadLibraryExWDelegate>(export);
    }
}
