using System;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>One setting an MCP client can read and change.</summary>
    internal sealed class CatalogSetting
    {
        /// <summary>"area.name", stable: clients and the undo log refer to it.</summary>
        public string Id = "";
        public string Area => Id.Substring(0, Id.IndexOf('.'));
        /// <summary>The label AZOM shows, in the user's language.</summary>
        public Func<string> Label = () => "";
        /// <summary>What it does, in English, for the model.</summary>
        public string Meaning = "";
        /// <summary>Settings that affect or depend on it.</summary>
        public string[] Related = Array.Empty<string>();
        public CatalogValue Value = new NumberValue();
        /// <summary>Which profile list holds it now: some settings move between lists.</summary>
        public Func<CatalogProfileList> HeldBy = () => new CatalogProfileList();
        public CatalogProfileList List => HeldBy();
        /// <summary>The device, pedal or dashboard it belongs to, where the id alone doesn't
        /// say; an undo is refused when it is another one by then.</summary>
        public string Scope = "";
        /// <summary>Why this rig can't use it now, or null.</summary>
        public Func<string?> Unavailable = () => null;
        /// <summary>The stored raw value in a profile; null when it has none.</summary>
        public Func<object, JToken?> Get = _ => null;
        /// <summary>Store a raw value in a profile, and with <c>live</c> put it in effect.</summary>
        public Action<object, JToken, bool> Set = (_, __, ___) => { };
        /// <summary>Put a profile back to having no value of its own; null when it always has one.</summary>
        public Action<object, bool>? Clear;
        /// <summary>Runs once after a call's changes to the profile in use, shared by the
        /// settings one apply covers.</summary>
        public Action? Applied;
        /// <summary>Why a change to the profile in use is only stored, or null.</summary>
        public Func<string?>? OnlyStored;
        /// <summary>A problem between this and another setting, seen with the call's other
        /// changes in place; null when there is none. Gets the shown value of a setting of
        /// the same list by id, and whether the call changes that setting.</summary>
        public Func<Func<string, JToken?>, Func<string, bool>, string?>? Conflict;
        /// <summary>Whether another setting of the same profile leaves this one without effect,
        /// from the shown values by id. The device's page doesn't show it then either.</summary>
        public Func<Func<string, JToken?>, bool>? Unused;
        /// <summary>In a view: the raw value the connected device reports, which is what it uses
        /// while the profile has none; null when unknown.</summary>
        public Func<JToken?>? OnDevice;
    }

    /// <summary>A profile as the tools see it.</summary>
    internal sealed class CatalogProfile
    {
        public Guid Id;
        public string Name = "";
        public string Game = "";
        public string Cars = "";
        public bool Active;
        /// <summary>The SimHub profile (or the settings object) the accessors work on.</summary>
        public object Target = null!;
    }

    /// <summary>One of AZOM's profile lists. <see cref="IsProfiled"/> is false for settings
    /// shared by every profile, which form a list of one.</summary>
    internal sealed class CatalogProfileList
    {
        public string Id = "";
        public string Title = "";
        public bool IsProfiled = true;
        /// <summary>The profiles now; empty when the device isn't there to say which list.</summary>
        public Func<CatalogProfile[]> Profiles = () => Array.Empty<CatalogProfile>();
        /// <summary>Copy a profile under a new name, for a game code or (null) the source's
        /// game; null when the list can't grow.</summary>
        public Func<CatalogProfile, string, string?, CatalogProfile>? Copy;
        public Action<CatalogProfile, string>? Rename;
        public Action<CatalogProfile>? Activate;
    }
}
