using System;

namespace Azom.Settings
{
    /// <summary>
    /// Full brightness per register. Profile brightness has no "leave the device alone"
    /// sentinel: -1 (unset, or saved by an older build) reads as full, so every apply
    /// asserts a value and a device that comes up dimmed gets corrected.
    /// </summary>
    internal static class BrightnessMax
    {
        /// <summary>0..100 registers: dash, screens, wheelbase ambient, FCS.</summary>
        internal const int Percent = 100;

        /// <summary>ES/ESX <c>old-rpm-brightness</c> (<c>14 00</c>): a ~30-count field that
        /// wraps at ~30, so full is kept just under it (docs/protocol/devices/wheel-0x17.md).</summary>
        internal const int EsWheel = 29;

        /// <summary>SGP shifter LED brightness, 0..10.</summary>
        internal const int Sgp = 10;

        /// <summary><paramref name="value"/>, or <paramref name="max"/> when it is negative.</summary>
        internal static int Fill(int value, int max) => value < 0 ? max : value;

        /// <summary>A 0..100 SimHub brightness scaled onto the ES/ESX register.</summary>
        internal static int ScaleToEsWheel(int percent)
        {
            int wire = (int)Math.Round(percent * EsWheel / 100.0);
            return wire < 0 ? 0 : wire > EsWheel ? EsWheel : wire;
        }
    }
}
