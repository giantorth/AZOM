using System;
using System.Text.RegularExpressions;

namespace Azom.Mcp
{
    /// <summary>
    /// The unit of a SimHub property, where it is known for sure: from the user's unit choices,
    /// which SimHub has as properties too, from the name, or from the truck games' SDK. Host-free.
    /// </summary>
    internal static class PropertyUnits
    {
        private const string Data = "DataCorePlugin.GameData.";

        private static readonly Regex s_plain = new Regex(@"^[A-Za-z0-9_.]+$", RegexOptions.CultureInvariant);
        private static readonly Regex s_temperature = new Regex("^(Water|Oil|Air|Road|Tyres?|Brakes?)Temperature(?!Unit)", RegexOptions.CultureInvariant);
        private static readonly Regex s_pressure = new Regex("^(TyrePressure(Front|Rear)|OilPressure$|FuelPressure$)", RegexOptions.CultureInvariant);
        private static readonly Regex s_speed = new Regex("^(Speed|GroundSpeed|MaxSpeed|CruiseControlSpeed|PitSpeedLimit)Local$", RegexOptions.CultureInvariant);

        private static readonly (Regex Name, string Unit)[] s_fixed =
        {
            (new Regex(@"(Kmh|KmH|Kph)$", RegexOptions.CultureInvariant), "km/h"),
            (new Regex(@"Mph$", RegexOptions.CultureInvariant), "mph"),
            (new Regex(@"GameData\.(FuelPercent|ERSPercent|ERSBatteryPercent|TurboPercent)$", RegexOptions.CultureInvariant), "%"),
            (new Regex(@"GameData\.TrackPositionPercent$", RegexOptions.CultureInvariant), "share of the lap, 0 to 1"),
            (new Regex(@"GameData\.(TrackPositionMeters|StintOdo)$", RegexOptions.CultureInvariant), "m"),
            (new Regex(@"GameData\.InstantConsumption_L100KM$", RegexOptions.CultureInvariant), "l/100 km"),
            (new Regex(@"GameData\.InstantConsumption_MPG_UK$", RegexOptions.CultureInvariant), "mpg (UK)"),
            (new Regex(@"GameData\.InstantConsumption_MPG_US$", RegexOptions.CultureInvariant), "mpg (US)"),
            // ETS2 and ATS: scssdk_telemetry_truck_common_channels.h.
            (new Regex(@"GameRawData\..*\bDashboardValues\.(FuelValue\.Range|Odometer)$", RegexOptions.CultureInvariant), "km"),
            (new Regex(@"GameRawData\..*\bDashboardValues\.(FuelValue\.Amount|AdBlue)$", RegexOptions.CultureInvariant), "l"),
            (new Regex(@"GameRawData\..*\b(DashboardValues\.OilPressure|BrakeValues\.AirPressure)$", RegexOptions.CultureInvariant), "psi"),
            (new Regex(@"GameRawData\..*\b(DashboardValues\.(Oil|Water)Temperature|BrakeValues\.Temperature)$", RegexOptions.CultureInvariant), "°C"),
            (new Regex(@"GameRawData\..*\bDashboardValues\.BatteryVoltage$", RegexOptions.CultureInvariant), "V"),
            (new Regex(@"GameRawData\.NavigationValues\.NavigationDistance$", RegexOptions.CultureInvariant), "m"),
            (new Regex(@"GameRawData\.NavigationValues\.NavigationTime$", RegexOptions.CultureInvariant), "s"),
            (new Regex(@"GameRawData\..*\bNextRestStop\.(Value|Minutes)$", RegexOptions.CultureInvariant), "min"),
        };

        /// <summary>The unit, or null when it isn't known. <paramref name="read"/>: a property's value now.</summary>
        internal static string? Of(string property, Func<string, object?> read)
        {
            if (!s_plain.IsMatch(property)) return null;
            if (read(property) is TimeSpan) return "s";
            foreach (var (name, unit) in s_fixed)
                if (name.IsMatch(property)) return unit;
            // The truck reader's speeds: Value as the game gives it, with Kph and Mph beside it.
            if (property.EndsWith(".Value", StringComparison.Ordinal) && read(property.Substring(0, property.Length - 5) + "Kph") != null) return "m/s";
            if (!property.StartsWith(Data, StringComparison.Ordinal)) return null;

            string own = property.Substring(Data.Length);
            string? Chosen(string unit) => Word(read(Data + unit)?.ToString());
            if (s_temperature.IsMatch(own)) return Chosen("TemperatureUnit");
            if (s_pressure.IsMatch(own)) return Chosen(own.StartsWith("Tyre", StringComparison.Ordinal) ? "TyrePressureUnit" : "OilPressureUnit");
            if (own == "Fuel" || own == "MaxFuel") return Chosen("FuelUnit");
            if (s_speed.IsMatch(own)) return Chosen("SpeedLocalUnit");
            return null;
        }

        private static string? Word(string? simHub) => (simHub ?? "").ToUpperInvariant() switch
        {
            "" => null,
            "CELCIUS" => "°C", "CELSIUS" => "°C", "FAHRENHEIT" => "°F", "KELVIN" => "K",
            "PSI" => "psi", "KPA" => "kPa", "BAR" => "bar",
            "LITERS" => "l", "GALLONS" => "US gallons",
            "KMH" => "km/h", "MPH" => "mph", "KNOTS" => "knots", "KTS" => "knots",
            _ => simHub,
        };
    }
}
