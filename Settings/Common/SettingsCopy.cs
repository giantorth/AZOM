using Newtonsoft.Json;

namespace Azom.Settings
{
    /// <summary>
    /// Deep copy of a settings object through its JSON form: every serialized property,
    /// with fresh arrays, lists and dictionaries, so a property added later is copied
    /// without touching a <c>Clone()</c>. A null value takes the property's initializer
    /// default, as the hand-written clones' <c>?? new X()</c> did.
    /// </summary>
    internal static class SettingsCopy
    {
        private static readonly JsonSerializerSettings s_json = new JsonSerializerSettings
        {
            // Replace, not Auto: Auto appends into a collection the constructor already built.
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            NullValueHandling = NullValueHandling.Ignore,
            TypeNameHandling = TypeNameHandling.None,
        };

        public static T Deep<T>(T source) where T : class
            => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(source, s_json), s_json)!;
    }
}
