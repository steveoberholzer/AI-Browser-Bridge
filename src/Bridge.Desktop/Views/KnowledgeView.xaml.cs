using System.Windows;
using Bridge.Desktop.ViewModels;
using Microsoft.Win32;

namespace Bridge.Desktop.Views;

public partial class KnowledgeView : System.Windows.Controls.UserControl
{
    public KnowledgeView() => InitializeComponent();

    private KnowledgeViewModel? Vm => DataContext as KnowledgeViewModel;

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Knowledge pack (*.aibb-pack.json;*.json)|*.aibb-pack.json;*.json", Title = "Import knowledge pack (imported as untrusted drafts)" };
        if (dlg.ShowDialog() == true && Vm is { } vm) await vm.ImportAsync(dlg.FileName);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "Knowledge pack (*.aibb-pack.json)|*.aibb-pack.json", FileName = "knowledge.aibb-pack.json" };
        if (dlg.ShowDialog() == true && Vm is { } vm) await vm.ExportAsync(dlg.FileName);
    }
}
