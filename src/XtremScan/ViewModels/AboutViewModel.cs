using CommunityToolkit.Mvvm.ComponentModel;
using Xtrem.Logging;

namespace XtremScan.ViewModels;

/// <summary>
/// Page À propos (celle de l'app, gardée). Version lue par le module de journal (<see cref="BuildInfo"/>, version
/// d'information de l'exe) : plus de numéro de repli écrit en dur (lot D5 de la grosse mise à jour).
/// </summary>
public partial class AboutViewModel : ObservableObject
{
    public AboutViewModel(BuildInfo build)
    {
        VersionText = build.Version;
    }

    public string VersionText { get; }
}
