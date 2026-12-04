using MozaPlugin.Devices.MBooster;

namespace MozaControls
{
    /// <summary>
    /// Clutch bite point calibration pill: dot lit while a standing start can be
    /// measured and for its result, text from <see cref="MozaPlugin.MozaPlugin.BitePointIndicatorText"/>.
    /// </summary>
    public class BitePointCalIndicator : StatusPill
    {
        internal void Show(in MozaPlugin.MozaPlugin.BitePointInfo info, BitePointCalState state,
                           MozaPlugin.MozaPlugin.BitePointLaunch? launch)
        {
            Show(MozaPlugin.MozaPlugin.BitePointIndicatorText(info, state, launch), state switch
            {
                BitePointCalState.Armed or BitePointCalState.Captured => StatusTone.Green,
                BitePointCalState.Releasing => StatusTone.Cyan,
                BitePointCalState.TooFast => StatusTone.Amber,
                _ => StatusTone.Muted,
            });
        }
    }
}
