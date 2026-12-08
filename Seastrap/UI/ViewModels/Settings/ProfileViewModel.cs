using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

using CommunityToolkit.Mvvm.Input;

using Wpf.Ui.Common;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// Base for the small picture cards on the profile page. The image
    /// loads through the shared Roblox image cache; until it arrives the
    /// card shows a fixed-size placeholder, so nothing shifts around.
    /// </summary>
    public abstract class ProfileImageEntryViewModel : NotifyPropertyChangedViewModel
    {
        private ImageSource? _image;

        public ImageSource? Image
        {
            get => _image;
            private set
            {
                _image = value;
                OnPropertyChanged(nameof(Image));
            }
        }

        protected void LoadImage(Func<Task<ImageSource?>> load)
        {
            _ = LoadImageAsync(load);
        }

        private async Task LoadImageAsync(Func<Task<ImageSource?>> load)
        {
            try
            {
                Image = await load();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::LoadImage", "Failed to load a profile picture");
                App.Logger.WriteException("ProfileViewModel::LoadImage", ex);
            }
        }
    }

    public class ProfileGroupEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileGroup Group { get; }

        public string Name => String.IsNullOrEmpty(Group.Name)
            ? String.Format(Strings.Menu_Profile_GroupFallbackName, Group.Id)
            : Group.Name;

        public string DetailText
        {
            get
            {
                var parts = new List<string>();

                if (!String.IsNullOrEmpty(Group.RoleName))
                    parts.Add(String.Format(Strings.Menu_Profile_GroupRole, Group.RoleName, Group.RoleRank));

                parts.Add(String.Format(Strings.Menu_Profile_GroupMembers, Group.MemberCount.ToString("N0", CultureInfo.CurrentCulture)));

                if (!String.IsNullOrEmpty(Group.OwnerName))
                    parts.Add(String.Format(Strings.Menu_Profile_GroupOwner, Group.OwnerName));

                return String.Join(" • ", parts);
            }
        }

        public Visibility PrimaryBadgeVisibility => Group.IsPrimary ? Visibility.Visible : Visibility.Collapsed;

        public Visibility VerifiedBadgeVisibility => Group.HasVerifiedBadge ? Visibility.Visible : Visibility.Collapsed;

        public ProfileGroupEntryViewModel(RobloxProfileGroup group, bool forceRefresh)
        {
            Group = group;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("GroupIcon", group.Id, 150, forceRefresh));
        }
    }

    public class ProfileBadgeEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileBadge Badge { get; }

        public string Name => String.IsNullOrEmpty(Badge.Name)
            ? String.Format(Strings.Menu_Profile_BadgeFallbackName, Badge.Id)
            : Badge.Name;

        public string DetailText
        {
            get
            {
                var parts = new List<string>();

                if (Badge.AwardedDate is not null)
                    parts.Add(String.Format(Strings.Menu_Profile_BadgeAwarded, FormatDate(Badge.AwardedDate.Value)));
                else if (Badge.CreatedDate is not null)
                    parts.Add(String.Format(Strings.Menu_Profile_BadgeCreated, FormatDate(Badge.CreatedDate.Value)));

                if (!String.IsNullOrEmpty(Badge.UniverseName))
                    parts.Add(Badge.UniverseName);

                if (Badge.AwardedCount > 0)
                    parts.Add(String.Format(Strings.Menu_Profile_BadgeAwardedCount, Badge.AwardedCount.ToString("N0", CultureInfo.CurrentCulture)));

                return String.Join(" • ", parts);
            }
        }

        public ProfileBadgeEntryViewModel(RobloxProfileBadge badge, bool forceRefresh)
        {
            Badge = badge;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("BadgeIcon", badge.Id, 150, forceRefresh));
        }

        internal static string FormatDate(DateTimeOffset date)
            => date.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.CurrentCulture);
    }

    public class ProfileOfficialBadgeEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileOfficialBadge Badge { get; }

        public string Name => Badge.Name;

        public string Description => Badge.Description;

        public ProfileOfficialBadgeEntryViewModel(RobloxProfileOfficialBadge badge, bool forceRefresh)
        {
            Badge = badge;
            LoadImage(() => RobloxRemoteImageCache.GetImageFromUrlAsync(badge.ImageUrl, 150, forceRefresh));
        }
    }

    public class ProfileWornItemEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileWornItem Item { get; }

        public string Name => String.IsNullOrEmpty(Item.Name)
            ? String.Format(Strings.Menu_Profile_ItemFallbackName, Item.Id)
            : Item.Name;

        public string DetailText => String.IsNullOrEmpty(Item.AssetTypeName)
            ? String.Format(Strings.Menu_Profile_ItemId, Item.Id)
            : String.Format(Strings.Menu_Profile_WornItemDetail, Item.AssetTypeName, Item.Id);

        public ProfileWornItemEntryViewModel(RobloxProfileWornItem item, bool forceRefresh)
        {
            Item = item;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("Asset", item.Id, 150, forceRefresh));
        }
    }

    public class ProfileOutfitEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileOutfit Outfit { get; }

        public string Name => String.IsNullOrEmpty(Outfit.Name)
            ? String.Format(Strings.Menu_Profile_OutfitFallbackName, Outfit.Id)
            : Outfit.Name;

        public string DetailText => Outfit.IsEditable
            ? Strings.Menu_Profile_OutfitEditable
            : String.Format(Strings.Menu_Profile_ItemId, Outfit.Id);

        public ProfileOutfitEntryViewModel(RobloxProfileOutfit outfit, bool forceRefresh)
        {
            Outfit = outfit;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("Outfit", outfit.Id, 150, forceRefresh));
        }
    }

    public class ProfileEmoteEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileEmote Emote { get; }

        public string Name => String.IsNullOrEmpty(Emote.Name)
            ? String.Format(Strings.Menu_Profile_ItemFallbackName, Emote.AssetId)
            : Emote.Name;

        public string DetailText => String.Format(Strings.Menu_Profile_EmotePosition, Emote.Position);

        public ProfileEmoteEntryViewModel(RobloxProfileEmote emote, bool forceRefresh)
        {
            Emote = emote;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("Asset", emote.AssetId, 150, forceRefresh));
        }
    }

    public class ProfileGameEntryViewModel : ProfileImageEntryViewModel
    {
        public RobloxProfileGame Game { get; }

        public string Name => String.IsNullOrEmpty(Game.Name)
            ? String.Format(Strings.Menu_Games_Favorites_PlaceId, Game.RootPlaceId)
            : Game.Name;

        public string DetailText
        {
            get
            {
                var parts = new List<string>
                {
                    String.Format(Strings.Menu_Profile_GameVisits, Game.PlaceVisits.ToString("N0", CultureInfo.CurrentCulture))
                };

                if (Game.RootPlaceId > 0)
                    parts.Add(String.Format(Strings.Menu_Games_Favorites_PlaceId, Game.RootPlaceId));

                if (Game.UpdatedDate is not null)
                    parts.Add(String.Format(Strings.Menu_Profile_GameUpdated, ProfileBadgeEntryViewModel.FormatDate(Game.UpdatedDate.Value)));
                else if (Game.CreatedDate is not null)
                    parts.Add(String.Format(Strings.Menu_Profile_GameCreated, ProfileBadgeEntryViewModel.FormatDate(Game.CreatedDate.Value)));

                return String.Join(" • ", parts);
            }
        }

        public ProfileGameEntryViewModel(RobloxProfileGame game, bool forceRefresh)
        {
            Game = game;
            LoadImage(() => RobloxRemoteImageCache.GetThumbnailImageAsync("GameIcon", game.UniverseId, 150, forceRefresh));
        }
    }

    public class ProfileViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<ProfileGroupEntryViewModel> Groups { get; } = new();
        public ObservableCollection<ProfileBadgeEntryViewModel> Badges { get; } = new();
        public ObservableCollection<ProfileOfficialBadgeEntryViewModel> OfficialBadges { get; } = new();
        public ObservableCollection<ProfileWornItemEntryViewModel> WornItems { get; } = new();
        public ObservableCollection<ProfileOutfitEntryViewModel> Outfits { get; } = new();
        public ObservableCollection<ProfileEmoteEntryViewModel> Emotes { get; } = new();
        public ObservableCollection<ProfileGameEntryViewModel> CreatedGames { get; } = new();
        public ObservableCollection<ProfileGameEntryViewModel> FavoriteGames { get; } = new();
        public ObservableCollection<string> UsernameHistory { get; } = new();

        // cached instances: a fresh RelayCommand on every get can leave
        // a binding holding a stale command if the data context is
        // re-evaluated, so each command is created exactly once
        private ICommand? _refreshCommand;
        private ICommand? _openProfileCommand;
        private ICommand? _showAvatar2DCommand;
        private ICommand? _showAvatar3DCommand;

        public ICommand RefreshCommand
            => _refreshCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => Refresh(forceRefresh: true));

        public ICommand OpenProfileCommand
            => _openProfileCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(OpenProfile);

        public ICommand ShowAvatar2DCommand
            => _showAvatar2DCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => SetAvatarDisplayMode(use3D: false));

        public ICommand ShowAvatar3DCommand
            => _showAvatar3DCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => SetAvatarDisplayMode(use3D: true));

        private ICommand? _exportAvatarPngCommand;
        private ICommand? _saveProfileCardCommand;

        public ICommand ExportAvatarPngCommand
            => _exportAvatarPngCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => _ = ExportAvatarPngAsync());

        public ICommand SaveProfileCardCommand
            => _saveProfileCardCommand ??= new CommunityToolkit.Mvvm.Input.RelayCommand(() => _ = SaveProfileCardAsync());

        private async Task ExportAvatarPngAsync()
        {
            if (_profile is null)
                return;

            try
            {
                // largest render first; the PNG keeps its transparent
                // background (no flattening)
                ImageSource? image = await RobloxRemoteImageCache.GetAvatarImageAsync(_profile.UserId, 720)
                    ?? await RobloxRemoteImageCache.GetAvatarImageAsync(_profile.UserId, 420)
                    ?? _avatarImage;

                if (image is null)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Profile_ExportAvatarFailed, MessageBoxImage.Error);
                    return;
                }

                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = $"{_profile.Username}-avatar.png",
                    Filter = "PNG|*.png"
                };
                if (dialog.ShowDialog() != true)
                    return;

                ProfileCardRenderer.SaveTransparentPng(image, dialog.FileName);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Profile_ExportAvatarDone, dialog.FileName),
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::ExportAvatarPng", "Failed to export the avatar PNG");
                App.Logger.WriteException("ProfileViewModel::ExportAvatarPng", ex);
                Frontend.ShowMessageBox(Strings.Menu_Profile_ExportAvatarFailed, MessageBoxImage.Error);
            }
        }

        private async Task SaveProfileCardAsync()
        {
            if (_profile is null)
                return;

            try
            {
                ImageSource? image = _avatarImage
                    ?? await RobloxRemoteImageCache.GetAvatarImageAsync(_profile.UserId, 420);

                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = $"{_profile.Username}-profile-card.png",
                    Filter = "PNG|*.png"
                };
                if (dialog.ShowDialog() != true)
                    return;

                ProfileCardRenderer.SaveProfileCardPng(_profile, image, dialog.FileName);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Profile_ProfileCardDone, dialog.FileName),
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::SaveProfileCard", "Failed to save the profile card");
                App.Logger.WriteException("ProfileViewModel::SaveProfileCard", ex);
                Frontend.ShowMessageBox(Strings.Menu_Profile_ProfileCardFailed, MessageBoxImage.Error);
            }
        }

        private bool _use3DAvatar = true;
        private bool _isLoading;
        private bool _hasProfile;
        private string _statusText = string.Empty;
        private string _partialFailureText = string.Empty;
        private RobloxProfileData? _profile;
        private ImageSource? _avatarImage;
        private ImageSource? _headshotImage;
        private Model3DGroup? _avatar3DModel;
        private long _avatar3DUserId;
        private bool _avatar3DStale = true;
        private int _avatarLoadGeneration;
        private DateTimeOffset? _loadedAt;

        public bool IsLoading => _isLoading;

        public bool RefreshEnabled => !_isLoading;

        public Visibility LoadingVisibility => _isLoading && !_hasProfile ? Visibility.Visible : Visibility.Collapsed;

        public Visibility StatusVisibility => !_isLoading && !_hasProfile ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ContentVisibility => _hasProfile ? Visibility.Visible : Visibility.Collapsed;

        public string StatusText => _statusText;

        public string PartialFailureText => _partialFailureText;

        public Visibility PartialFailureVisibility => String.IsNullOrEmpty(_partialFailureText) ? Visibility.Collapsed : Visibility.Visible;

        public ImageSource? AvatarImage => _avatarImage;

        public ImageSource? HeadshotImage => _headshotImage;

        /// <summary>
        /// The persisted 2D/3D avatar display choice. 3D is the
        /// interactive model here and full-body renders in the friends
        /// list; 2D is the flat avatar image here and headshots there.
        /// </summary>
        public bool Use3DAvatar => _use3DAvatar;

        public Model3DGroup? Avatar3DModel => _avatar3DModel;

        public Visibility Avatar3DVisibility
            => Use3DAvatar && _avatar3DModel is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility StaticAvatarVisibility
            => Avatar3DVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

        // Hidden (not Collapsed) so the hint line keeps its height and
        // nothing jumps when the 3D model arrives
        public Visibility Avatar3DHintVisibility
            => Avatar3DVisibility == Visibility.Visible ? Visibility.Visible : Visibility.Hidden;

        public ControlAppearance Avatar2DButtonAppearance
            => Use3DAvatar ? ControlAppearance.Secondary : ControlAppearance.Primary;

        public ControlAppearance Avatar3DButtonAppearance
            => Use3DAvatar ? ControlAppearance.Primary : ControlAppearance.Secondary;

        public string DisplayName => _profile?.DisplayName ?? string.Empty;

        public string UsernameText => _profile is null ? string.Empty : "@" + _profile.Username;

        public string DescriptionText => String.IsNullOrWhiteSpace(_profile?.Description)
            ? Strings.Menu_Profile_DescriptionEmpty
            : _profile!.Description;

        public string PresenceText
        {
            get
            {
                if (_profile?.PresenceType is null)
                    return Strings.Menu_Profile_PresenceUnknown;

                return _profile.PresenceType.Value switch
                {
                    0 => Strings.Menu_Profile_PresenceOffline,
                    1 => Strings.Menu_Profile_PresenceOnline,
                    2 => String.IsNullOrEmpty(_profile.PresenceLocation)
                        ? Strings.Menu_Profile_PresenceInGame
                        : String.Format(Strings.Menu_Profile_PresenceInGameNamed, _profile.PresenceLocation),
                    3 => Strings.Menu_Profile_PresenceInStudio,
                    4 => Strings.Menu_Profile_PresenceInvisible,
                    _ => Strings.Menu_Profile_PresenceUnknown
                };
            }
        }

        public string PremiumText => _profile?.IsPremium switch
        {
            true => Strings.Menu_Profile_Premium,
            false => Strings.Menu_Profile_NotPremium,
            _ => Strings.Menu_Profile_PremiumUnknown
        };

        public Visibility VerifiedBadgeVisibility => _profile?.HasVerifiedBadge == true ? Visibility.Visible : Visibility.Collapsed;

        public Visibility BannedBadgeVisibility => _profile?.IsBanned == true ? Visibility.Visible : Visibility.Collapsed;

        public string UserIdText => _profile?.UserId.ToString(CultureInfo.CurrentCulture) ?? Strings.Common_NotAvailable;

        public string CreatedText => _profile?.CreatedDate is null
            ? Strings.Common_NotAvailable
            : _profile.CreatedDate.Value.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.CurrentCulture);

        public string AccountAgeText
        {
            get
            {
                if (_profile?.CreatedDate is null)
                    return Strings.Common_NotAvailable;

                int days = Math.Max(0, (int)(DateTimeOffset.UtcNow - _profile.CreatedDate.Value).TotalDays);
                int years = days / 365;
                int remainingDays = days % 365;

                return years > 0
                    ? String.Format(Strings.Menu_Profile_AccountAgeYearsDays, years, remainingDays, days)
                    : String.Format(Strings.Menu_Profile_AccountAgeDays, days);
            }
        }

        public string LastOnlineText => _profile?.LastOnline is null
            ? Strings.Common_NotAvailable
            : _profile.LastOnline.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.CurrentCulture);

        public string AvatarTypeText => String.IsNullOrEmpty(_profile?.AvatarType)
            ? Strings.Common_NotAvailable
            : _profile!.AvatarType;

        public string FriendsCountText => FormatCount(_profile?.FriendsCount);
        public string FollowersCountText => FormatCount(_profile?.FollowersCount);
        public string FollowingCountText => FormatCount(_profile?.FollowingCount);
        public string GroupsCountText => _profile?.Groups.Count.ToString("N0", CultureInfo.CurrentCulture) ?? Strings.Common_NotAvailable;
        public string BadgesCountText => _profile?.Badges.Count.ToString("N0", CultureInfo.CurrentCulture) ?? Strings.Common_NotAvailable;
        public string WornItemsCountText => _profile?.WornItems.Count.ToString("N0", CultureInfo.CurrentCulture) ?? Strings.Common_NotAvailable;

        public string GroupsTitleText => String.Format(Strings.Menu_Profile_GroupsTitle, Groups.Count);
        public string BadgesTitleText => String.Format(Strings.Menu_Profile_BadgesTitle, Badges.Count);
        public string OfficialBadgesTitleText => String.Format(Strings.Menu_Profile_OfficialBadgesTitle, OfficialBadges.Count);
        public string WornItemsTitleText => String.Format(Strings.Menu_Profile_WornItemsTitle, WornItems.Count);
        public string OutfitsTitleText => String.Format(Strings.Menu_Profile_OutfitsTitle, _profile?.OutfitsTotal ?? Outfits.Count);
        public string EmotesTitleText => String.Format(Strings.Menu_Profile_EmotesTitle, Emotes.Count);
        public string CreatedGamesTitleText => String.Format(Strings.Menu_Profile_CreatedGamesTitle, CreatedGames.Count);
        public string FavoriteGamesTitleText => String.Format(Strings.Menu_Profile_FavoriteGamesTitle, FavoriteGames.Count);
        public string UsernameHistoryTitleText => String.Format(Strings.Menu_Profile_UsernameHistoryTitle, UsernameHistory.Count);

        public Visibility GroupsEmptyVisibility => Groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility BadgesEmptyVisibility => Badges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OfficialBadgesEmptyVisibility => OfficialBadges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility WornItemsEmptyVisibility => WornItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OutfitsEmptyVisibility => Outfits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EmotesEmptyVisibility => Emotes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CreatedGamesEmptyVisibility => CreatedGames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FavoriteGamesEmptyVisibility => FavoriteGames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility UsernameHistoryEmptyVisibility => UsernameHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public string BadgesTruncatedText => _profile?.BadgesTruncated == true
            ? String.Format(Strings.Menu_Profile_BadgesTruncated, Badges.Count)
            : string.Empty;

        public Visibility BadgesTruncatedVisibility => String.IsNullOrEmpty(BadgesTruncatedText) ? Visibility.Collapsed : Visibility.Visible;

        public string AvatarScalesText
        {
            get
            {
                if (_profile is null)
                    return Strings.Common_NotAvailable;

                return String.Format(
                    Strings.Menu_Profile_AvatarScalesFormat,
                    FormatScale(_profile.AvatarHeightScale),
                    FormatScale(_profile.AvatarWidthScale),
                    FormatScale(_profile.AvatarHeadScale),
                    FormatScale(_profile.AvatarDepthScale),
                    FormatScale(_profile.AvatarProportionScale),
                    FormatScale(_profile.AvatarBodyTypeScale));
            }
        }

        public string BodyColorsText
        {
            get
            {
                if (_profile is null || _profile.BodyColorIds.Count == 0)
                    return Strings.Common_NotAvailable;

                var parts = new List<string>();

                foreach (var (key, label) in new[]
                {
                    ("headColorId", Strings.Menu_Profile_BodyColorHead),
                    ("torsoColorId", Strings.Menu_Profile_BodyColorTorso),
                    ("rightArmColorId", Strings.Menu_Profile_BodyColorRightArm),
                    ("leftArmColorId", Strings.Menu_Profile_BodyColorLeftArm),
                    ("rightLegColorId", Strings.Menu_Profile_BodyColorRightLeg),
                    ("leftLegColorId", Strings.Menu_Profile_BodyColorLeftLeg)
                })
                {
                    if (_profile.BodyColorIds.TryGetValue(key, out long colorId))
                        parts.Add(String.Format(Strings.Menu_Profile_BodyColorFormat, label, colorId));
                }

                return parts.Count == 0 ? Strings.Common_NotAvailable : String.Join(" • ", parts);
            }
        }

        public string DefaultClothingText => _profile is null
            ? Strings.Common_NotAvailable
            : String.Format(
                Strings.Menu_Profile_DefaultClothingFormat,
                _profile.DefaultShirtApplied ? Strings.Common_Yes : Strings.Common_No,
                _profile.DefaultPantsApplied ? Strings.Common_Yes : Strings.Common_No);

        public string LoadedAtText => _loadedAt is null
            ? Strings.Common_NotAvailable
            : _loadedAt.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.CurrentCulture);

        public ProfileViewModel()
        {
            _use3DAvatar = App.Settings.Prop.AvatarDisplayUse3D;
            Refresh(forceRefresh: false);
        }

        private bool _refreshing;

        private async void Refresh(bool forceRefresh)
        {
            if (_refreshing)
                return;

            _refreshing = true;
            _isLoading = true;

            if (!_hasProfile)
                _statusText = Strings.Common_Loading;

            NotifyStateChanged();

            try
            {
                var (status, profile) = await RobloxProfileService.GetProfileAsync();

                if (status == RobloxProfileLoadStatus.NoAccount)
                {
                    _profile = null;
                    _hasProfile = false;
                    _statusText = Strings.Menu_Profile_NoAccount;
                    _partialFailureText = string.Empty;
                    _avatarLoadGeneration++;
                    _avatarImage = null;
                    _headshotImage = null;
                    _avatar3DModel = null;
                    _avatar3DUserId = 0;
                    _avatar3DStale = true;
                    ClearCollections();
                    NotifyAvatarChanged();
                    return;
                }

                if (status != RobloxProfileLoadStatus.Success || profile is null)
                {
                    if (!_hasProfile)
                        _statusText = Strings.Menu_Profile_LoadFailed;
                    else
                        _partialFailureText = Strings.Menu_Profile_RefreshFailed;

                    return;
                }

                _profile = profile;
                _hasProfile = true;
                _statusText = string.Empty;
                _loadedAt = DateTimeOffset.Now;
                _partialFailureText = profile.HasPartialFailures
                    ? String.Format(Strings.Menu_Profile_PartialFailure, profile.FailedSectionCount)
                    : string.Empty;

                ReplaceCollections(profile, forceRefresh);
                NotifyProfileChanged();

                int generation = ++_avatarLoadGeneration;

                if (_avatar3DUserId != profile.UserId)
                {
                    _avatarImage = null;
                    _headshotImage = null;
                    _avatar3DModel = null;
                    _avatar3DUserId = profile.UserId;
                    NotifyAvatarChanged();
                }

                _avatar3DStale = true;

                _ = LoadAvatarImagesAsync(profile.UserId, forceRefresh, generation);

                if (Use3DAvatar)
                    _ = LoadAvatar3DAsync(profile.UserId, forceRefresh, generation);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::Refresh", "Failed to load the Roblox profile");
                App.Logger.WriteException("ProfileViewModel::Refresh", ex);

                if (!_hasProfile)
                    _statusText = Strings.Menu_Profile_LoadFailed;
                else
                    _partialFailureText = Strings.Menu_Profile_RefreshFailed;
            }
            finally
            {
                _isLoading = false;
                _refreshing = false;
                NotifyStateChanged();
                NotifyProfileChanged();
            }
        }

        private async Task LoadAvatarImagesAsync(long userId, bool forceRefresh, int generation)
        {
            try
            {
                var avatarTask = RobloxRemoteImageCache.GetAvatarImageAsync(userId, 420, forceRefresh);
                var headshotTask = RobloxRemoteImageCache.GetHeadshotImageAsync(userId, 180, forceRefresh);

                ImageSource? avatarImage = await avatarTask;

                if (generation == _avatarLoadGeneration)
                {
                    _avatarImage = avatarImage;
                    OnPropertyChanged(nameof(AvatarImage));
                }

                ImageSource? headshotImage = await headshotTask;

                if (generation == _avatarLoadGeneration)
                {
                    _headshotImage = headshotImage;
                    OnPropertyChanged(nameof(HeadshotImage));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::LoadAvatarImages", "Failed to load profile avatar images");
                App.Logger.WriteException("ProfileViewModel::LoadAvatarImages", ex);
            }
        }

        private async Task LoadAvatar3DAsync(long userId, bool forceRefresh, int generation)
        {
            try
            {
                Model3DGroup? model = await RobloxAvatar3DLoader.GetAvatarModelAsync(userId, forceRefresh);

                if (generation != _avatarLoadGeneration || _profile?.UserId != userId)
                    return;

                // on failure the flat 2D image simply stays visible
                _avatar3DModel = model;
                _avatar3DUserId = userId;
                _avatar3DStale = model is null;
                NotifyAvatarChanged();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::LoadAvatar3D", "Failed to load the 3D avatar");
                App.Logger.WriteException("ProfileViewModel::LoadAvatar3D", ex);
            }
        }

        public void SetAvatarDisplayMode(bool use3D)
        {
            App.Logger.WriteLine("ProfileViewModel::SetAvatarDisplayMode",
                $"Avatar display mode switch requested: {(use3D ? "3D" : "2D")} (current: {(_use3DAvatar ? "3D" : "2D")})");

            if (_use3DAvatar == use3D)
                return;

            // flip the local state and notify first, so the display
            // switches even if persisting the choice runs into trouble
            _use3DAvatar = use3D;
            NotifyAvatarChanged();

            try
            {
                App.Settings.Prop.AvatarDisplayUse3D = use3D;
                App.Settings.Save();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::SetAvatarDisplayMode", "Failed to persist the avatar display mode");
                App.Logger.WriteException("ProfileViewModel::SetAvatarDisplayMode", ex);
            }

            if (_profile is null)
                return;

            // the model is only downloaded when 3D is actually shown;
            // switching to 3D after a profile refresh refetches it so
            // an outfit change is not hidden behind the disk cache
            if (use3D && (_avatar3DModel is null || _avatar3DStale))
                _ = LoadAvatar3DAsync(_profile.UserId, forceRefresh: _avatar3DStale, _avatarLoadGeneration);

            // likewise, if the flat image never arrived, retry it when
            // 2D is shown instead of leaving the placeholder up
            if (!use3D && _avatarImage is null)
                _ = LoadAvatarImagesAsync(_profile.UserId, forceRefresh: false, _avatarLoadGeneration);
        }

        private void NotifyAvatarChanged()
        {
            foreach (string property in new[]
            {
                nameof(AvatarImage), nameof(HeadshotImage), nameof(Use3DAvatar),
                nameof(Avatar3DModel), nameof(Avatar3DVisibility),
                nameof(StaticAvatarVisibility), nameof(Avatar3DHintVisibility),
                nameof(Avatar2DButtonAppearance), nameof(Avatar3DButtonAppearance)
            })
                OnPropertyChanged(property);
        }

        private void ReplaceCollections(RobloxProfileData profile, bool forceRefresh)
        {
            ClearCollections();

            foreach (var group in profile.Groups)
                Groups.Add(new ProfileGroupEntryViewModel(group, forceRefresh));

            foreach (var badge in profile.Badges)
                Badges.Add(new ProfileBadgeEntryViewModel(badge, forceRefresh));

            foreach (var badge in profile.OfficialBadges)
                OfficialBadges.Add(new ProfileOfficialBadgeEntryViewModel(badge, forceRefresh));

            foreach (var item in profile.WornItems)
                WornItems.Add(new ProfileWornItemEntryViewModel(item, forceRefresh));

            foreach (var outfit in profile.Outfits)
                Outfits.Add(new ProfileOutfitEntryViewModel(outfit, forceRefresh));

            foreach (var emote in profile.Emotes)
                Emotes.Add(new ProfileEmoteEntryViewModel(emote, forceRefresh));

            foreach (var game in profile.CreatedGames)
                CreatedGames.Add(new ProfileGameEntryViewModel(game, forceRefresh));

            foreach (var game in profile.FavoriteGames)
                FavoriteGames.Add(new ProfileGameEntryViewModel(game, forceRefresh));

            foreach (string name in profile.UsernameHistory)
                UsernameHistory.Add(name);
        }

        private void ClearCollections()
        {
            Groups.Clear();
            Badges.Clear();
            OfficialBadges.Clear();
            WornItems.Clear();
            Outfits.Clear();
            Emotes.Clear();
            CreatedGames.Clear();
            FavoriteGames.Clear();
            UsernameHistory.Clear();
        }

        private void OpenProfile()
        {
            if (_profile is null)
                return;

            try
            {
                Utilities.ShellExecute($"https://www.roblox.com/users/{_profile.UserId}/profile");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ProfileViewModel::OpenProfile", "Failed to open the Roblox profile in a browser");
                App.Logger.WriteException("ProfileViewModel::OpenProfile", ex);
            }
        }

        private static string FormatCount(long? count)
            => count?.ToString("N0", CultureInfo.CurrentCulture) ?? Strings.Common_NotAvailable;

        private static string FormatScale(double? scale)
            => scale is null ? Strings.Common_NotAvailable : scale.Value.ToString("0.00", CultureInfo.CurrentCulture);

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(RefreshEnabled));
            OnPropertyChanged(nameof(LoadingVisibility));
            OnPropertyChanged(nameof(StatusVisibility));
            OnPropertyChanged(nameof(ContentVisibility));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(PartialFailureText));
            OnPropertyChanged(nameof(PartialFailureVisibility));
        }

        private void NotifyProfileChanged()
        {
            foreach (string property in new[]
            {
                nameof(DisplayName), nameof(UsernameText), nameof(DescriptionText),
                nameof(PresenceText), nameof(PremiumText),
                nameof(VerifiedBadgeVisibility), nameof(BannedBadgeVisibility),
                nameof(UserIdText), nameof(CreatedText), nameof(AccountAgeText),
                nameof(LastOnlineText), nameof(AvatarTypeText),
                nameof(FriendsCountText), nameof(FollowersCountText), nameof(FollowingCountText),
                nameof(GroupsCountText), nameof(BadgesCountText), nameof(WornItemsCountText),
                nameof(GroupsTitleText), nameof(BadgesTitleText), nameof(OfficialBadgesTitleText),
                nameof(WornItemsTitleText), nameof(OutfitsTitleText), nameof(EmotesTitleText),
                nameof(CreatedGamesTitleText), nameof(FavoriteGamesTitleText), nameof(UsernameHistoryTitleText),
                nameof(GroupsEmptyVisibility), nameof(BadgesEmptyVisibility), nameof(OfficialBadgesEmptyVisibility),
                nameof(WornItemsEmptyVisibility), nameof(OutfitsEmptyVisibility), nameof(EmotesEmptyVisibility),
                nameof(CreatedGamesEmptyVisibility), nameof(FavoriteGamesEmptyVisibility), nameof(UsernameHistoryEmptyVisibility),
                nameof(BadgesTruncatedText), nameof(BadgesTruncatedVisibility),
                nameof(AvatarScalesText), nameof(BodyColorsText), nameof(DefaultClothingText),
                nameof(LoadedAtText), nameof(ContentVisibility), nameof(StatusVisibility),
                nameof(PartialFailureText), nameof(PartialFailureVisibility)
            })
                OnPropertyChanged(property);
        }
    }
}
