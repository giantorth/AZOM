using System;
using System.Collections.Generic;
using System.Linq;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>Any device's profile list, whatever its profile type.</summary>
    internal interface IDeviceProfileStore
    {
        IProfile? Current { get; }
        IReadOnlyList<IProfile> All { get; }
        /// <summary>The profile SimHub puts in use when <paramref name="game"/> starts, before
        /// it knows the car.</summary>
        IProfile? ForGame(string game);
        /// <summary>A copy of <paramref name="profile"/>, named as the selector's clone button
        /// names it and not in the list yet.</summary>
        IProfile Copy(IProfile profile);
        /// <summary>A profile as the selector's New button starts it, not in the list yet.</summary>
        IProfile New(string name);
        /// <summary>Puts a profile in the list. Unlike the selector's New and Clone, it isn't put in use.</summary>
        void Add(IProfile profile);
        /// <summary>Take over name, game, cars and description from <paramref name="edited"/>.</summary>
        void Edit(IProfile profile, IProfile edited);
        /// <summary>The selected game's code, when <paramref name="profile"/> is another game's and the
        /// list's switching mode takes it out of use again at the next pick; else null.</summary>
        string? PicksAgainFor(IProfile profile);
        /// <summary>Put a profile in use. Another game's only until SimHub next picks one: it would
        /// otherwise be filed under the current game and load there again.</summary>
        void Use(IProfile profile);
        /// <summary>Take a profile out; when it is in use, the next best for <paramref name="game"/>
        /// takes over. Not the last one. Returns the undo. UI thread.</summary>
        Action Remove(IProfile profile, string game);
        /// <summary>Replace every profile with one blank Default. Returns the undo. UI thread.</summary>
        Action Clear();
        /// <summary>Bring the list up in SimHub's profile system (a Default profile when
        /// empty) and call back on every switch. Returns the detach. UI thread.</summary>
        Action Start(Action changed);
    }

    /// <summary>
    /// <see cref="ProfileSettingsBase{TProfile,TSettings}"/> plus a reliable
    /// <see cref="ActiveProfileChanged"/> event. Subscribe to that, never to
    /// <c>CurrentProfileChanged</c>: SimHub 9.13.3 stopped raising
    /// <c>CurrentProfileChanged</c> when a profile is selected (only when the
    /// selection is cleared), so manual picks and game-load switches went unseen.
    /// Both SimHub versions still raise <c>PropertyChanged("CurrentProfile")</c>
    /// from the setter; listening to both and deduping on the resolved profile
    /// fires once per real switch on either version.
    /// </summary>
    public abstract class ActiveProfileTrackingStore<TProfile, TSettings>
        : ProfileSettingsBase<TProfile, TSettings>, IDeviceProfileStore
        where TProfile : class, IProfile, IProfile<TProfile, TSettings>, new()
        where TSettings : class, IProfileSettings<TProfile>
    {
        private TProfile? _lastActiveProfile;

        /// <summary>Raised once each time <c>CurrentProfile</c> resolves to a
        /// different profile, on the thread that changed it.</summary>
        public event EventHandler? ActiveProfileChanged;

        /// <summary>Record the current profile as already handled, so the next
        /// notification only fires if the selection actually moves. Call after
        /// <c>Init()</c>, before subscribing.</summary>
        public void ResetActiveProfileBaseline()
        {
            _lastActiveProfile = CurrentProfile;
        }

        public override void OnCurrentProfileChanged()
        {
            base.OnCurrentProfileChanged();
            RaiseIfActiveProfileMoved();
        }

        protected override void RaisePropertyChanged(object source, string propertyName)
        {
            base.RaisePropertyChanged(source, propertyName);
            if (propertyName == "CurrentProfile")
                RaiseIfActiveProfileMoved();
        }

        /// <summary>The selector's New button: start from the profile in use. A blank
        /// profile would leave the device on whatever the last one set.</summary>
        public override void SetProfileDefaults(TProfile p)
        {
            base.SetProfileDefaults(p);
            var inUse = CurrentProfile;
            if (inUse != null && !ReferenceEquals(inUse, p)) p.CopyProfilePropertiesFrom(inUse);
        }

        IProfile? IDeviceProfileStore.Current => CurrentProfile;
        IReadOnlyList<IProfile> IDeviceProfileStore.All => Profiles.Where(p => p != null).Cast<IProfile>().ToList();

        // ProfileSettingsBase.GameLoaded.
        IProfile? IDeviceProfileStore.ForGame(string game) => ForGame(game, Profiles);

        private TProfile? ForGame(string game, IReadOnlyCollection<TProfile> among)
        {
            if (!EnablePerGameProfile) return CurrentProfile;
            TProfile? Of(string? code) => among.FirstOrDefault(p => p != null && p.IsMatch(code, null));
            if (ProfileSwitchingMode == ProfileSwitchingMode.LastPerGame)
                return (LastGameProfiles != null && LastGameProfiles.TryGetValue(game.ToLower(), out var id) ? among.FirstOrDefault(p => p?.ProfileId == id) : null)
                       ?? among.FirstOrDefault(p => string.Equals(p?.GameCode, game, StringComparison.InvariantCultureIgnoreCase)) ?? among.FirstOrDefault();
            if (ProfileSwitchingMode != ProfileSwitchingMode.BestMatch) return CurrentProfile;
            return among.OrderBy(p => p?.CarChoices?.Count > 0 ? 1 : 0).FirstOrDefault(p => p != null && p.IsMatch(game, null)) ?? Of(null) ?? among.FirstOrDefault();
        }

        IProfile IDeviceProfileStore.Copy(IProfile profile)
        {
            var copy = ((TProfile)profile).Clone();
            copy.Name += " - copy";
            copy.Settings = (this as TSettings)!;
            return copy;
        }

        IProfile IDeviceProfileStore.New(string name)
        {
            var p = new TProfile { Name = name, Settings = (this as TSettings)! };
            SetProfileDefaults(p);
            return p;
        }

        void IDeviceProfileStore.Add(IProfile profile) => AddProfile((TProfile)profile);

        // ProfileHandler.EditProfile_Click, without the settings.
        void IDeviceProfileStore.Edit(IProfile profile, IProfile edited)
        {
            profile.Name = edited.Name;
            profile.GameCode = edited.GameCode;
            profile.Description = edited.Description;
            profile.CarChoices.Clear();
            foreach (var car in edited.CarChoices) profile.CarChoices.Add(car);
            RefreshSortedProfiles();
        }

        private bool IsOtherGames(IProfile profile) =>
            !string.IsNullOrEmpty(profile.GameCode) && !string.Equals(profile.GameCode, CurrentGame, StringComparison.InvariantCultureIgnoreCase);

        string? IDeviceProfileStore.PicksAgainFor(IProfile profile) =>
            EnablePerGameProfile && ProfileSwitchingMode != ProfileSwitchingMode.Last && !string.IsNullOrEmpty(CurrentGame) && IsOtherGames(profile) ? CurrentGame : null;

        void IDeviceProfileStore.Use(IProfile profile)
        {
            // The setter's own key.
            string game = CurrentGame?.ToLower() ?? "";
            bool filed = LastGameProfiles.TryGetValue(game, out var last);
            CurrentProfile = (TProfile)profile;
            if (!IsOtherGames(profile)) return;
            if (filed) LastGameProfiles[game] = last;
            else LastGameProfiles.Remove(game);
        }

        Action IDeviceProfileStore.Remove(IProfile profile, string game)
        {
            var p = (TProfile)profile;
            var rest = Profiles.Where(x => x != null && !ReferenceEquals(x, p)).ToList();
            int at = Profiles.IndexOf(p);
            if (at < 0 || rest.Count == 0) return () => { };
            TProfile? next = null;
            if (ReferenceEquals(CurrentProfile, p))
            {
                next = ForGame(game, rest);
                if (next == null || ReferenceEquals(next, p)) next = rest[0];
                CurrentProfile = next;
            }
            RemoveProfile(p);
            return () =>
            {
                Profiles.Insert(Math.Min(at, Profiles.Count), p);
                if (next != null && ReferenceEquals(CurrentProfile, next)) CurrentProfile = p;
                RefreshSortedProfiles();
            };
        }

        Action IDeviceProfileStore.Clear()
        {
            var old = Profiles.Where(p => p != null).ToList();
            var inUse = CurrentProfile;
            var perGame = LastGameProfiles;
            LastGameProfiles = new Dictionary<string, Guid>();
            var blank = new TProfile { Name = "Default" };
            AddProfile(blank);
            CurrentProfile = blank;
            foreach (var p in old) RemoveProfile(p);
            return () =>
            {
                for (int i = 0; i < old.Count; i++) Profiles.Insert(i, old[i]);
                if (inUse != null && ReferenceEquals(CurrentProfile, blank)) CurrentProfile = inUse;
                RemoveProfile(blank);
                LastGameProfiles = perGame;
            };
        }

        Action IDeviceProfileStore.Start(Action changed)
        {
            if (Profiles.Count == 0) Profiles.Add(new TProfile { Name = "Default" });
            Init();
            ResetActiveProfileBaseline();
            EventHandler handler = (s, e) => changed();
            ActiveProfileChanged += handler;
            return () => ActiveProfileChanged -= handler;
        }

        private void RaiseIfActiveProfileMoved()
        {
            // The getter resolves against activeProfileId, which may not be read yet.
            if (IsDeserializing) return;
            var current = CurrentProfile;
            if (ReferenceEquals(current, _lastActiveProfile)) return;
            _lastActiveProfile = current;
            ActiveProfileChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
