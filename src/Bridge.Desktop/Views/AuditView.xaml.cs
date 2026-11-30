using System.Windows;
using Bridge.Desktop.ViewModels;
using Microsoft.Win32;

namespace Bridge.Desktop.Views;

public partial class AuditView : System.Windows.Controls.UserControl
{
    public AuditView()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) => { if (IsVisible && DataContext is AuditViewModel vm) await vm.Refresh(); };
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "JSON lines (*.jsonl)|*.jsonl", FileName = $"audit-{DateTime.Now:yyyyMMdd-HHmm}.jsonl" };
        if (dlg.ShowDialog() == true && DataContext is AuditViewModel vm) await vm.ExportAsync(dlg.FileName);
    }
}
