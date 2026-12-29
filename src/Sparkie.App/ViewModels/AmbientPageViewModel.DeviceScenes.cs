using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sparkie.Core.Cloud;
using Sparkie.Core.Devices;
using Sparkie.Core.Lighting;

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

    public bool HasGoveeApiKey => !string.IsNullOrWhiteSpace(_main.Host.Secrets.Load(ISecretStore.GoveeApiKeyName));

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
        HasDeviceSceneError && _deviceSceneErrorKind is GoveeCloudErrorKind.Unauthorized or GoveeCloudErrorKind.InvalidKey;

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
                return "No compatible Wi-Fi Govee lights in this selection. Bluetooth-only lights do not support Govee OpenAPI v2 cloud scenes.";
            }

            if (_allDeviceScenes.Count == 0)
            {
                return "No native firmware scenes or DIY modes were returned for this selection. Click Refresh to check again.";
            }

            if (_deviceSceneSourceFilter == DeviceSceneSourceFilter.Diy)
            {
                return "No saved DIY modes match your current filter. Create DIY effects in the Govee Home app and click Refresh.";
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

    private void InitializeDeviceScenesMode()
    {
        RebuildDeviceSceneCategories();
        EvaluateDeviceSceneTargets();
    }

    internal void OnGoveeApiKeyChanged()
    {
        if (!HasGoveeApiKey)
        {
            _isDeviceSceneApiKeyEditorOpen = false;
            _allDeviceScenes.Clear();
            _deviceSceneLookup.Clear();
            FilteredDeviceScenes.Clear();
            DeviceSceneError = string.Empty;
            _deviceSceneErrorKind = GoveeCloudErrorKind.None;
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

        if (HasGoveeApiKey && IsDeviceSceneMode)
        {
            _ = EnsureDeviceScenesLoadedAsync(forceRefresh: false);
        }
    }

    private void NotifyDeviceScenePropertiesChanged()
    {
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
            _main.Host.Secrets.Save(ISecretStore.GoveeApiKeyName, key);
            _main.ApplyGoveeNames(names);
            DeviceSceneApiKeyInput = string.Empty;
            _isDeviceSceneApiKeyEditorOpen = false;
            DeviceSceneApiKeyStatus = string.Empty;
            IsDeviceSceneApiKeyStatusError = false;
            DeviceSceneError = string.Empty;
            _deviceSceneErrorKind = GoveeCloudErrorKind.None;
            OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
            _main.NotifyGoveeApiKeyChanged();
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
            : _main.Host.Secrets.Load(ISecretStore.GoveeApiKeyName) ?? string.Empty;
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
        _main.Host.Secrets.Delete(ISecretStore.GoveeApiKeyName);
        _main.Host.SceneCache.Clear();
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
        IEnumerable<DeviceViewModel> candidates;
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
            var enabled = _main.Devices.Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Address)).ToList();
            candidates = enabled.Count > 0 ? enabled : _main.Devices;
        }

        var compatible = new List<DeviceViewModel>();
        var unsupported = new List<string>();
        foreach (var device in candidates)
        {
            if (device.Model.Transport == TransportKind.Ble)
            {
                unsupported.Add($"{device.Title} (Bluetooth-only)");
                continue;
            }

            if (string.IsNullOrWhiteSpace(device.Model.LanDeviceId) || string.IsNullOrWhiteSpace(device.Model.Sku))
            {
                unsupported.Add($"{device.Title} (missing Govee model or device ID)");
                continue;
            }

            compatible.Add(device);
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
            UnsupportedDeviceSceneTargetsText = $"Cloud device scenes require Wi-Fi Govee lights with a model and device ID. Unsupported in selection: {string.Join(", ", unsupported)}.";
        }
        else
        {
            UnsupportedDeviceSceneTargetsText = $"Showing scenes common to {compatible.Count} compatible Wi-Fi {(compatible.Count == 1 ? "light" : "lights")}. Skipped: {string.Join(", ", unsupported)}.";
        }

        OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
    }

    internal async Task EnsureDeviceScenesLoadedAsync(bool forceRefresh)
    {
        EvaluateDeviceSceneTargets();
        var apiKey = _main.Host.Secrets.Load(ISecretStore.GoveeApiKeyName);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _allDeviceScenes.Clear();
            _deviceSceneLookup.Clear();
            FilteredDeviceScenes.Clear();
            OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
            return;
        }

        var (compatible, _) = ResolveDeviceSceneTargets();
        if (compatible.Count == 0)
        {
            _allDeviceScenes.Clear();
            _deviceSceneLookup.Clear();
            FilteredDeviceScenes.Clear();
            DeviceSceneError = string.Empty;
            _deviceSceneErrorKind = GoveeCloudErrorKind.None;
            OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
            OnPropertyChanged(nameof(ShowDeviceSceneEmptyState));
            OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
            return;
        }

        var loadVersion = Interlocked.Increment(ref _deviceSceneLoadVersion);
        IsLoadingDeviceScenes = true;
        DeviceSceneError = string.Empty;
        _deviceSceneErrorKind = GoveeCloudErrorKind.None;
        OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));

        try
        {
            var perDeviceScenes = new List<(DeviceViewModel Device, IReadOnlyList<GoveeDeviceScene> Scenes)>(compatible.Count);
            foreach (var device in compatible)
            {
                var sku = device.Model.Sku;
                var lanDeviceId = device.Model.LanDeviceId;
                IReadOnlyList<GoveeDeviceScene> scenes;
                if (!forceRefresh && _main.Host.SceneCache.TryGet(sku, lanDeviceId, out var cached))
                {
                    scenes = cached.Scenes;
                }
                else
                {
                    scenes = await _main.Host.Cloud.GetAllDeviceScenesAsync(apiKey, sku, lanDeviceId);
                    _main.Host.SceneCache.Set(sku, lanDeviceId, scenes);
                }

                perDeviceScenes.Add((device, scenes));
            }

            if (loadVersion != _deviceSceneLoadVersion)
            {
                return;
            }

            BuildCommonDeviceSceneCatalog(perDeviceScenes);
            RebuildDeviceSceneCategories();
            ApplyDeviceSceneFilters();
            RefreshDeviceSceneSelections();
        }
        catch (GoveeCloudException ex)
        {
            if (loadVersion != _deviceSceneLoadVersion)
            {
                return;
            }

            _deviceSceneErrorKind = ex.ErrorKind;
            DeviceSceneError = ex.Message;
            OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
        }
        finally
        {
            if (loadVersion == _deviceSceneLoadVersion)
            {
                IsLoadingDeviceScenes = false;
                OnPropertyChanged(nameof(DeviceSceneEmptyStateText));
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
                item.Kind == activeSelection.Kind &&
                (item.Model.Id == activeSelection.SceneId ||
                 string.Equals(item.Name, activeSelection.Name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public async Task SelectDeviceSceneAsync(DeviceSceneItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var apiKey = _main.Host.Secrets.Load(ISecretStore.GoveeApiKeyName);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _isDeviceSceneApiKeyEditorOpen = true;
            OnPropertyChanged(nameof(ShowDeviceSceneApiKeySetup));
            return;
        }

        var (compatible, _) = ResolveDeviceSceneTargets();
        if (compatible.Count == 0)
        {
            return;
        }

        IsLaunchingDeviceScene = true;
        DeviceSceneError = string.Empty;
        _deviceSceneErrorKind = GoveeCloudErrorKind.None;
        OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));

        try
        {
            _activeAmbientTab = LightingMode.DeviceScene;
            var selection = DeviceSceneSelection.FromScene(item.Model);

            var (lightings, affectedDevices) = GetOrCreateEditableTargets();
            var modeChanged = lightings.Any(l => l.Mode != LightingMode.DeviceScene);
            foreach (var editable in lightings)
            {
                editable.Mode = LightingMode.DeviceScene;
                editable.DeviceScene = selection.Clone();
            }

            OnPropertyChanged(nameof(IsSolidMode));
            OnPropertyChanged(nameof(IsGradientMode));
            OnPropertyChanged(nameof(IsSceneMode));
            OnPropertyChanged(nameof(IsHardwareMode));
            OnPropertyChanged(nameof(IsDeviceSceneMode));
            NotifyRoomStateChanged();
            NotifyOverridePropertiesChanged();
            NotifyAffectedDevices(affectedDevices);
            RefreshDeviceSceneSelections();
            OnPropertyChanged(nameof(AmbientHeadline));

            _main.ConfigChanged();

            // Cleanly release any active host-streaming output (sending GoveeRazer.Disable) before calling OpenAPI control.
            if (_main.IsSyncing)
            {
                var compatibleIds = compatible.Select(d => d.Id).ToArray();
                await _main.Host.Engine.UpdateConfigAndReleaseAsync(_main.Host.Config.Clone(), compatibleIds);
                _main.RefreshLightingStatus();
                if (modeChanged)
                {
                    _main.NotifySyncStateChanged();
                }
            }
            else
            {
                _main.RefreshLightingStatus();
            }

            _deviceSceneLookup.TryGetValue(item.MatchKey, out var perDeviceScenes);
            foreach (var device in compatible)
            {
                var sceneForDevice = perDeviceScenes is not null && perDeviceScenes.TryGetValue(device.Id, out var matched)
                    ? matched
                    : item.Model;
                await _main.Host.Cloud.SetDeviceSceneAsync(apiKey, device.Model.Sku, device.Model.LanDeviceId, sceneForDevice);
            }

            OnPropertyChanged(nameof(AmbientHeadline));
            OnPropertyChanged(nameof(IsAmbientActive));
            OnPropertyChanged(nameof(AmbientPowerText));
        }
        catch (GoveeCloudException ex)
        {
            _deviceSceneErrorKind = ex.ErrorKind;
            DeviceSceneError = ex.Message;
            OnPropertyChanged(nameof(ShowDeviceSceneUpdateKeyAction));
        }
        finally
        {
            IsLaunchingDeviceScene = false;
        }
    }
}
