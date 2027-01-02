using System.Reflection;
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

        /// <summary>
        /// Deep-copy every settable property <paramref name="to"/>'s own class declares
        /// from <paramref name="from"/>'s property of the same name and type, skipping
        /// names it doesn't have. With <paramref name="keepDefaults"/> a null leaves
        /// <paramref name="to"/>'s value in place.
        /// </summary>
        public static void SameNamed(object from, object to, bool keepDefaults = false)
        {
            foreach (var target in to.GetType().GetProperties(
                         BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (!target.CanWrite) continue;
                var source = from.GetType().GetProperty(target.Name, BindingFlags.Public | BindingFlags.Instance);
                if (source == null) continue;
                var value = source.GetValue(from);
                if (value == null && keepDefaults) continue;
                if (value != null && !(value is string) && !value.GetType().IsValueType)
                    value = JsonConvert.DeserializeObject(JsonConvert.SerializeObject(value, s_json), target.PropertyType, s_json);
                target.SetValue(to, value);
            }
        }
    }
}
