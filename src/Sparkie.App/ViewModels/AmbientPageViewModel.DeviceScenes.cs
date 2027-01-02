using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Cloud;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;
using Sparkie.Core.Logging;

namespace Sparkie.App.ViewModels;

public enum DeviceSceneSourceFilter
{
    All,
    BuiltIn,
    Diy,
}

public sealed partial class DeviceSceneCategoryChipViewModel : ObservableObject
{
    private readonly Action<string> _select;

    public DeviceSceneCategoryChipViewModel(string name, Action<string> select, bool isSelected = false)
    {
        Name = name;
        _select = select;
        IsSelected = isSelected;
    }

    public string Name { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Select() => _select(Name);
}

public sealed partial class DeviceSceneItemViewModel : ObservableObject
{
    private readonly Func<DeviceSceneItemViewModel, Task> _selectAsync;

    public DeviceSceneItemViewModel(GoveeDeviceScene model, Func<DeviceSceneItemViewModel, Task> selectAsync)
    {
        Model = model;
        _selectAsync = selectAsync;
        AccentStripeBrush = BuildAccentStripeBrush(model);
    }

    public GoveeDeviceScene Model { get; }

    public string Key => Model.Key;

    public string MatchKey => Model.MatchKey;

    public string Name => Model.Name;

    public string Category => Model.Category;

    public GoveeDeviceSceneKind Kind => Model.Kind;

    public bool IsDiy => Model.Kind == GoveeDeviceSceneKind.Diy;

    public string SourceBadgeText => IsDiy ? "DIY" : "Built-in";

    public IBrush AccentStripeBrush { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [RelayCommand]
    private Task SelectAsync() => _selectAsync(this);

    private static LinearGradientBrush BuildAccentStripeBrush(GoveeDeviceScene scene)
    {
        var (c0, c1, c2) = PickPalette(scene);
        var stops = new GradientStops
        {
            new Avalonia.Media.GradientStop(c0, 0.0),
            new Avalonia.Media.GradientStop(c1, 0.5),
            new Avalonia.Media.GradientStop(c2, 1.0),
        };
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = stops,
        };
    }

    private static (Color C0, Color C1, Color C2) PickPalette(GoveeDeviceScene scene)
    {
        var lower = (scene.Name ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("sunset", StringComparison.Ordinal) || lower.Contains("sunrise", StringComparison.Ordinal))
        {
            return (Color.Parse("#F59E0B"), Color.Parse("#FFC640"), Color.Parse("#FF6B6B"));
        }

        if (lower.Contains("aurora", StringComparison.Ordinal))
        {
            return (Color.Parse("#1ABDFF"), Color.Parse("#8FD5FF"), Color.Parse("#FFC174"));
        }

        if (lower.Contains("fire", StringComparison.Ordinal) || lower.Contains("ember", StringComparison.Ordinal) || lower.Contains("candle", StringComparison.Ordinal))
        {
            return (Color.Parse("#93000A"), Color.Parse("#F59E0B"), Color.Parse("#FFC640"));
        }

        if (lower.Contains("ocean", StringComparison.Ordinal) || lower.Contains("wave", StringComparison.Ordinal) || lower.Contains("sea", StringComparison.Ordinal))
        {
            return (Color.Parse("#004966"), Color.Parse("#1ABDFF"), Color.Parse("#C5E7FF"));
        }

        if (lower.Contains("forest", StringComparison.Ordinal) || lower.Contains("breeze", StringComparison.Ordinal) || lower.Contains("leaf", StringComparison.Ordinal))
        {
            return (Color.Parse("#34D399"), Color.Parse("#E3AA00"), Color.Parse("#FFB95F"));
        }

        if (lower.Contains("neon", StringComparison.Ordinal) || lower.Contains("cyber", StringComparison.Ordinal) || lower.Contains("disco", StringComparison.Ordinal))
        {
            return (Color.Parse("#FF6B6B"), Color.Parse("#1ABDFF"), Color.Parse("#FFC640"));
        }

        if (scene.Kind == GoveeDeviceSceneKind.Diy)
        {
            return (Color.Parse("#1ABDFF"), Color.Parse("#F59E0B"), Color.Parse("#FFC640"));
        }

        return (scene.Category ?? string.Empty).ToLowerInvariant() switch
        {
            "nature" => (Color.Parse("#1ABDFF"), Color.Parse("#4ADE80"), Color.Parse("#FFC174")),
            "festival" => (Color.Parse("#FF6B6B"), Color.Parse("#A78BFA"), Color.Parse("#FFC640")),
            "life" => (Color.Parse("#FFB95F"), Color.Parse("#F59E0B"), Color.Parse("#855300")),
            _ => (Color.Parse("#F59E0B"), Color.Parse("#FFC640"), Color.Parse("#8FD5FF")),
        };
    }
}

public sealed partial class AmbientPageViewModel
{
    private const int MaxConcurrentDeviceSceneFetches = 4;

    private static readonly string[] DefaultDeviceSceneCategories = ["All", "Nature", "Mood", "Festival", "Life"];

    private readonly List<DeviceSceneItemViewModel> _allDeviceScenes = [];
    private readonly Dictionary<string, Dictionary<string, GoveeDeviceScene>> _deviceSceneLookup = new(StringComparer.OrdinalIgnoreCase);
    private string _deviceSceneSearchQuery = string.Empty;
    private DeviceSceneSourceFilter _deviceSceneSourceFilter = DeviceSceneSourceFilter.All;
    private string _selectedDeviceSceneCategory = "All";
    private string _deviceSceneApiKeyInput = string.Empty;
    private bool _isDeviceSceneApiKeyEditorOpen;
    private bool _isLoadingDeviceScenes;
    private bool _isLaunchingDeviceScene;
    private bool _isTestingDeviceSceneApiKey;
    private string _deviceSceneError = string.Empty;
    private GoveeCloudErrorKind _deviceSceneErrorKind = GoveeCloudErrorKind.None;
    private string _deviceSceneApiKeyStatus = string.Empty;
    private bool _isDeviceSceneApiKeyStatusError;
    private string _unsupportedDeviceSceneTargetsText = string.Empty;
    private bool _hasCompatibleDeviceSceneTargets;
    private int _deviceSceneLoadVersion;
    private CancellationTokenSource? _deviceSceneLoadCts;
    private int _activeDeviceSceneLaunches;

    /// <summary>The scene each light was last told to play while lighting is on, by light ID.</summary>
    private readonly Dictionary<string, string> _startedDeviceScenes = new(StringComparer.Ordinal);

    public ObservableCollection<DeviceSceneItemViewModel> FilteredDeviceScenes { get; } = [];

    public ObservableCollection<DeviceSceneCategoryChipViewModel> DeviceSceneCategories { get; } = [];

    public bool IsDeviceSceneMode
    {
        get => _activeAmbientTab == LightingMode.DeviceScene;
        set
        {
            if (value)
            {
                SetTab(LightingMode.DeviceScene);
            }
        }
    }

    public bool HasGoveeApiKey => _main.Host.GoveeApiKey is not null;

    public bool ShowDeviceSceneApiKeySetup => !HasGoveeApiKey || _isDeviceSceneApiKeyEditorOpen;

    public bool ShowDeviceSceneBrowser => HasGoveeApiKey;

    public string DeviceSceneApiKeyButtonText => HasGoveeApiKey ? "API key connected" : "Connect API key";

    public string DeviceSceneApiKeyInput
    {
        get => _deviceSceneApiKeyInput;
        set
        {
            if (SetProperty(ref _deviceSceneApiKeyInput, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(CanSaveDeviceSceneApiKey));
                OnPropertyChanged(nameof(CanTestDeviceSceneApiKey));
                SaveDeviceSceneApiKeyCommand.NotifyCanExecuteChanged();
                TestDeviceSceneApiKeyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanSaveDeviceSceneApiKey => !_isTestingDeviceSceneApiKey && !string.IsNullOrWhiteSpace(_deviceSceneApiKeyInput);

    public bool CanTestDeviceSceneApiKey => !_isTestingDeviceSceneApiKey && (!string.IsNullOrWhiteSpace(_deviceSceneApiKeyInput) || HasGoveeApiKey);

    public bool IsTestingDeviceSceneApiKey
    {
        get => _isTestingDeviceSceneApiKey;
        private set
        {
            if (SetProperty(ref _isTestingDeviceSceneApiKey, value))
            {
                OnPropertyChanged(nameof(CanSaveDeviceSceneApiKey));
                OnPropertyChanged(nameof(CanTestDeviceSceneApiKey));
                SaveDeviceSceneApiKeyCommand.NotifyCanExecuteChanged();
                TestDeviceSceneApiKeyCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string DeviceSceneApiKeyStatus
    {
        get => _deviceSceneApiKeyStatus;
        private set
        {
            if (SetProperty(ref _deviceSceneApiKeyStatus, value))
            {
                OnPropertyChanged(nameof(HasDeviceSceneApiKeyStatus));
            }
        }
    }

    public bool HasDeviceSceneApiKeyStatus => !string.IsNullOrEmpty(_deviceSceneApiKeyStatus);

    public bool IsDeviceSceneApiKeyStatusError
    {
        get => _isDeviceSceneApiKeyStatusError;
        private set => SetProperty(ref _isDeviceSceneApiKeyStatusError, value);
    }

    public bool IsLoadingDeviceScenes
    {
        get => _isLoadingDeviceScenes;
        private set
        {
            if (SetProperty(ref _isLoadingDeviceScenes, value))
            {
                OnPropertyChanged(nameof(CanRefreshDeviceScenes));
                OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
                RefreshDeviceScenesCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsLaunchingDeviceScene
    {
        get => _isLaunchingDeviceScene;
        private set => SetProperty(ref _isLaunchingDeviceScene, value);
    }

    public bool CanRefreshDeviceScenes => HasGoveeApiKey && !IsLoadingDeviceScenes && _hasCompatibleDeviceSceneTargets;

    public string DeviceSceneError
    {
        get => _deviceSceneError;
        private set
        {
            if (SetProperty(ref _deviceSceneError, value))
            {
                OnPropertyChanged(nameof(HasDeviceSceneError));
                OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
            }
        }
    }

    public bool HasDeviceSceneError => !string.IsNullOrEmpty(_deviceSceneError);

    public bool ShowDeviceSceneUpdateKeyAction =>
        HasDeviceSceneError && _deviceSceneErrorKind is (GoveeCloudErrorKind.Unauthorized or GoveeCloudErrorKind.InvalidKey);

    public bool HasUnsupportedDeviceSceneTargets => !string.IsNullOrEmpty(_unsupportedDeviceSceneTargetsText);

    public string UnsupportedDeviceSceneTargetsText
    {
        get => _unsupportedDeviceSceneTargetsText;
        private set
        {
            if (SetProperty(ref _unsupportedDeviceSceneTargetsText, value))
            {
                OnPropertyChanged(nameof(HasUnsupportedDeviceSceneTargets));
            }
        }
    }

    public bool HasCompatibleDeviceSceneTargets
    {
        get => _hasCompatibleDeviceSceneTargets;
        private set
        {
            if (SetProperty(ref _hasCompatibleDeviceSceneTargets, value))
            {
                OnPropertyChanged(nameof(CanRefreshDeviceScenes));
                OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
                RefreshDeviceScenesCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool ShowDeviceSceneEmptyState =>
        HasGoveeApiKey && !IsLoadingDeviceScenes && !HasDeviceSceneError && FilteredDeviceScenes.Count == 0;

    public string DeviceSceneEmptyStateText
    {
        get
        {
            if (!_hasCompatibleDeviceSceneTargets)
            {
                return "No light here can play device scenes. They need a Govee light that is connected over Wi-Fi.";
            }

            if (_allDeviceScenes.Count == 0)
            {
                return "Govee lists no scenes that all of these lights have. Pick one light, or select Refresh to check again.";
            }

            if (_deviceSceneSourceFilter == DeviceSceneSourceFilter.Diy)
            {
                return "No saved DIY modes match your current filter. Create DIY effects in the Govee Home app, then select Refresh.";
            }

            return "No scenes match your search or category filter.";
        }
    }

    public string DeviceSceneSearchQuery
    {
        get => _deviceSceneSearchQuery;
        set
        {
            if (SetProperty(ref _deviceSceneSearchQuery, value ?? string.Empty))
            {
                ApplyDeviceSceneFilters();
            }
        }
    }

    public bool IsDeviceSceneSourceAll
    {
        get => _deviceSceneSourceFilter == DeviceSceneSourceFilter.All;
        set
        {
            if (value)
            {
                SetDeviceSceneSourceFilter(DeviceSceneSourceFilter.All);
            }
        }
    }

    public bool IsDeviceSceneSourceBuiltIn
    {
        get => _deviceSceneSourceFilter == DeviceSceneSourceFilter.BuiltIn;
        set
        {
            if (value)
            {
                SetDeviceSceneSourceFilter(DeviceSceneSourceFilter.BuiltIn);
            }
        }
    }

    public bool IsDeviceSceneSourceDiy
    {
        get => _deviceSceneSourceFilter == DeviceSceneSourceFilter.Diy;
        set
        {
            if (value)
            {
                SetDeviceSceneSourceFilter(DeviceSceneSourceFilter.Diy);
            }
        }
    }

    /// <summary>Opens the Device scenes tab for one light.</summary>
    internal void ShowDeviceScenesFor(DeviceViewModel device)
    {
        // The target first: selecting one opens the tab of the mode it shows now.
        SelectedTarget = Targets.FirstOrDefault(t => ReferenceEquals(t.Device, device)) ?? SelectedTarget;
        IsDeviceSceneMode = true;
    }

    private void InitializeDeviceScenesMode()
    {
        RebuildDeviceSceneCategories();
        EvaluateDeviceSceneTargets();
    }

    internal void OnGoveeApiKeyChanged(bool reloadDeviceScenes = true)
    {
        if (!HasGoveeApiKey)
        {
            CancelActiveDeviceSceneLoad();
            _isDeviceSceneApiKeyEditorOpen = false;
            _allDeviceScenes.Clear();
            _deviceSceneLookup.Clear();
            FilteredDeviceScenes.Clear();
            _deviceSceneLoadVersion++;
            IsLoadingDeviceScenes = false;
            SetDeviceSceneError(string.Empty);
        }

        OnPropertyChanged(nameof(HasGoveeApiKey));
        OnPropertyChanged(nameof(ShowDeviceSceneApiKeySetup));
        OnPropertyChanged(nameof(ShowDeviceSceneBrowser));
        OnPropertyChanged(nameof(DeviceSceneApiKeyButtonText));
        OnPropertyChanged(nameof(CanRefreshDeviceScenes));
        OnPropertyChanged(nameof(CanTestDeviceSceneApiKey));
        OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
        OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
        OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
        RefreshDeviceScenesCommand.NotifyCanExecuteChanged();
        TestDeviceSceneApiKeyCommand.NotifyCanExecuteChanged();

        if (reloadDeviceScenes && HasGoveeApiKey && IsDeviceSceneMode)
        {
            _ = EnsureDeviceScenesLoadedAsync(forceRefresh: false);
        }
    }

    private void NotifyDeviceScenePropertiesChanged()
    {
        if (!IsDeviceSceneMode)
        {
            // The status refreshes several times a second while syncing; opening the tab brings this up to date.
            return;
        }

        EvaluateDeviceSceneTargets();
        RefreshDeviceSceneSelections();
        OnPropertyChanged(nameof(HasGoveeApiKey));
        OnPropertyChanged(nameof(ShowDeviceSceneApiKeySetup));
        OnPropertyChanged(nameof(ShowDeviceSceneBrowser));
        OnPropertyChanged(nameof(DeviceSceneApiKeyButtonText));
        OnPropertyChanged(nameof(CanRefreshDeviceScenes));
        OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
        OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
    }

    private void SetDeviceSceneSourceFilter(DeviceSceneSourceFilter filter)
    {
        if (_deviceSceneSourceFilter == filter)
        {
            return;
        }

        _deviceSceneSourceFilter = filter;
        OnPropertyChanged(nameof(IsDeviceSceneSourceAll));
        OnPropertyChanged(nameof(IsDeviceSceneSourceBuiltIn));
        OnPropertyChanged(nameof(IsDeviceSceneSourceDiy));
        ApplyDeviceSceneFilters();
    }

    private void SelectDeviceSceneCategory(string category)
    {
        if (string.Equals(_selectedDeviceSceneCategory, category, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedDeviceSceneCategory = category;
        foreach (var chip in DeviceSceneCategories)
        {
            chip.IsSelected = string.Equals(chip.Name, category, StringComparison.OrdinalIgnoreCase);
        }

        ApplyDeviceSceneFilters();
    }

    [RelayCommand]
    private void ToggleDeviceSceneApiKeyEditor()
    {
        _isDeviceSceneApiKeyEditorOpen = !_isDeviceSceneApiKeyEditorOpen;
        DeviceSceneApiKeyStatus = string.Empty;
        IsDeviceSceneApiKeyStatusError = false;
        OnPropertyChanged(nameof(ShowDeviceSceneApiKeySetup));
    }

    [RelayCommand]
    private void OpenDeviceSceneApiKeyEditor()
    {
        _isDeviceSceneApiKeyEditorOpen = true;
        OnPropertyChanged(nameof(ShowDeviceSceneApiKeySetup));
    }

    [RelayCommand(CanExecute = nameof(CanSaveDeviceSceneApiKey))]
    private async Task SaveDeviceSceneApiKeyAsync()
    {
        var key = DeviceSceneApiKeyInput.Trim();
        if (key.Length == 0)
        {
            return;
        }

        IsTestingDeviceSceneApiKey = true;
        IsDeviceSceneApiKeyStatusError = false;
        DeviceSceneApiKeyStatus = "Verifying API key with Govee...";
        try
        {
            var names = await _main.Host.Cloud.GetNamesAsync(key);
            _main.Host.SaveGoveeApiKey(key);
            _main.ApplyGoveeNames(names);
            DeviceSceneApiKeyInput = string.Empty;
            _isDeviceSceneApiKeyEditorOpen = false;
            DeviceSceneApiKeyStatus = string.Empty;
            IsDeviceSceneApiKeyStatusError = false;
            SetDeviceSceneError(string.Empty);
            _main.NotifyGoveeApiKeyChanged(reloadDeviceScenes: false);
            await EnsureDeviceScenesLoadedAsync(forceRefresh: true);
        }
        catch (GoveeCloudException ex)
        {
            IsDeviceSceneApiKeyStatusError = true;
            DeviceSceneApiKeyStatus = ex.Message;
        }
        finally
        {
            IsTestingDeviceSceneApiKey = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTestDeviceSceneApiKey))]
    private async Task TestDeviceSceneApiKeyAsync()
    {
        var key = !string.IsNullOrWhiteSpace(DeviceSceneApiKeyInput)
            ? DeviceSceneApiKeyInput.Trim()
            : _main.Host.GoveeApiKey ?? string.Empty;
        if (key.Length == 0)
        {
            return;
        }

        IsTestingDeviceSceneApiKey = true;
        IsDeviceSceneApiKeyStatusError = false;
        DeviceSceneApiKeyStatus = "Testing Govee API key...";
        try
        {
            var names = await _main.Host.Cloud.GetNamesAsync(key);
            IsDeviceSceneApiKeyStatusError = false;
            DeviceSceneApiKeyStatus = names.Count switch
            {
                0 => "API key accepted by Govee.",
                1 => "API key verified (1 Wi-Fi light found on account).",
                var n => $"API key verified ({n} Wi-Fi lights found on account).",
            };
        }
        catch (GoveeCloudException ex)
        {
            IsDeviceSceneApiKeyStatusError = true;
            DeviceSceneApiKeyStatus = ex.Message;
        }
        finally
        {
            IsTestingDeviceSceneApiKey = false;
        }
    }

    [RelayCommand]
    private void ClearDeviceSceneApiKey()
    {
        _main.Host.ClearGoveeApiKey();
        DeviceSceneApiKeyInput = string.Empty;
        DeviceSceneApiKeyStatus = string.Empty;
        IsDeviceSceneApiKeyStatusError = false;
        _isDeviceSceneApiKeyEditorOpen = false;
        _main.NotifyGoveeApiKeyChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRefreshDeviceScenes))]
    private Task RefreshDeviceScenesAsync() => EnsureDeviceScenesLoadedAsync(forceRefresh: true);

    private (List<DeviceViewModel> Compatible, List<string> UnsupportedReasons) ResolveDeviceSceneTargets()
    {
        List<DeviceViewModel> candidates;
        if (_selectedTarget.Device is { } single)
        {
            candidates = [single];
        }
        else if (_selectedTarget.IsRoom)
        {
            var active = GetActiveSelectedRoomDevices();
            candidates = active.Count > 0 ? active : GetSelectedRoomDevices();
        }
        else
        {
            candidates = GetActiveAllLightsDevices();
        }

        var compatible = new List<DeviceViewModel>();
        var unsupported = new List<string>();
        foreach (var device in candidates)
        {
            if (device.Model.Transport == TransportKind.Ble)
            {
                unsupported.Add($"{device.Title} (Bluetooth)");
            }
            else if (!device.CanPlayDeviceScenes)
            {
                unsupported.Add($"{device.Title} (model or device ID unknown)");
            }
            else if (_selectedTarget.IsAllLights && device.HasLightingOverride)
            {
                // As with every other ambient mode, All lights leaves a light's own setting alone.
                unsupported.Add($"{device.Title} (has its own setting)");
            }
            else
            {
                compatible.Add(device);
            }
        }

        return (compatible, unsupported);
    }

    private void EvaluateDeviceSceneTargets()
    {
        var (compatible, unsupported) = ResolveDeviceSceneTargets();
        HasCompatibleDeviceSceneTargets = compatible.Count > 0;
        if (unsupported.Count == 0)
        {
            UnsupportedDeviceSceneTargetsText = string.Empty;
        }
        else if (compatible.Count == 0)
        {
            UnsupportedDeviceSceneTargetsText = $"Device scenes can't be used here: {string.Join(", ", unsupported)}.";
        }
        else
        {
            UnsupportedDeviceSceneTargetsText = $"Showing scenes for {compatible.Count} {(compatible.Count == 1 ? "light" : "lights")}. These stay as they are: {string.Join(", ", unsupported)}.";
        }

        OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
    }

    private void CancelActiveDeviceSceneLoad()
    {
        var previous = _deviceSceneLoadCts;
        _deviceSceneLoadCts = null;
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    internal async Task EnsureDeviceScenesLoadedAsync(bool forceRefresh)
    {
        // Whatever an earlier load is still fetching was for another selection or key.
        CancelActiveDeviceSceneLoad();
        var loadVersion = ++_deviceSceneLoadVersion;
        EvaluateDeviceSceneTargets();
        SetDeviceSceneError(string.Empty);
        var apiKey = _main.Host.GoveeApiKey;
        var (compatible, _) = ResolveDeviceSceneTargets();
        if (!forceRefresh || apiKey is null || compatible.Count == 0)
        {
            _allDeviceScenes.Clear();
            _deviceSceneLookup.Clear();
            ApplyDeviceSceneFilters();
        }

        if (apiKey is null || compatible.Count == 0)
        {
            IsLoadingDeviceScenes = false;
            return;
        }

        var loadCts = new CancellationTokenSource();
        _deviceSceneLoadCts = loadCts;
        var loadToken = loadCts.Token;

        IsLoadingDeviceScenes = true;
        try
        {
            var results = new IReadOnlyList<GoveeDeviceScene>?[compatible.Count];
            var toFetch = new List<(int Index, string Sku, string LanDeviceId)>();
            for (var i = 0; i < compatible.Count; i++)
            {
                var device = compatible[i];
                var sku = device.Model.Sku;
                var lanDeviceId = device.Model.LanDeviceId;
                if (!forceRefresh && _main.Host.SceneCache.TryGet(sku, lanDeviceId, out var cached))
                {
                    results[i] = cached.Scenes;
                }
                else
                {
                    toFetch.Add((i, sku, lanDeviceId));
                }
            }

            if (toFetch.Count > 0)
            {
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(loadToken);
                using var throttle = new SemaphoreSlim(MaxConcurrentDeviceSceneFetches, MaxConcurrentDeviceSceneFetches);
                GoveeCloudException? fatalError = null;
                Exception? firstError = null;

                var tasks = new Task[toFetch.Count];
                for (var t = 0; t < toFetch.Count; t++)
                {
                    var item = toFetch[t];
                    tasks[t] = FetchDeviceScenesForLightAsync(
                        apiKey,
                        item.Sku,
                        item.LanDeviceId,
                        item.Index,
                        results,
                        throttle,
                        batchCts,
                        ex => Interlocked.CompareExchange(ref fatalError, ex, null),
                        ex => Interlocked.CompareExchange(ref firstError, ex, null));
                }

                await Task.WhenAll(tasks);

                if (loadToken.IsCancellationRequested || loadVersion != _deviceSceneLoadVersion)
                {
                    return;
                }

                var fetchedEntries = new List<(string Sku, string DeviceId, IReadOnlyList<GoveeDeviceScene> Scenes)>(toFetch.Count);
                foreach (var item in toFetch)
                {
                    if (results[item.Index] is { } scenes)
                    {
                        fetchedEntries.Add((item.Sku, item.LanDeviceId, scenes));
                    }
                }

                if (fetchedEntries.Count > 0)
                {
                    _main.Host.SceneCache.SetRange(fetchedEntries);
                }

                var errorToThrow = fatalError ?? firstError;
                if (errorToThrow is not null)
                {
                    ExceptionDispatchInfo.Throw(errorToThrow);
                }
            }

            if (loadToken.IsCancellationRequested || loadVersion != _deviceSceneLoadVersion)
            {
                return;
            }

            var perDeviceScenes = new List<(DeviceViewModel Device, IReadOnlyList<GoveeDeviceScene> Scenes)>(compatible.Count);
            for (var i = 0; i < compatible.Count; i++)
            {
                perDeviceScenes.Add((compatible[i], results[i]!));
            }

            BuildCommonDeviceSceneCatalog(perDeviceScenes);
            RebuildDeviceSceneCategories();
            ApplyDeviceSceneFilters();
            RefreshDeviceSceneSelections();
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested)
        {
            // Superseded by a newer target, refresh, or cleared API key.
        }
        catch (GoveeCloudException ex)
        {
            if (loadVersion != _deviceSceneLoadVersion)
            {
                return;
            }

            SetDeviceSceneError(ex.Message, ex.ErrorKind);
        }
        catch (Exception ex)
        {
            // Nobody awaits a load started by opening the tab.
            _main.Host.Log.Warn("Govee", "Couldn't load device scenes", ex);
            if (loadVersion == _deviceSceneLoadVersion)
            {
                SetDeviceSceneError($"Couldn't load device scenes: {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_deviceSceneLoadCts, loadCts))
            {
                _deviceSceneLoadCts = null;
                loadCts.Dispose();
            }

            if (loadVersion == _deviceSceneLoadVersion)
            {
                IsLoadingDeviceScenes = false;
                OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
            }
        }
    }

    private async Task FetchDeviceScenesForLightAsync(
        string apiKey,
        string sku,
        string lanDeviceId,
        int index,
        IReadOnlyList<GoveeDeviceScene>?[] results,
        SemaphoreSlim throttle,
        CancellationTokenSource batchCts,
        Action<GoveeCloudException> recordFatalError,
        Action<Exception> recordError)
    {
        var token = batchCts.Token;
        var acquired = false;
        try
        {
            await throttle.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var scenes = await _main.Host.Cloud
                .GetAllDeviceScenesAsync(apiKey, sku, lanDeviceId, token)
                .ConfigureAwait(false);
            results[index] = scenes;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancelled either because the load was superseded or because a sibling hit a fatal error.
        }
        catch (GoveeCloudException ex)
        {
            recordError(ex);
            if (ex.ErrorKind is GoveeCloudErrorKind.RateLimited or GoveeCloudErrorKind.Unauthorized)
            {
                recordFatalError(ex);
                await batchCts.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            recordError(ex);
        }
        finally
        {
            if (acquired)
            {
                throttle.Release();
            }
        }
    }

    private void BuildCommonDeviceSceneCatalog(List<(DeviceViewModel Device, IReadOnlyList<GoveeDeviceScene> Scenes)> perDeviceScenes)
    {
        _allDeviceScenes.Clear();
        _deviceSceneLookup.Clear();
        if (perDeviceScenes.Count == 0)
        {
            return;
        }

        // Index each device's scenes by MatchKey (Kind + Name) so rooms with mixed SKUs still intersect cleanly.
        var deviceMaps = new List<(DeviceViewModel Device, Dictionary<string, GoveeDeviceScene> Map)>(perDeviceScenes.Count);
        foreach (var (device, scenes) in perDeviceScenes)
        {
            var map = new Dictionary<string, GoveeDeviceScene>(StringComparer.OrdinalIgnoreCase);
            foreach (var scene in scenes)
            {
                map.TryAdd(scene.MatchKey, scene);
            }

            deviceMaps.Add((device, map));
        }

        var firstScenes = perDeviceScenes[0].Scenes;
        var addedMatchKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in firstScenes)
        {
            if (!addedMatchKeys.Add(candidate.MatchKey))
            {
                continue;
            }

            var inAll = true;
            for (var i = 1; i < deviceMaps.Count; i++)
            {
                if (!deviceMaps[i].Map.ContainsKey(candidate.MatchKey))
                {
                    inAll = false;
                    break;
                }
            }

            if (!inAll)
            {
                continue;
            }

            var perDeviceForKey = new Dictionary<string, GoveeDeviceScene>(StringComparer.OrdinalIgnoreCase);
            foreach (var (device, map) in deviceMaps)
            {
                perDeviceForKey[device.Id] = map[candidate.MatchKey];
            }

            _deviceSceneLookup[candidate.MatchKey] = perDeviceForKey;
            _allDeviceScenes.Add(new DeviceSceneItemViewModel(candidate, SelectDeviceSceneAsync));
        }
    }

    private void RebuildDeviceSceneCategories()
    {
        var categories = new List<string>(DefaultDeviceSceneCategories);
        foreach (var scene in _allDeviceScenes)
        {
            if (!string.IsNullOrWhiteSpace(scene.Category) &&
                !categories.Any(c => string.Equals(c, scene.Category, StringComparison.OrdinalIgnoreCase)))
            {
                categories.Add(scene.Category);
            }
        }

        if (!categories.Any(c => string.Equals(c, _selectedDeviceSceneCategory, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedDeviceSceneCategory = "All";
        }

        DeviceSceneCategories.Clear();
        foreach (var category in categories)
        {
            DeviceSceneCategories.Add(new DeviceSceneCategoryChipViewModel(
                category,
                SelectDeviceSceneCategory,
                string.Equals(category, _selectedDeviceSceneCategory, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ApplyDeviceSceneFilters()
    {
        var query = _deviceSceneSearchQuery.Trim();
        FilteredDeviceScenes.Clear();

        foreach (var item in _allDeviceScenes)
        {
            if (_deviceSceneSourceFilter == DeviceSceneSourceFilter.BuiltIn && item.IsDiy)
            {
                continue;
            }

            if (_deviceSceneSourceFilter == DeviceSceneSourceFilter.Diy && !item.IsDiy)
            {
                continue;
            }

            if (!string.Equals(_selectedDeviceSceneCategory, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Category, _selectedDeviceSceneCategory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (query.Length > 0 &&
                !item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Category.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.SourceBadgeText.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredDeviceScenes.Add(item);
        }

        OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
        OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
    }

    private void RefreshDeviceSceneSelections()
    {
        var target = TargetLighting;
        var activeSelection = target.Mode == LightingMode.DeviceScene ? target.DeviceScene : null;
        foreach (var item in _allDeviceScenes)
        {
            item.IsSelected = activeSelection is { HasSelection: true } &&
                string.Equals(item.MatchKey, activeSelection.ToScene().MatchKey, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SetDeviceSceneError(string message, GoveeCloudErrorKind kind = GoveeCloudErrorKind.None)
    {
        _deviceSceneErrorKind = kind;
        DeviceSceneError = message;
        OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
    }

    /// <summary>
    /// The scene that turning the Device scenes tab on means: the last one picked for the target. False (with a hint)
    /// when none was picked yet; true with null on every other tab.
    /// </summary>
    private bool TryGetActivationScene(out DeviceSceneSelection? scene)
    {
        scene = null;
        if (_activeAmbientTab != LightingMode.DeviceScene)
        {
            return true;
        }

        scene = TargetLighting.DeviceScene;
        if (scene is { HasSelection: true })
        {
            return true;
        }

        scene = null;
        SetDeviceSceneError("Pick a scene below to start it.");
        return false;
    }

    /// <summary>Lets Sparkie start the light's scene again, e.g. after the light was powered off.</summary>
    internal void ForgetDeviceScene(DeviceViewModel device) => _startedDeviceScenes.Remove(device.Id);

    /// <summary>
    /// Starts the scenes of lights that should play one but weren't told to yet: after Undo or Reset, when a light is
    /// turned back on, and (<paramref name="restart"/>) for every such light when lighting starts. Sparkie sends these
    /// lights no colours, so nothing else would change them.
    /// </summary>
    internal void ReconcileDeviceScenes(bool restart = false)
    {
        if (!_main.IsSyncing)
        {
            return;
        }

        if (restart)
        {
            _startedDeviceScenes.Clear();
        }

        List<DeviceSceneLaunch>? launches = null;
        foreach (var device in _main.Devices)
        {
            var lighting = device.EffectiveLighting;
            if (lighting.Mode != LightingMode.DeviceScene || !device.Enabled || device.IsSessionPoweredOff || !device.HasAddress)
            {
                _startedDeviceScenes.Remove(device.Id);
                continue;
            }

            if (!device.CanPlayDeviceScenes || lighting.DeviceScene is not { HasSelection: true } selection)
            {
                continue;
            }

            var scene = SceneForDevice(device, selection.ToScene());
            if (!_startedDeviceScenes.TryGetValue(device.Id, out var started) || started != scene.Key)
            {
                (launches ??= []).Add(new DeviceSceneLaunch(device, scene));
            }
        }

        if (launches is not null)
        {
            _ = LaunchDeviceScenesAsync(launches);
        }
    }

    /// <summary>The light's own version of a scene: models number the same scene differently.</summary>
    private GoveeDeviceScene SceneForDevice(DeviceViewModel device, GoveeDeviceScene scene) =>
        _main.Host.SceneCache.TryGet(device.Model.Sku, device.Model.LanDeviceId, out var catalog)
            ? catalog.Scenes.Find(s => s.Key == scene.Key && s.MatchKey == scene.MatchKey)
                ?? catalog.Scenes.Find(s => s.MatchKey == scene.MatchKey)
                ?? scene
            : scene;

    /// <summary>
    /// Takes the lights out of Sparkie's stream, waits until they left streaming mode, then asks Govee to start their
    /// scenes. Returns how many started; problems are shown in <see cref="DeviceSceneError"/>.
    /// </summary>
    private async Task<int> LaunchDeviceScenesAsync(IReadOnlyList<DeviceSceneLaunch> launches)
    {
        foreach (var launch in launches)
        {
            // Noted first, so a failed start isn't tried again and again by itself.
            _startedDeviceScenes[launch.Device.Id] = launch.Scene.Key;
        }

        _activeDeviceSceneLaunches++;
        IsLaunchingDeviceScene = true;
        SetDeviceSceneError(string.Empty);
        var started = 0;
        var failed = new List<string>();
        GoveeCloudException? problem = null;
        try
        {
            if (_main.Host.GoveeApiKey is not { } apiKey)
            {
                SetDeviceSceneError("Connect your Govee API key to start this scene.", GoveeCloudErrorKind.InvalidKey);
                return 0;
            }

            if (_main.IsSyncing)
            {
                await _main.Host.Engine.UpdateConfigAndReleaseAsync(
                    _main.BuildEngineConfigSnapshot(),
                    [.. launches.Select(l => l.Device.Id)]);
            }

            foreach (var (device, scene) in launches)
            {
                // Another mode may have been picked meanwhile.
                var lighting = device.EffectiveLighting;
                if (lighting.Mode != LightingMode.DeviceScene || lighting.DeviceScene?.ToScene().MatchKey != scene.MatchKey)
                {
                    continue;
                }

                if (problem?.ErrorKind is GoveeCloudErrorKind.Unauthorized or GoveeCloudErrorKind.InvalidKey or GoveeCloudErrorKind.RateLimited)
                {
                    failed.Add(device.Title);
                    continue;
                }

                try
                {
                    await _main.Host.Cloud.SetDeviceSceneAsync(apiKey, device.Model.Sku, device.Model.LanDeviceId, scene);
                    started++;
                }
                catch (GoveeCloudException ex)
                {
                    problem ??= ex;
                    failed.Add(device.Title);
                    _main.Host.Log.Warn("Govee", $"Couldn't start {scene.Name} on {device.Title}: {ex.Message}");
                }
            }

            if (problem is not null)
            {
                SetDeviceSceneError($"Couldn't start the scene on {string.Join(", ", failed)}. {problem.Message}", problem.ErrorKind);
            }
        }
        catch (Exception ex)
        {
            _main.Host.Log.Warn("Govee", "Couldn't start device scenes", ex);
            SetDeviceSceneError($"Couldn't start the scene: {ex.Message}");
        }
        finally
        {
            IsLaunchingDeviceScene = --_activeDeviceSceneLaunches > 0;
        }

        return started;
    }

    public async Task SelectDeviceSceneAsync(DeviceSceneItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsLaunchingDeviceScene)
        {
            return;
        }

        if (!HasGoveeApiKey)
        {
            OpenDeviceSceneApiKeyEditor();
            return;
        }

        var (compatible, _) = ResolveDeviceSceneTargets();
        if (compatible.Count == 0)
        {
            return;
        }

        var previousShared = _main.Host.Config.Lighting.Clone();
        var previousOverrides = _main.Devices.ToDictionary(d => d, d => d.Model.LightingOverride?.Clone());
        var selection = DeviceSceneSelection.FromScene(item.Model);
        ApplyDeviceSceneSelection(compatible, selection);
        foreach (var device in compatible.Where(d => d.IsSessionPoweredOff).ToList())
        {
            await _main.WakeLightAsync(device);
        }

        // Config first: the release below and every later engine update must agree that these lights aren't streamed to.
        var launches = compatible
            .Select(d => new DeviceSceneLaunch(
                d,
                _deviceSceneLookup.TryGetValue(item.MatchKey, out var scenes) && scenes.TryGetValue(d.Id, out var own)
                    ? own
                    : SceneForDevice(d, item.Model)))
            .ToList();
        var started = await LaunchDeviceScenesAsync(launches);

        if (started == 0 && compatible.TrueForAll(d => d.EffectiveLighting.Mode == LightingMode.DeviceScene && selection.Matches(d.EffectiveLighting.DeviceScene)))
        {
            // Nothing started: go back to what the lights were showing instead of leaving them without colours.
            _main.Host.Config.Lighting = previousShared;
            foreach (var (device, lightingOverride) in previousOverrides)
            {
                device.Model.LightingOverride = lightingOverride;
                device.NotifyLightingModeChanged();
            }
        }

        NotifyDeviceSceneApplied();
    }

    private void ApplyDeviceSceneSelection(List<DeviceViewModel> compatible, DeviceSceneSelection selection)
    {
        SetActiveAmbientTab(LightingMode.DeviceScene);
        var shared = _main.Host.Config.Lighting;
        if (_selectedTarget.IsAllLights)
        {
            // Lights that can't play the scene keep showing what they showed.
            foreach (var device in GetActiveAllLightsDevices())
            {
                if (!device.CanPlayDeviceScenes && !device.HasLightingOverride && shared.Mode != LightingMode.DeviceScene)
                {
                    device.Model.LightingOverride = shared.Clone();
                }
            }

            shared.Mode = LightingMode.DeviceScene;
            shared.DeviceScene = selection.Clone();
        }
        else
        {
            ClearOverrideUndoSnapshot();
            foreach (var device in compatible)
            {
                var lighting = device.Model.LightingOverride ??= shared.Clone();
                lighting.Mode = LightingMode.DeviceScene;
                lighting.DeviceScene = selection.Clone();
            }
        }

        NotifyDeviceSceneApplied();
    }

    private void NotifyDeviceSceneApplied()
    {
        // Saves, and brings the running engine in line shortly (see MainViewModel.OnApplyTick).
        _main.ConfigChanged();
        _main.RefreshLightingStatus();
        if (_main.IsSyncing)
        {
            _main.NotifySyncStateChanged();
        }

        NotifyState();
    }

    private readonly record struct DeviceSceneLaunch(DeviceViewModel Device, GoveeDeviceScene Scene);
}
