using System.Windows;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Desktop.ViewModels;

namespace Bridge.Desktop.Views;

public partial class ProfileEditWindow : Window
{
    private readonly ProfileEditViewModel _vm;
    private readonly IClock _clock;

    public ProfileEditWindow(ProfileEditViewModel vm, IClock clock)
    {
        InitializeComponent();
        _vm = vm;
        _clock = clock;
        DataContext = vm;
    }

    public BrowserProfile? Result { get; private set; }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Result = _vm.Build(_clock);
        if (Result is null) return;
        if (Result.Environment is EnvironmentKind.Prod or EnvironmentKind.Unknown &&
            MessageBox.Show(this, $"This profile is classified {Result.Environment}. Mutating agent actions are treated as higher risk and need approval. Continue?",
                "Environment", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return;
        DialogResult = true;
    }
}
