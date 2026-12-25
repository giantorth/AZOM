using Azom.Devices.MBooster;

namespace MozaControls
{
    /// <summary>
    /// Clutch bite point calibration status: dot lit while a standing start can be
    /// measured and for its result, text from <see cref="Azom.AzomPlugin.BitePointIndicatorText"/>.
    /// </summary>
    public class BitePointCalIndicator : StatusPill
    {
        internal void Show(in Azom.AzomPlugin.BitePointInfo info, BitePointCalState state,
                           Azom.AzomPlugin.BitePointLaunch? launch)
        {
            Show(Azom.AzomPlugin.BitePointIndicatorText(info, state, launch), state switch
            {
                BitePointCalState.Armed or BitePointCalState.Captured => StatusTone.Green,
                BitePointCalState.Releasing => StatusTone.Cyan,
                BitePointCalState.TooFast => StatusTone.Amber,
                _ => StatusTone.Muted,
            });
        }
    }
}
