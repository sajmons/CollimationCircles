using CollimationCircles.Extensions;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class ProfileManagerViewModel : BaseViewModel
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private readonly SettingsViewModel settingsViewModel;
        private bool isLoadingProfile;

        public ProfileManagerViewModel()
        {
            settingsViewModel = Ioc.Default.GetRequiredService<SettingsViewModel>();
            settingsViewModel.Items.CollectionChanged += OnItemsChanged;
            ProfileName = ResSvc.TryGetString("DefaultProfileName");
        }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SaveProfileCommand))]
        private Profile? selectedProfile;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(AddCurrentProfileCommand))]
        private string profileName;

        public ObservableCollection<Profile> Profiles
        {
            get
            {
                return settingsViewModel.Profiles;
            }
        }

        public bool CanExecuteAddCurrentProfile
        {
            get => !string.IsNullOrWhiteSpace(ProfileName);
        }

        [RelayCommand(CanExecute = nameof(CanExecuteAddCurrentProfile))]
        internal void AddCurrentProfile()
        {
            var shapes = AppService.Deserialize<ObservableCollection<CollimationHelper>>(AppService.Serialize(settingsViewModel.Items))
                ?? throw new JsonSerializationException("Unable to copy profile shapes.");
            settingsViewModel.Profiles.Add(new Profile(ProfileName, shapes));
        }

        [RelayCommand]
        internal void RemoveProfile(Profile profile)
        {
            settingsViewModel.Profiles.Remove(profile);
        }

        private bool CanExecuteSaveProfile => SelectedProfile is not null;

        [RelayCommand(CanExecute = nameof(CanExecuteSaveProfile))]
        internal async Task SaveProfile()
        {
            var profile = SelectedProfile ?? throw new InvalidOperationException("A profile must be selected to save it.");
            string fileName = string.Join("_", (profile.Name ?? string.Empty).Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = "profile";
            }

            var settings = new SaveFileDialogSettings
            {
                Title = ResSvc.TryGetString("SaveFile"),
                SuggestedFileName = fileName + ".json",
                Filters = [new("JSON", "json")],
                DefaultExtension = "json"
            };

            var path = await DialogService.ShowSaveFileDialogAsync(settingsViewModel, settings);
            string? filePath = path?.Path?.LocalPath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            try
            {
                await File.WriteAllTextAsync(filePath, AppService.Serialize(profile, Formatting.Indented));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
            {
                logger.Error(ex, "Unable to save profile to '{0}'", filePath);
                await DialogService.ShowMessageBoxAsync(settingsViewModel, ResSvc.TryGetString("UnableToSaveFile"), ResSvc.TryGetString("Error"));
            }
        }

        [RelayCommand]
        internal async Task LoadProfile()
        {
            var settings = new OpenFileDialogSettings
            {
                Title = ResSvc.TryGetString("OpenFile"),
                Filters = [new("JSON", "json")]
            };

            var path = await DialogService.ShowOpenFileDialogAsync(settingsViewModel, settings);
            string? filePath = path?.Path?.LocalPath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            try
            {
                string json = await File.ReadAllTextAsync(filePath);
                settingsViewModel.Profiles.Add(DeserializeProfile(json, filePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
            {
                logger.Error(ex, "Unable to load profile from '{0}'", filePath);
                await DialogService.ShowMessageBoxAsync(settingsViewModel, ResSvc.TryGetString("UnableToOpenFile"), ResSvc.TryGetString("Error"));
            }
        }

        internal static Profile DeserializeProfile(string json, string filePath)
        {
            var document = JObject.Parse(json);
            var shapesToken = document.GetValue("Shapes", StringComparison.OrdinalIgnoreCase)
                ?? document.GetValue("items", StringComparison.OrdinalIgnoreCase);
            if (shapesToken is not JArray)
            {
                throw new JsonSerializationException("Profile must contain a shapes array.");
            }

            var shapes = AppService.Deserialize<ObservableCollection<CollimationHelper>>(shapesToken.ToString(Formatting.None));
            if (shapes is null || shapes.Any(shape => shape is null || shape.GetType() == typeof(CollimationHelper)))
            {
                throw new JsonSerializationException("Profile contains an invalid shape.");
            }

            return new Profile(Path.GetFileNameWithoutExtension(filePath), shapes);
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!isLoadingProfile && SelectedProfile is not null)
            {
                SelectedProfile.Shapes = new ObservableCollection<CollimationHelper>(settingsViewModel.Items);
            }
        }

        partial void OnSelectedProfileChanged(Profile? oldValue, Profile? newValue)
        {
            if (newValue != null)
            {
                isLoadingProfile = true;
                try
                {
                    settingsViewModel.SelectedIndex = -1;
                    settingsViewModel.Items.Clear();
                    settingsViewModel.Items.AddRange(newValue.Shapes);
                    if (settingsViewModel.Items.Count > 0)
                    {
                        settingsViewModel.SelectedIndex = 0;
                    }
                }
                finally
                {
                    isLoadingProfile = false;
                }

                ProfileName = newValue.Name;

                WeakReferenceMessenger.Default.Send(new SettingsChangedMessage(settingsViewModel));
            }
        }

        partial void OnProfileNameChanged(string? oldValue, string newValue)
        {
            if (SelectedProfile != null)
            {
                SelectedProfile.Name = newValue;
            }
        }
    }
}