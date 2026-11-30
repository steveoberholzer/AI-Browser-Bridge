using System.Windows;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Desktop.ViewModels;

namespace Bridge.Desktop.Views;

public partial class ProfileManagerWindow : Window
{
    private readonly MainViewModel _vm;

    public ProfileManagerWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Load();
    }

    private void Load() => List.ItemsSource = _vm.Runtime.Profiles.List();
    private BrowserProfile? Selected => List.SelectedItem as BrowserProfile;

    private void New_Click(object sender, RoutedEventArgs e) => EditProfile(null);
    private void Edit_Click(object sender, RoutedEventArgs e) { if (Selected is { } p) EditProfile(p); }

    private void EditProfile(BrowserProfile? p)
    {
        var dlg = new ProfileEditWindow(new ProfileEditViewModel(p), _vm.Runtime.Clock) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is null) return;
        _vm.Runtime.Profiles.Save(dlg.Result);
        _ = _vm.Runtime.Audit.WriteAsync("profile", p is null ? "profile.created" : "profile.updated", operatorIdentity: _vm.OperatorIdentity,
            profileId: dlg.Result.Id, details: $"{dlg.Result.DisplayName} env={dlg.Result.Environment} origins={string.Join(",", dlg.Result.AllowedOrigins)}");
        _vm.ReloadProfiles();
        Load();
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        if (p.Id != _vm.Runtime.Governance.Profile?.Id)
        {
            MessageBox.Show(this, "Switch to this profile first; sign-out clears the active profile's browsing data.", "Sign out");
            return;
        }
        if (MessageBox.Show(this, $"Clear cookies, storage and cache for '{p.DisplayName}'?", "Sign out", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await _vm.Browser.SignOutAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } p) return;
        if (MessageBox.Show(this, $"Delete profile '{p.DisplayName}' and all of its browser data (cookies, cache, downloads)? This cannot be undone.", "Delete profile",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (p.Id == _vm.Runtime.Governance.Profile?.Id) _vm.Runtime.Governance.SetProfile(null, false, _vm.OperatorIdentity);
        await _vm.Browser.DeleteProfileDataAsync(p.Id);
        _vm.Runtime.Profiles.Delete(p.Id);
        _ = _vm.Runtime.Audit.WriteAsync("profile", "profile.deleted", operatorIdentity: _vm.OperatorIdentity, profileId: p.Id, details: p.DisplayName);
        _vm.ReloadProfiles();
        Load();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
