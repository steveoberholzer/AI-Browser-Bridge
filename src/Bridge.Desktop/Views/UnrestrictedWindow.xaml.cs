using System.Windows;
using Bridge.Desktop.ViewModels;

namespace Bridge.Desktop.Views;

public partial class UnrestrictedWindow : Window
{
    private readonly UnrestrictedViewModel _vm;

    public UnrestrictedWindow(UnrestrictedViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void Grant_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Grant() is not null) DialogResult = true;
    }
}
