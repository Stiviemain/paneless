using Avalonia.Controls;
using Avalonia.Interactivity;
using Paneless.App.Localization;
using Paneless.Core;

namespace Paneless.App.Views;

public sealed record ConnectionExportChoice(IConnectionExporter Exporter, ExportDisplayMode DisplayMode, string RootFolder);

/// <summary>Picks the target export format (remote tool or browser bookmarks), display mode, and folder before saving.</summary>
public partial class ConnectionExportWindow : Window
{
    public ConnectionExportWindow()
    {
        InitializeComponent();
        FormatBox.ItemsSource = ConnectionExporters.All;
        FormatBox.SelectedIndex = 0;
        SyncFormatCapabilities();
    }

    public static async Task<ConnectionExportChoice?> AskAsync(Window owner, string summary, string defaultFolder = "Paneless")
    {
        var w = new ConnectionExportWindow();
        w.SummaryText.Text = summary;
        w.FolderBox.Text = defaultFolder;
        return await w.ShowDialog<ConnectionExportChoice?>(owner);
    }

    void OnFormatChanged(object? sender, SelectionChangedEventArgs e) => SyncFormatCapabilities();

    void SyncFormatCapabilities()
    {
        if (FormatBox.SelectedItem is not IConnectionExporter exporter) return;
        OpenInLabel.IsVisible = exporter.SupportsEmbedded;
        OpenInPanel.IsVisible = exporter.SupportsEmbedded;
        EmbeddedRadio.IsEnabled = exporter.SupportsEmbedded;
        if (!exporter.SupportsEmbedded && EmbeddedRadio.IsChecked == true)
            ExternalRadio.IsChecked = true;

        HintText.Text = exporter.Id == "browser-bookmarks"
            ? Loc.T("Saves an HTML bookmarks file you can import into Chrome, Edge, Brave, or Firefox (with folders and app icons). Also keeps the local browser server ready while Paneless runs.")
            : Loc.T("Imports into your remote tool’s vault with icons and folder structure. Re-importing later updates existing entries instead of duplicating them.");
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    void OnExport(object? sender, RoutedEventArgs e)
    {
        if (FormatBox.SelectedItem is not IConnectionExporter exporter) return;
        var mode = exporter.SupportsEmbedded && EmbeddedRadio.IsChecked == true
            ? ExportDisplayMode.Embedded
            : ExportDisplayMode.External;
        Close(new ConnectionExportChoice(exporter, mode, (FolderBox.Text ?? "").Trim()));
    }
}
