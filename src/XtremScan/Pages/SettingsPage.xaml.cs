using XtremScan.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace XtremScan.Pages;

/// <summary>Réglages : thème ; options avancées repliées : télémétrie (tout ou rien), dossier des journaux.</summary>
public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
        Loaded += (_, _) => ViewModel.StartWatching();
        Unloaded += (_, _) => ViewModel.StopWatching();
    }

    public SettingsViewModel ViewModel { get; }
}
