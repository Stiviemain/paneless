using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Localization;
using Paneless.Core;

namespace Paneless.App.ViewModels;

/// <summary>One file or folder row/tile in the Files &amp; photos window.</summary>
public sealed partial class DeviceFileItem(DeviceFileEntry entry) : ObservableObject
{
    public DeviceFileEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Path => Entry.Path;
    public bool IsDir => Entry.IsDir;
    public string Kind => Entry.Kind;
    public long SizeBytes => Entry.Size;
    public DateTime Modified => Entry.Modified;
    public bool CanPreview => Kind is "image" or "video";

    public string IconGlyph => Kind switch
    {
        "dir" => "📁",
        "image" => "🖼",
        "video" => "🎬",
        "apk" => "📦",
        "audio" => "🎵",
        "doc" => "📄",
        _ => "📃",
    };

    public string TypeText => Kind switch
    {
        "dir" => Loc.T("Folder"),
        "image" => Loc.T("Image"),
        "video" => Loc.T("Video"),
        "audio" => Loc.T("Audio"),
        "apk" => Loc.T("APK"),
        "doc" => Loc.T("Document"),
        _ => Loc.T("File"),
    };

    public string SizeText => IsDir ? "" : DeviceFileOps.FormatBytes(Entry.Size);
    public string DateText => Entry.Modified > DateTime.MinValue ? Entry.Modified.ToString("g") : "";

    public string TooltipText
    {
        get
        {
            var parts = new List<string> { Name, TypeText };
            if (!IsDir) parts.Add(SizeText);
            if (DateText.Length > 0) parts.Add(DateText);
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] public partial Bitmap? Thumbnail { get; set; }
    public bool HasThumbnail => Thumbnail != null;
    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));

    [ObservableProperty] public partial bool IsCut { get; set; }
    public double ItemOpacity => IsCut ? 0.45 : 1.0;
    partial void OnIsCutChanged(bool value) => OnPropertyChanged(nameof(ItemOpacity));

    [ObservableProperty] public partial bool IsDropTarget { get; set; }
}

/// <summary>A pinned folder shortcut in the left Places sidebar.</summary>
public sealed partial class SidebarPlace(string label, string path, string iconGlyph, Func<Task> activate, string? aliasPath = null) : ObservableObject
{
    public string Label { get; } = label;
    public string Path { get; } = path;
    public string? AliasPath { get; } = aliasPath;
    public string IconGlyph { get; } = iconGlyph;
    public IRelayCommand ActivateCommand { get; } = new AsyncRelayCommand(activate);

    [ObservableProperty] public partial bool IsActive { get; set; }
}

/// <summary>A clickable segment in the top breadcrumb path bar.</summary>
public sealed class BreadcrumbSegment(string label, string path, bool isLast, bool showSeparator, Func<Task> activate)
{
    public string Label { get; } = label;
    public string Path { get; } = path;
    public bool IsLast { get; } = isLast;
    public bool ShowSeparator { get; } = showSeparator;
    public IRelayCommand ActivateCommand { get; } = new AsyncRelayCommand(activate);
}

sealed record FileClipboard(IReadOnlyList<DeviceFileEntry> Entries, bool IsCut, string SourceDir);

