using SimHub.Plugins;

namespace Azom.Legacy
{
    /// <summary>
    /// Registers the hidden 1.x action names: SimHub names an action
    /// <c>&lt;type short name&gt;.&lt;action&gt;</c>, so actions added under this
    /// type publish as <c>MozaPlugin.AZOM.*</c>. Not a plugin; never instantiated.
    /// See <see cref="Integration.SimHubRegistrar"/>.
    /// </summary>
    [PluginName("AZOM")]
    internal static class MozaPlugin
    {
    }
}
