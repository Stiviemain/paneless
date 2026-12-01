using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Localization;
using Paneless.Core;

namespace Paneless.App.ViewModels;

/// <summary>First-run &amp; restartable setup guide explaining ADB/Wireless debugging across major Android versions.</summary>
public sealed partial class OnboardingViewModel : ObservableObject, IDisposable
{
    sealed record BrandGuide(string Title, string Subtitle, string Step1, string Step2, string Step3, string ExtraTip);

    static readonly BrandGuide[] Brands =
    [
        new(
            Loc.T("Pixel & Stock Android"),
            Loc.T("Android 11–16"),
            Loc.T("Open Settings › About phone and scroll to the bottom."),
            Loc.T("Tap Build number 7 times, then enter your lock screen PIN or pattern."),
            Loc.T("Go back to Settings › System › Developer options."),
            ""),
        new(
            Loc.T("Samsung Galaxy"),
            Loc.T("One UI 5–8 · Android 13–16"),
            Loc.T("Open Settings › About phone › Software information."),
            Loc.T("Tap Build number 7 times, then confirm with your PIN or pattern."),
            Loc.T("Go back to Settings and open Developer options at the very bottom."),
            ""),
        new(
            Loc.T("Xiaomi, Redmi & POCO"),
            Loc.T("HyperOS & MIUI"),
            Loc.T("Open Settings › About phone."),
            Loc.T("Tap OS version (HyperOS) or MIUI version 7 times until “You are now a developer!” appears."),
            Loc.T("Go to Settings › Additional settings › Developer options."),
            Loc.T("Tip: On Xiaomi, also turn on “USB debugging (Security settings)” in Developer options so mouse clicks and keyboard input work.")),
        new(
            Loc.T("OnePlus, OPPO & Realme"),
            Loc.T("OxygenOS · ColorOS · Realme UI"),
            Loc.T("Open Settings › About device › Version."),
            Loc.T("Tap Version number (or Build number) 7 times and enter your lock screen PIN."),
            Loc.T("Go to Settings › System settings (or Additional settings) › Developer options."),
            Loc.T("Tip: If taps or app installs are blocked, enable “Disable permission monitoring” near the bottom of Developer options.")),
        new(
            Loc.T("Wear OS watches"),
            Loc.T("Wear OS 3–5 · Android 11+"),
            Loc.T("Open Settings › System › About › Versions (Samsung Galaxy Watch: Settings › About watch › Software info)."),
            Loc.T("Tap Build number (or Software version) 7 times to unlock Developer options."),
            Loc.T("Open Settings › Developer options and enable ADB debugging and Wireless debugging (or Debug over Wi-Fi)."),
            Loc.T("Tip: Keep the watch on the same Wi-Fi network as this PC while pairing.")),
    ];

    readonly AppServices _services;
    readonly MainViewModel _main;

    public OnboardingViewModel(AppServices services, MainViewModel main, int initialStep = 0)
    {
        _services = services;
        _main = main;
        Step = Math.Clamp(initialStep, 0, 3);
        _main.DevicesChanged += OnDevicesChanged;
        RefreshDetectedDevices();
    }

    public Action? Close { get; set; }
    public Action? OpenPairDialog { get; set; }

    public bool CanPair => _services.Tools != null || _services.Demo;

    // ---------------------------------------------------------------- step navigation

    [ObservableProperty] public partial int Step { get; set; }
    public bool IsStep0 => Step == 0;
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public string StepCounterText => Loc.F("Step {0} of {1}", Step + 1, 4);
    public bool CanGoBack => Step > 0;
    public bool IsLastStep => Step == 3;
    public string PrimaryButtonText => IsLastStep ? Loc.T("Done") : Loc.T("Next");

    partial void OnStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep0));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(StepCounterText));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(PrimaryButtonText));
    }

    [RelayCommand]
    void GoToStep(string index)
    {
        if (int.TryParse(index, out var i)) Step = Math.Clamp(i, 0, 3);
    }

    [RelayCommand]
    void Back()
    {
        if (Step > 0) Step--;
    }

    [RelayCommand]
    void NextOrFinish()
    {
        if (Step < 3) Step++;
        else Close?.Invoke();
    }

    [RelayCommand]
    void Skip() => Close?.Invoke();

    [RelayCommand]
    void OpenPair()
    {
        Close?.Invoke();
        OpenPairDialog?.Invoke();
    }

    // ---------------------------------------------------------------- brand guide (step 1)

    [ObservableProperty] public partial int BrandIndex { get; set; }
    public bool IsPixel => BrandIndex == 0;
    public bool IsSamsung => BrandIndex == 1;
    public bool IsXiaomi => BrandIndex == 2;
    public bool IsOnePlus => BrandIndex == 3;
    public bool IsWearOs => BrandIndex == 4;

    BrandGuide CurrentBrand => Brands[Math.Clamp(BrandIndex, 0, Brands.Length - 1)];
    public string BrandTitle => CurrentBrand.Title;
    public string BrandSubtitle => CurrentBrand.Subtitle;
    public string BrandStep1 => CurrentBrand.Step1;
    public string BrandStep2 => CurrentBrand.Step2;
    public string BrandStep3 => CurrentBrand.Step3;
    public string BrandExtraTip => CurrentBrand.ExtraTip;
    public bool HasBrandExtraTip => !string.IsNullOrEmpty(BrandExtraTip);

    partial void OnBrandIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPixel));
        OnPropertyChanged(nameof(IsSamsung));
        OnPropertyChanged(nameof(IsXiaomi));
        OnPropertyChanged(nameof(IsOnePlus));
        OnPropertyChanged(nameof(IsWearOs));
        OnPropertyChanged(nameof(BrandTitle));
        OnPropertyChanged(nameof(BrandSubtitle));
        OnPropertyChanged(nameof(BrandStep1));
        OnPropertyChanged(nameof(BrandStep2));
        OnPropertyChanged(nameof(BrandStep3));
        OnPropertyChanged(nameof(BrandExtraTip));
        OnPropertyChanged(nameof(HasBrandExtraTip));
    }

    [RelayCommand]
    void SelectBrand(string index)
    {
        if (int.TryParse(index, out var i)) BrandIndex = Math.Clamp(i, 0, Brands.Length - 1);
    }

    // ---------------------------------------------------------------- live device detection (step 3)

    [ObservableProperty] public partial bool HasDetectedDevices { get; set; }
    [ObservableProperty] public partial string DetectedDeviceText { get; set; } = "";
    [ObservableProperty] public partial IBrush DetectedDeviceBrush { get; set; } = Theme.Dim;

    void OnDevicesChanged() => RefreshDetectedDevices();

    void RefreshDetectedDevices()
    {
        var readyCount = _main.NetworkRows.Count(r => r.CanMirror);
        if (readyCount > 0)
        {
            HasDetectedDevices = true;
            DetectedDeviceBrush = Theme.Green;
            DetectedDeviceText = Loc.Count(readyCount, "{0} device ready — you're all set!", "{0} devices ready — you're all set!");
            return;
        }

        if (_main.NetworkRows.Any(r => r.State == DeviceState.Unauthorized))
        {
            HasDetectedDevices = false;
            DetectedDeviceBrush = Theme.Amber;
            DetectedDeviceText = Loc.T("A device is plugged in, waiting for you to tap “Allow” on its screen.");
            return;
        }

        HasDetectedDevices = false;
        DetectedDeviceBrush = Theme.Dim;
        DetectedDeviceText = Loc.T("No device detected yet — plug one in via USB or pair over Wi-Fi below.");
    }

    public void Dispose() => _main.DevicesChanged -= OnDevicesChanged;
}
