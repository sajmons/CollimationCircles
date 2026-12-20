using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using CollimationCircles.Extensions;
using CollimationCircles.Helper;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using HanumanInstitute.MvvmDialogs;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    [JsonObject(MemberSerialization.OptIn)]
    public partial class SettingsViewModel : BaseViewModel, IViewClosed
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        public SettingsViewModel()
        {
            Items.CollectionChanged += OnItemsCollectionChanged;
        }

        public bool AreAllItemsHidden => !Items.Any(item => item.IsVisible);

        partial void OnItemsChanged(ObservableCollection<CollimationHelper>? oldValue, ObservableCollection<CollimationHelper> newValue)
        {
            if (oldValue is not null)
                oldValue.CollectionChanged -= OnItemsCollectionChanged;

            newValue.CollectionChanged += OnItemsCollectionChanged;

            OnPropertyChanged(nameof(AreAllItemsHidden));
        }

        private void OnItemsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            OnPropertyChanged(nameof(AreAllItemsHidden));
        }

        internal void NotifyItemVisibilityChanged()
        {
            OnPropertyChanged(nameof(AreAllItemsHidden));
        }

        [ObservableProperty]
        private INotifyPropertyChanged? settingsDialogViewModel;

        [JsonProperty]
        [ObservableProperty]
        private PixelPoint mainWindowPosition = new(100, 100);

        [JsonProperty]
        [ObservableProperty]
        private double mainWindowWidth = 1152;

        [JsonProperty]
        [ObservableProperty]
        private double mainWindowHeight = 800;

        [JsonProperty]
        [ObservableProperty]
        private PixelPoint settingsWindowPosition = new(100, 100);

        [JsonProperty]
        [ObservableProperty]
        private double settingsWindowWidth = 580;

        [JsonProperty]
        [ObservableProperty]
        private double settingsWindowHeight = 600;

        [JsonProperty]
        [ObservableProperty]
        [Range(Constraints.ScaleMin, Constraints.ScaleMax)]
        [NotifyDataErrorInfo]
        private double scale = 1.0;

        [JsonProperty]
        [ObservableProperty]
        private double labelSize = 16;

        [JsonProperty]
        [ObservableProperty]
        private double telescopeApertureMm = 0;

        [JsonProperty]
        [ObservableProperty]
        private double telescopeFocalLengthMm = 0;

        [JsonProperty]
        [ObservableProperty]
        private double cameraPixelSizeUm = 0;

        [JsonProperty]
        [ObservableProperty]
        private bool isInsideFocus = false;

        [JsonProperty]
        [ObservableProperty]
        [Range(Constraints.RotationAngleMin, Constraints.RotationAngleMax)]
        [NotifyDataErrorInfo]
        private double rotationAngle = 0;

        [JsonProperty]
        [ObservableProperty]
        private ObservableCollection<CollimationHelper> items = [];

        [JsonProperty]
        [ObservableProperty]
        private ObservableCollection<Color> colorList = [];

        [ObservableProperty]
        private CollimationHelper selectedItem = new();

        [JsonProperty]
        [ObservableProperty]
        private int selectedIndex = 0;

        [ObservableProperty]
        private ObservableCollection<KeyValuePair<string, string>> languageList = [];

        [JsonProperty]
        [ObservableProperty]
        private KeyValuePair<string, string> selectedLanguage = new();

        [ObservableProperty]
        private ObservableCollection<ThemeVariant> themeList = [];

        [JsonProperty]
        [JsonConverter(typeof(Themes.ThemeVariantJsonConverter))]
        [ObservableProperty]
        private ThemeVariant selectedTheme = ThemeVariant.Default;

        [JsonProperty]
        [ObservableProperty]
        private bool checkForNewVersionOnStartup = true;

        [JsonProperty]
        [ObservableProperty]
        private bool dockInMainWindow = true;

        [JsonProperty]
        [ObservableProperty]
        private bool showMarkAtSelectedItem = true;

        [ObservableProperty]
        private string version = string.Empty;

        [ObservableProperty]
        private int settingsMinWidth = 280;

        // Main window width without the docked settings panel (the area the video and overlays share).
        public double VideoViewWidth => DockInMainWindow ? Math.Max(0, MainWindowWidth - SettingsMinWidth) : MainWindowWidth;

        [ObservableProperty]
        private int settingsWidth = 255;

        [JsonProperty]
        [ObservableProperty]
        [Range(Constraints.OffsetMin, Constraints.OffsetMax)]
        private int globalOffsetX = 0;

        [JsonProperty]
        [ObservableProperty]
        [Range(Constraints.OffsetMin, Constraints.OffsetMax)]
        private int globalOffsetY = 0;

        [JsonProperty]
        [ObservableProperty]
        [Range(Constraints.OpacityMin, Constraints.OpacityMax)]
        private double mainWindowOpacity = 0.8;

        [JsonProperty]
        [ObservableProperty]
        private bool showKeyboardShortcuts = true;

        [JsonProperty]
        [ObservableProperty]
        private bool pinVideoWindowToMainWindow = true;

        [JsonProperty]
        [ObservableProperty]
        private bool showApplicationLog = false;        

        [ObservableProperty]
        private Dictionary<string, string> globalShortcuts = [];

        [ObservableProperty]
        private Dictionary<string, string> shapeShortcuts = [];

        [JsonProperty]
        [ObservableProperty]
        private string lastSelectedCamera = string.Empty;

        // Kept for settings written before the server list existed; the list is migrated from them when it is missing.
        [JsonProperty]
        [ObservableProperty]
        private string alpacaServerAddress = "127.0.0.1";

        [JsonProperty]
        [ObservableProperty]
        private int alpacaServerPort = 11111;

        // Null means the settings predate the list.
        [JsonProperty]
        [ObservableProperty]
        private List<DeviceServerSetting>? alpacaServers;

        [JsonProperty]
        [ObservableProperty]
        private ObservableCollection<Profile> profiles = [];        

        [JsonProperty]
        [ObservableProperty]
        private bool compactThemeDensity = true;

        // Filled in place because the search boxes do not refresh their suggestions when the whole list is replaced.
        public ObservableCollection<TelescopeCatalogEntry> TelescopeCatalog { get; } = [];

        public ObservableCollection<CameraCatalogEntry> CameraCatalog { get; } = [];

        [ObservableProperty]
        private TelescopeCatalogEntry? selectedCatalogTelescope;

        [ObservableProperty]
        private CameraCatalogEntry? selectedCatalogCamera;

        // The catalog is loaded after the state, so the selection is remembered by name.
        [JsonProperty]
        [ObservableProperty]
        private string lastSelectedCatalogTelescope = string.Empty;

        [JsonProperty]
        [ObservableProperty]
        private string lastSelectedCatalogCamera = string.Empty;

        private bool isRestoringCatalogSelection;

        public Avalonia.Controls.AutoCompleteFilterPredicate<object?> CatalogItemFilter => MatchesCatalogSearch;

        // The text of an already selected entry lists everything, so the dropdown stays useful after a selection.
        private bool MatchesCatalogSearch(string? search, object? item) =>
            search == SelectedCatalogTelescope?.DisplayName
            || search == SelectedCatalogCamera?.DisplayName
            || CatalogSearch.Matches(search, (item as CatalogEntry)?.DisplayName);

        // Catalog values are only applied when the entry provides them, so unknown values never erase the current ones.
        partial void OnSelectedCatalogTelescopeChanged(TelescopeCatalogEntry? value)
        {
            if (isRestoringCatalogSelection)
            {
                return;
            }

            LastSelectedCatalogTelescope = value?.DisplayName ?? string.Empty;

            if (value is null)
            {
                return;
            }

            if (value.ApertureMm > 0)
            {
                TelescopeApertureMm = value.ApertureMm;
            }

            if (value.FocalLengthMm > 0)
            {
                TelescopeFocalLengthMm = value.FocalLengthMm;
            }
        }

        partial void OnSelectedCatalogCameraChanged(CameraCatalogEntry? value)
        {
            if (isRestoringCatalogSelection)
            {
                return;
            }

            LastSelectedCatalogCamera = value?.DisplayName ?? string.Empty;

            if (value is { PixelSizeUm: > 0 })
            {
                CameraPixelSizeUm = value.PixelSizeUm;
            }
        }

        [RelayCommand]
        internal async Task LoadCatalogs()
        {
            try
            {
                var catalogs = Ioc.Default.GetRequiredService<ICatalogService>();

                await ReloadCatalogs(catalogs);

                var updated = await catalogs.UpdateAsync();

                if (updated.Count == 0)
                {
                    return;
                }

                await ReloadCatalogs(catalogs);

                var notifications = Ioc.Default.GetRequiredService<INotificationService>();

                foreach (var kind in updated)
                {
                    notifications.ShowInfo(
                        ResSvc.TryGetString("CatalogUpdated"),
                        ResSvc.TryGetString(kind == CatalogKind.Telescopes ? "TelescopeCatalogUpdated" : "CameraCatalogUpdated"));
                }
            }
            catch (Exception exc)
            {
                logger.Warn(exc, "Unable to load equipment catalogs");
            }
        }

        private async Task ReloadCatalogs(ICatalogService catalogs)
        {
            var (telescopes, cameras) = await Task.Run(() => (catalogs.LoadTelescopes(), catalogs.LoadCameras()));

            var telescopeName = LastSelectedCatalogTelescope;
            var cameraName = LastSelectedCatalogCamera;

            // Clearing the lists resets the bound selection, which must not forget the remembered entries.
            isRestoringCatalogSelection = true;
            try
            {
                TelescopeCatalog.Clear();
                TelescopeCatalog.AddRange(telescopes);
                CameraCatalog.Clear();
                CameraCatalog.AddRange(cameras);

                logger.Info($"Loaded equipment catalogs: {telescopes.Count} telescopes, {cameras.Count} cameras");
                SelectedCatalogTelescope = telescopes.FirstOrDefault(t => t.DisplayName == telescopeName);
                SelectedCatalogCamera = cameras.FirstOrDefault(c => c.DisplayName == cameraName);
            }
            finally
            {
                isRestoringCatalogSelection = false;
            }
        }

        protected override void Initialize()
        {
            base.Initialize();

            InitializeLanguage();
            InitializeThemes();
            InitializeColors();
            InitializeKeyboardShortcuts();
        }

        private void InitializeKeyboardShortcuts()
        {
            GlobalShortcuts = new()
            {
                { ResSvc.TryGetString("GlobalRotationCW"), "CTRL R" },
                { ResSvc.TryGetString("GlobalRotationCCW"), "CTRL F" },
                { ResSvc.TryGetString("GlobalScaleUp"), "CTRL +" },
                { ResSvc.TryGetString("GlobalScaleDown"), "CTRL -" }
            };

            ShapeShortcuts = new()
            {
                { ResSvc.TryGetString("IncreaseHelperRadius"), "CTRL W" },
                { ResSvc.TryGetString("DecreaseHelperRadius"), "CTRL S" },
                { ResSvc.TryGetString("IncreaseItemThichness"), "CTRL E" },
                { ResSvc.TryGetString("DecreaseItemThickness"), "CTRL D" },
                { ResSvc.TryGetString("RotateHelperCW"), "CTRL Q" },
                { ResSvc.TryGetString("RotateHelperCCW"), "CTRL A" },
                { ResSvc.TryGetString("IncreaseInclination"), "CTRL U" },
                { ResSvc.TryGetString("DecreaseInclination"), "CTRL J" },
                { ResSvc.TryGetString("IncreaseHelperSpacing"), "CTRL Z" },
                { ResSvc.TryGetString("DecreaseHelperSpacing"), "CTRL H" },
                { ResSvc.TryGetString("IncreaseHelperCount"), "CTRL T" },
                { ResSvc.TryGetString("DecreaseHelperCount"), "CTRL G" }
            };

            logger.Info("Keyboard shortcuts initialized");
        }

        private void InitializeThemes()
        {
            // initialize themes
            List<ThemeVariant> themes =
            [
                ThemeVariant.Light,
                ThemeVariant.Dark,
                Themes.Custom.Night
            ];

            var osTheme = Application.Current?.PlatformSettings?.GetColorValues();
            bool isDark = osTheme?.ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark;

            ThemeList = new ObservableCollection<ThemeVariant>(themes);
            SelectedTheme = (isDark ? ThemeVariant.Dark : ThemeVariant.Light);

            CompactThemeDensity = Application.Current?.Styles[0] is FluentTheme { DensityStyle: DensityStyle.Compact };

            logger.Info("Initialized themes");
        }

        private void InitializeLanguage()
        {
            // initialize languages
            List<KeyValuePair<string, string>> l =
            [
                new KeyValuePair<string, string>("English", "en-US"),
                new KeyValuePair<string, string>("Slovenian", "sl-SI"),
                new KeyValuePair<string, string>("German", "de-DE"),
                new KeyValuePair<string, string>("French", "fr-FR")
            ];

            LanguageList = new ObservableCollection<KeyValuePair<string, string>>(l);
            SelectedLanguage = LanguageList.FirstOrDefault();

            logger.Info("Initialized languages");
        }

        private void InitializeColors()
        {
            List<Color> c =
            [
                Colors.Red,
                Colors.Green,
                Colors.Blue,
                Colors.Orange,
                Colors.LightBlue,
                Colors.LightGreen,
                Colors.Yellow,
                Colors.Fuchsia,
                Colors.Cyan,
                Colors.Lime,
                Colors.Gold,
                Colors.White,
                Colors.Black
            ];

            ColorList = new ObservableCollection<Color>(c);

            logger.Info("Initialized colors");
        }

        private void InitializeDefaults()
        {
            List<CollimationHelper> list =
            [
                // Circles
                new CircleViewModel() { ItemColor = Colors.LightGreen, Radius = 100, Thickness = 2, Label = ResSvc.TryGetString("Secondary") },
                new CircleViewModel() { ItemColor = Colors.LightBlue, Radius = 250, Thickness = 3, Label = ResSvc.TryGetString("FocuserTube") },

                // Spider
                new SpiderViewModel(),

                // Screws
                new ScrewViewModel(),

                // Primary Clip
                new PrimaryClipViewModel()
            ];

            Items.Clear();
            Items.AddRange(list);

            SelectedIndex = 0;

            RotationAngle = 0;
            Scale = 1;
            CheckForNewVersionOnStartup = true;
            AlwaysOnTop = true;
            ShowMarkAtSelectedItem = true;
            ShowApplicationLog = false;

            Version = AppService.GetAppVersion();

            logger.Info("Settings reset to default values");
        }

        [RelayCommand]
        internal void ShowSettings()
        {
            if (SettingsDialogViewModel is null)
            {
                SettingsDialogViewModel = DialogService?.CreateViewModel<SettingsViewModel>();

                if (SettingsDialogViewModel is not null)
                {
                    DialogService?.Show(null, SettingsDialogViewModel);
                    logger.Info("Opened settings window");
                }

                DockInMainWindow = false;
            }
        }

        [RelayCommand]
        internal void AddCircle()
        {
            AddItem(new CircleViewModel());
        }

        [RelayCommand]
        internal void AddScrew()
        {
            AddItem(new ScrewViewModel());
        }

        [RelayCommand]
        internal void AddClip()
        {
            AddItem(new PrimaryClipViewModel());
        }

        [RelayCommand]
        internal void AddSpider()
        {
            AddItem(new SpiderViewModel());
        }

        [RelayCommand]
        internal void AddBahtinovMask()
        {
            AddItem(new BahtinovMaskViewModel());
        }

        [RelayCommand]
        internal void RemoveItem(CollimationHelper item)
        {
            Items.Remove(item);
            SelectedIndex = Items.Count - 1;
        }

        [RelayCommand]
        internal void ToggleAllVisibility()
        {
            var visible = !Items.Any(item => item.IsVisible);

            foreach (var item in Items)
                item.IsVisible = visible;
        }

        [RelayCommand]
        internal void SelectItem(CollimationHelper item)
        {
            SelectedItem = item;
        }

        private void AddItem(CollimationHelper item)
        {
            Items.Add(item);
            SelectedIndex = Items.Count - 1;

            logger.Debug($"Added shape {item.Label}");
        }

        [RelayCommand]
        internal void ResetList()
        {
            InitializeDefaults();
        }

        [RelayCommand]
        internal void Duplicate(int index)
        {
            var selected = Items[index];
            CollimationHelper? c = null;

            switch (selected)
            {
                case CircleViewModel:
                    c = new CircleViewModel();
                    break;
                case PrimaryClipViewModel:
                    c = new PrimaryClipViewModel();
                    break;
                case ScrewViewModel:
                    c = new ScrewViewModel();
                    break;
                case SpiderViewModel:
                    c = new SpiderViewModel();
                    break;
                case BahtinovMaskViewModel:
                    c = new BahtinovMaskViewModel();
                    break;
            }

            if (c is not null)
                Items.Add(c);

            SelectedIndex = Items.Count - 1;
        }

        public void OnClosed()
        {
            SettingsDialogViewModel = null;
        }

        // Settings written before the server list existed carry a single address and port.
        public IReadOnlyList<DeviceServerSetting> GetAlpacaServers() =>
            AlpacaServers ?? [new DeviceServerSetting(AlpacaServerAddress, AlpacaServerPort)];

        public void SetAlpacaServers(IEnumerable<DeviceServerSetting> servers)
        {
            var list = servers.ToList();
            AlpacaServers = list;
            if (list.FirstOrDefault(server => server.Provider == DeviceServerSetting.AlpacaProvider) is { } first)
            {
                AlpacaServerAddress = first.Address;
                AlpacaServerPort = first.Port;
            }
        }

        internal void SaveState()
        {
            AppService.SaveState(this);
        }

        internal bool LoadState(string? path = null)
        {
            try
            {
                SettingsViewModel? vm = AppService.LoadState<SettingsViewModel>(path);

                if (vm != null && vm.Items != null)
                {
                    MainWindowPosition = vm.MainWindowPosition;
                    MainWindowWidth = vm.MainWindowWidth;
                    MainWindowHeight = vm.MainWindowHeight;

                    Scale = vm.Scale;
                    RotationAngle = vm.RotationAngle;
                    ColorList = vm.ColorList;
                    LabelSize = vm.LabelSize;
                    TelescopeApertureMm = vm.TelescopeApertureMm;
                    TelescopeFocalLengthMm = vm.TelescopeFocalLengthMm;
                    CameraPixelSizeUm = vm.CameraPixelSizeUm;
                    IsInsideFocus = vm.IsInsideFocus;
                    Items.Clear();
                    Items.AddRange(vm.Items);

                    SelectedIndex = vm.SelectedIndex;

                    SelectedLanguage = vm.SelectedLanguage;
                    SelectedTheme = vm.SelectedTheme;
                    CheckForNewVersionOnStartup = vm.CheckForNewVersionOnStartup;
                    AlwaysOnTop = vm.AlwaysOnTop;
                    DockInMainWindow = vm.DockInMainWindow;
                    ShowMarkAtSelectedItem = vm.ShowMarkAtSelectedItem;
                    Version = vm.Version ?? AppService.GetAppVersion();
                    GlobalOffsetX = vm.GlobalOffsetX;
                    GlobalOffsetY = vm.GlobalOffsetY;
                    MainWindowOpacity = vm.MainWindowOpacity;

                    SettingsWindowPosition = vm.SettingsWindowPosition;
                    SettingsWindowWidth = vm.SettingsWindowWidth;
                    SettingsWindowHeight = vm.SettingsWindowHeight;
                    ShowKeyboardShortcuts = vm.ShowKeyboardShortcuts;
                    PinVideoWindowToMainWindow = vm.PinVideoWindowToMainWindow;
                    ShowApplicationLog = vm.ShowApplicationLog;
                    CompactThemeDensity = vm.CompactThemeDensity;
                    LastSelectedCamera = vm.LastSelectedCamera;
                    LastSelectedCatalogTelescope = vm.LastSelectedCatalogTelescope ?? string.Empty;
                    LastSelectedCatalogCamera = vm.LastSelectedCatalogCamera ?? string.Empty;
                    AlpacaServerAddress = vm.AlpacaServerAddress;
                    AlpacaServerPort = vm.AlpacaServerPort;
                    AlpacaServers = vm.AlpacaServers;
                    Profiles = vm.Profiles;

                    if (!DockInMainWindow)
                    {
                        ShowSettings();
                    }
                }
                else
                {
                    InitializeDefaults();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Unable to load application state");
                InitializeDefaults();
                return false;
            }
        }

        partial void OnSelectedLanguageChanged(KeyValuePair<string, string> value)
        {
            if (SelectedLanguage.Value is not null)
            {
                Translate(SelectedLanguage.Value);
                InitializeKeyboardShortcuts();
                logger.Info($"Application language changed to '{SelectedLanguage.Value}'");
            }
        }

        partial void OnSelectedThemeChanged(ThemeVariant? oldValue, ThemeVariant newValue)
        {
            Guard.IsNotNull(SelectedTheme, nameof(SelectedTheme));
            Guard.IsNotNull(Application.Current, nameof(Application.Current));
            Guard.IsNotNull(newValue, nameof(newValue));

            if (oldValue == newValue)
            {
                return;
            }

            if (newValue == Themes.Custom.Night)
            {
                Application.Current.RequestedThemeVariant = newValue;
                logger.Info($"Application theme changed to '{Application.Current.ActualThemeVariant}'");
            }
            else
            {
                Application.Current.RequestedThemeVariant = newValue;
                logger.Info($"Application theme changed to '{Application.Current.ActualThemeVariant}'");
            }
        }

        partial void OnCompactThemeDensityChanged(bool oldValue, bool newValue)
        {
            var fluentTheme = Application.Current?.Styles[0] as FluentTheme;

            if (fluentTheme == null)
                return;

            if (newValue)
                fluentTheme.DensityStyle = DensityStyle.Compact;
            else
                fluentTheme.DensityStyle = DensityStyle.Normal;
        }

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(SelectedItem):
                // Optics values can be changed from code (catalog selection), so the bound fields must be notified.
                case nameof(TelescopeApertureMm):
                case nameof(TelescopeFocalLengthMm):
                case nameof(CameraPixelSizeUm):
                case nameof(SelectedCatalogTelescope):
                case nameof(SelectedCatalogCamera):
                case nameof(AreAllItemsHidden):
                    base.OnPropertyChanged(e);
                    break;
                case nameof(RotationAngle):
                case nameof(Scale):
                case nameof(LabelSize):
                case nameof(AlwaysOnTop):
                case nameof(SelectedIndex):
                case nameof(ShowMarkAtSelectedItem):
                case nameof(DockInMainWindow):
                case nameof(GlobalOffsetX):
                case nameof(GlobalOffsetY):
                case nameof(MainWindowOpacity):
                case nameof(MainWindowPosition):
                case nameof(MainWindowWidth):
                case nameof(MainWindowHeight):
                case nameof(PinVideoWindowToMainWindow):
                case nameof(ShowApplicationLog):
                case nameof(ShowKeyboardShortcuts):
                case nameof(SelectedLanguage):
                    if (!HasErrors)
                    {
                        base.OnPropertyChanged(e);
                        WeakReferenceMessenger.Default.Send(new SettingsChangedMessage(this));

                        var pVal = Property.GetPropValue(this, e.PropertyName);

                        if (e.PropertyName is nameof(MainWindowPosition) or nameof(MainWindowWidth) or nameof(MainWindowHeight))
                        {
                            logger.Trace($"{e.PropertyName} changed to '{pVal}'");
                        }
                        else
                        {
                            logger.Debug($"{e.PropertyName} changed to '{pVal}'");
                        }
                    }
                    break;
            }
        }
    }
}
