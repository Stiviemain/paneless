#if DEBUG
using Paneless.App.ViewModels;

namespace Paneless.App.Views;

public partial class MainWindow
{
    /// <summary>Testing aid (demo mode): starts the AI server even though demo mode normally keeps it off.</summary>
    public void StartAssistantServerForTest() => _mcp?.Start();

    // ---------------------------------------------------------------- testing aids (snapshots)

    public int DeviceListCount => Vm?.Items.OfType<DeviceItemViewModel>().Count() ?? 0;
    public int SelectedCount => DeviceList.SelectedItems?.Count ?? 0;

    /// <summary>Selects the first n devices of the list.</summary>
    public void SelectFirst(int n = 1)
    {
        if (Vm == null) return;
        var sel = DeviceList.Selection;
        sel.Clear();
        var picked = 0;
        for (var i = 0; i < Vm.Items.Count && picked < n; i++)
            if (Vm.Items[i] is DeviceItemViewModel) { sel.Select(i); picked++; }
    }
}
#endif
