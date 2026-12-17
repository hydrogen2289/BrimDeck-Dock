using System.Globalization;

namespace BrimDeck.Core;

public enum WeatherPrecipKind { None, Rain, FreezingRain, Sleet, Snow, Hail }

public enum WeatherObscuration { None, Fog, RimeFog, Haze, Dust }

public enum WeatherThermalState { Normal, Cold, Hot }

/// <summary>
/// Lossless, physics-backed meteorological phenomenon model resolved from WMO 4677 codes
/// plus real telemetry (cloud cover, precipitation rate/type, visibility, wind, temperature, AQI).
/// Drives the parametric dot-matrix renderer, 7x7 glyphs, and vector/compact badges without
/// collapsing distinct meteorological phenomena or inventing weather absent from source data.
/// </summary>
public readonly record struct WeatherPhenomenon(
    double CloudCover,
    bool CloudDark,
    WeatherPrecipKind PrecipKind,
    double PrecipIntensity,
    bool IsShower,
    bool HasThunder,
    bool SevereThunder,
    WeatherObscuration Obscuration,
    double ObscurationDensity,
    double WindLevel,
    int WindSign,
    WeatherThermalState Thermal,
    bool IsUnknown)
{
    public static WeatherPhenomenon Unknown => new(
        CloudCover: 0.0,
        CloudDark: false,
        PrecipKind: WeatherPrecipKind.None,
        PrecipIntensity: 0.0,
        IsShower: false,
        HasThunder: false,
        SevereThunder: false,
        Obscuration: WeatherObscuration.None,
        ObscurationDensity: 0.0,
        WindLevel: 0.0,
        WindSign: 1,
        Thermal: WeatherThermalState.Normal,
        IsUnknown: true);

    public bool IsSnowyGround => PrecipKind is WeatherPrecipKind.Snow or WeatherPrecipKind.Sleet or WeatherPrecipKind.FreezingRain
        || Obscuration == WeatherObscuration.RimeFog;

    public bool HasPrecipitation => PrecipKind != WeatherPrecipKind.None && PrecipIntensity > 0;

    public static WeatherPhenomenon Resolve(WeatherSnapshot s) => Resolve(
        wmoCode: s.Current.Code,
        conditionText: s.Current.Condition,
        cloudPercent: s.Current.CloudPercent,
        precipRateMmH: s.Current.PrecipRateMmH,
        precipMm: s.Current.PrecipMm,
        precipType: s.Current.PrecipType,
        visibilityKm: s.Current.VisibilityKm,
        windKmh: s.Current.WindKmh,
        windGustKmh: s.Current.WindGustKmh,
        windDirDeg: s.Current.WindDirDeg,
        tempC: s.Current.Temperature,
        feelsLikeC: s.Current.FeelsLike,
        aqi: s.Air?.Aqi);

    public static WeatherPhenomenon Resolve(HourPoint h) => Resolve(
        wmoCode: h.Code,
        cloudPercent: h.CloudPercent,
        precipMm: h.PrecipMm,
        visibilityKm: h.VisibilityKm,
        windKmh: h.WindKmh,
        windGustKmh: h.WindGustKmh,
        windDirDeg: h.WindDirDeg,
        tempC: h.Temperature,
        feelsLikeC: h.FeelsLike,
        aqi: h.Aqi);

    public static WeatherPhenomenon Resolve(DayPoint d, bool day = true) => Resolve(
        wmoCode: day ? d.Code : (d.NightCode ?? d.Code),
        conditionText: day ? d.Condition : (d.NightCondition ?? d.Condition),
        cloudPercent: day ? d.CloudPercent : (d.NightCloudPercent ?? d.CloudPercent),
        precipMm: day ? d.PrecipMm : (d.NightPrecipMm ?? d.PrecipMm),
        windKmh: day ? d.WindMaxKmh : (d.NightWindMaxKmh ?? d.WindMaxKmh),
        windGustKmh: day ? d.GustMaxKmh : (d.NightGustMaxKmh ?? d.GustMaxKmh),
        windDirDeg: day ? d.WindDirDeg : (d.NightWindDirDeg ?? d.WindDirDeg),
        tempC: day ? d.HighC : d.LowC,
        feelsLikeC: day ? d.FeelsHighC : d.FeelsLowC,
        aqi: d.Aqi);

    public static WeatherPhenomenon Resolve(
        int? wmoCode,
        string? conditionText = null,
        double? cloudPercent = null,
        double? precipRateMmH = null,
        double? precipMm = null,
        string? precipType = null,
        double? visibilityKm = null,
        double? windKmh = null,
        double? windGustKmh = null,
        double? windDirDeg = null,
        double? tempC = null,
        double? feelsLikeC = null,
        int? aqi = null)
    {
        // Recover WMO code from raw condition text only when numeric code is missing.
        int? code = wmoCode ?? (!string.IsNullOrWhiteSpace(conditionText) ? WeatherCodes.FromText(conditionText) : null);

        double effectiveWind = Math.Max(
            windKmh is { } w && double.IsFinite(w) ? Math.Max(0, w) : 0,
            windGustKmh is { } g && double.IsFinite(g) ? Math.Max(0, g) * 0.85 : 0);
        double windLevel = effectiveWind <= 20.0 ? 0.0
            : effectiveWind <= 28.0 ? (effectiveWind - 20.0) / 8.0 * 0.30
            : Math.Clamp(0.30 + (effectiveWind - 28.0) / 37.0 * 0.70, 0.30, 1.0);
        int windSign = windDirDeg is { } deg && double.IsFinite(deg)
            ? (Math.Sin(deg * Math.PI / 180.0) >= 0 ? -1 : 1)
            : 1;

        var thermal = ResolveThermal(tempC, feelsLikeC, conditionText);

        // If no code and no textual meaning, treat as Unknown unless telemetry explicitly shows precipitation/cloud.
        if (code is null)
        {
            double? rate = FinitePositive(precipRateMmH) ?? FinitePositive(precipMm);
            if (rate is > 0.05)
            {
                var pKind = ParsePrecipType(precipType, tempC);
                double pInt = RateToIntensity(rate.Value);
                double cCov = FinitePercent(cloudPercent) is { } cp ? Math.Clamp(cp, 0.55, 1.0) : 0.80;
                return new WeatherPhenomenon(cCov, pInt >= 0.55, pKind, pInt, false, false, false,
                    WeatherObscuration.None, 0.0, windLevel, windSign, thermal, IsUnknown: false);
            }
            if (FinitePercent(cloudPercent) is { } cloudOnly)
            {
                return new WeatherPhenomenon(cloudOnly, cloudOnly >= 0.85, WeatherPrecipKind.None, 0.0, false, false, false,
                    WeatherObscuration.None, 0.0, windLevel, windSign, thermal, IsUnknown: false);
            }
            return new WeatherPhenomenon(0.0, false, WeatherPrecipKind.None, 0.0, false, false, false,
                WeatherObscuration.None, 0.0, windLevel, windSign, thermal, IsUnknown: true);
        }

        double cloud = 0.0;
        bool cloudDark = false;
        var precipKind = WeatherPrecipKind.None;
        double precipIntensity = 0.0;
        bool isShower = false;
        bool hasThunder = false;
        bool severeThunder = false;
        var obscuration = WeatherObscuration.None;
        double obscurationDensity = 0.0;

        switch (code.Value)
        {
            case 0: // Clear
                cloud = 0.0;
                break;
            case 1: // Mainly clear / 少云
                cloud = ModulateCloud(0.24, cloudPercent, 0.14, 0.42);
                break;
            case 2: // Partly cloudy / 多云
                cloud = ModulateCloud(0.54, cloudPercent, 0.34, 0.78);
                break;
            case 3: // Overcast / 阴
                cloud = ModulateCloud(0.90, cloudPercent, 0.74, 1.0);
                break;

            // Obscurations: Haze, Dust/Sand, Mist/Fog/Rime Fog
            case 5: // Haze / 霾
                cloud = ModulateCloud(0.32, cloudPercent, 0.15, 0.65);
                obscuration = WeatherObscuration.Haze;
                obscurationDensity = ModulateHaze(0.62, visibilityKm, aqi);
                break;
            case 6: // Dust / 浮尘
                cloud = ModulateCloud(0.28, cloudPercent, 0.10, 0.55);
                obscuration = WeatherObscuration.Dust;
                obscurationDensity = ModulateVisibility(0.42, visibilityKm, 0.30, 0.60);
                break;
            case 7: // Blowing sand / 扬沙
                cloud = ModulateCloud(0.36, cloudPercent, 0.15, 0.65);
                obscuration = WeatherObscuration.Dust;
                obscurationDensity = ModulateVisibility(0.64, visibilityKm, 0.48, 0.80);
                windLevel = Math.Max(windLevel, 0.45);
                break;
            case 9: // Sandstorm / 沙尘暴
                cloud = ModulateCloud(0.70, cloudPercent, 0.50, 0.90);
                cloudDark = true;
                obscuration = WeatherObscuration.Dust;
                obscurationDensity = ModulateVisibility(0.84, visibilityKm, 0.70, 0.96);
                windLevel = Math.Max(windLevel, 0.72);
                break;
            case 34: // Severe sandstorm / 强沙尘暴
                cloud = ModulateCloud(0.88, cloudPercent, 0.70, 1.0);
                cloudDark = true;
                obscuration = WeatherObscuration.Dust;
                obscurationDensity = ModulateVisibility(0.98, visibilityKm, 0.88, 1.0);
                windLevel = Math.Max(windLevel, 0.95);
                break;
            case 10: // Mist / 薄雾 / 轻雾
                cloud = ModulateCloud(0.30, cloudPercent, 0.12, 0.60);
                obscuration = WeatherObscuration.Fog;
                obscurationDensity = ModulateVisibility(0.36, visibilityKm, 0.25, 0.52);
                break;
            case 18: // Squall / 飑
                cloud = ModulateCloud(0.72, cloudPercent, 0.55, 0.92);
                cloudDark = true;
                windLevel = Math.Max(windLevel, 0.85);
                break;
            case 38: // Blizzard / 暴雪 / 吹雪
                cloud = 1.0;
                cloudDark = true;
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.98, precipRateMmH, precipMm, 0.85, 1.0);
                windLevel = Math.Max(windLevel, 0.82);
                break;
            case 45: // Fog / 雾
                cloud = ModulateCloud(0.50, cloudPercent, 0.25, 0.80);
                obscuration = WeatherObscuration.Fog;
                obscurationDensity = ModulateVisibility(0.68, visibilityKm, 0.50, 0.88);
                break;
            case 47: // Dense fog / 浓雾 / 强浓雾
                cloud = ModulateCloud(0.75, cloudPercent, 0.50, 1.0);
                obscuration = WeatherObscuration.Fog;
                obscurationDensity = ModulateVisibility(0.94, visibilityKm, 0.82, 1.0);
                break;
            case 48: // Freezing / Rime fog / 冻雾 / 雾凇
                cloud = ModulateCloud(0.60, cloudPercent, 0.35, 0.90);
                obscuration = WeatherObscuration.RimeFog;
                obscurationDensity = ModulateVisibility(0.80, visibilityKm, 0.62, 0.98);
                break;

            // Drizzle (51, 53, 55) & Freezing Drizzle (56, 57)
            case 51:
                cloud = ModulateCloud(0.70, cloudPercent, 0.55, 0.92);
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.20, precipRateMmH, precipMm, 0.14, 0.32);
                break;
            case 53:
                cloud = ModulateCloud(0.78, cloudPercent, 0.62, 0.96);
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.32, precipRateMmH, precipMm, 0.22, 0.44);
                break;
            case 55:
                cloud = ModulateCloud(0.86, cloudPercent, 0.70, 1.0);
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.44, precipRateMmH, precipMm, 0.32, 0.56);
                break;
            case 56:
                cloud = ModulateCloud(0.76, cloudPercent, 0.60, 0.95);
                precipKind = WeatherPrecipKind.FreezingRain;
                precipIntensity = ModulatePrecip(0.28, precipRateMmH, precipMm, 0.18, 0.42);
                break;
            case 57:
                cloud = ModulateCloud(0.88, cloudPercent, 0.72, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.FreezingRain;
                precipIntensity = ModulatePrecip(0.48, precipRateMmH, precipMm, 0.36, 0.62);
                break;

            // Rain (61, 63, 65), Freezing Rain (66, 67), Sleet (68, 69)
            case 61:
                cloud = ModulateCloud(0.76, cloudPercent, 0.60, 0.95);
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.36, precipRateMmH, precipMm, 0.24, 0.50);
                break;
            case 63:
                cloud = ModulateCloud(0.88, cloudPercent, 0.74, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.62, precipRateMmH, precipMm, 0.48, 0.78);
                break;
            case 65:
                cloud = ModulateCloud(0.96, cloudPercent, 0.85, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.90, precipRateMmH, precipMm, 0.76, 1.0);
                break;
            case 66:
                cloud = ModulateCloud(0.84, cloudPercent, 0.68, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.FreezingRain;
                precipIntensity = ModulatePrecip(0.46, precipRateMmH, precipMm, 0.32, 0.62);
                break;
            case 67:
                cloud = ModulateCloud(0.94, cloudPercent, 0.82, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.FreezingRain;
                precipIntensity = ModulatePrecip(0.76, precipRateMmH, precipMm, 0.62, 0.92);
                break;
            case 68:
                cloud = ModulateCloud(0.82, cloudPercent, 0.66, 1.0);
                precipKind = WeatherPrecipKind.Sleet;
                precipIntensity = ModulatePrecip(0.44, precipRateMmH, precipMm, 0.30, 0.60);
                break;
            case 69:
                cloud = ModulateCloud(0.94, cloudPercent, 0.80, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Sleet;
                precipIntensity = ModulatePrecip(0.78, precipRateMmH, precipMm, 0.64, 0.94);
                break;

            // Snow (71, 73, 75, 77)
            case 71:
                cloud = ModulateCloud(0.76, cloudPercent, 0.60, 0.95);
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.32, precipRateMmH, precipMm, 0.22, 0.46);
                break;
            case 73:
                cloud = ModulateCloud(0.88, cloudPercent, 0.74, 1.0);
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.60, precipRateMmH, precipMm, 0.46, 0.76);
                break;
            case 75:
                cloud = ModulateCloud(0.96, cloudPercent, 0.84, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.88, precipRateMmH, precipMm, 0.74, 1.0);
                break;
            case 77: // Snow grains / 米雪
                cloud = ModulateCloud(0.78, cloudPercent, 0.62, 0.95);
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.30, precipRateMmH, precipMm, 0.20, 0.44);
                break;

            // Showers (80, 81, 82) & Snow Showers (85, 86)
            case 80:
                cloud = ModulateCloud(0.60, cloudPercent, 0.46, 0.82);
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.40, precipRateMmH, precipMm, 0.28, 0.56);
                isShower = true;
                break;
            case 81:
                cloud = ModulateCloud(0.76, cloudPercent, 0.58, 0.94);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.66, precipRateMmH, precipMm, 0.50, 0.82);
                isShower = true;
                break;
            case 82:
                cloud = ModulateCloud(0.92, cloudPercent, 0.76, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.94, precipRateMmH, precipMm, 0.80, 1.0);
                isShower = true;
                break;
            case 85:
                cloud = ModulateCloud(0.64, cloudPercent, 0.48, 0.86);
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.42, precipRateMmH, precipMm, 0.28, 0.58);
                isShower = true;
                break;
            case 86:
                cloud = ModulateCloud(0.86, cloudPercent, 0.70, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Snow;
                precipIntensity = ModulatePrecip(0.80, precipRateMmH, precipMm, 0.66, 0.96);
                isShower = true;
                break;

            // Thunderstorms: 95 (thunderstorm), 97 (heavy thunderstorm, NO hail), 96/99 (thunderstorm + hail)
            case 95:
                cloud = ModulateCloud(0.94, cloudPercent, 0.86, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.74, precipRateMmH, precipMm, 0.58, 0.92);
                hasThunder = true;
                windLevel = Math.Max(windLevel, 0.55);
                break;
            case 97:
                cloud = 1.0;
                cloudDark = true;
                precipKind = WeatherPrecipKind.Rain;
                precipIntensity = ModulatePrecip(0.96, precipRateMmH, precipMm, 0.84, 1.0);
                hasThunder = true;
                severeThunder = true;
                windLevel = Math.Max(windLevel, 0.75);
                break;
            case 96:
                cloud = ModulateCloud(0.95, cloudPercent, 0.86, 1.0);
                cloudDark = true;
                precipKind = WeatherPrecipKind.Hail;
                precipIntensity = ModulatePrecip(0.72, precipRateMmH, precipMm, 0.56, 0.88);
                hasThunder = true;
                windLevel = Math.Max(windLevel, 0.60);
                break;
            case 99:
                cloud = 1.0;
                cloudDark = true;
                precipKind = WeatherPrecipKind.Hail;
                precipIntensity = ModulatePrecip(0.98, precipRateMmH, precipMm, 0.84, 1.0);
                hasThunder = true;
                severeThunder = true;
                windLevel = Math.Max(windLevel, 0.80);
                break;

            default:
                // Unrecognized numeric WMO code: fall back to Unknown without faking clouds or rain.
                return new WeatherPhenomenon(0.0, false, WeatherPrecipKind.None, 0.0, false, false, false,
                    WeatherObscuration.None, 0.0, windLevel, windSign, thermal, IsUnknown: true);
        }

        // Enforce structural invariants (P2):
        if (precipKind == WeatherPrecipKind.None) precipIntensity = 0.0;
        else cloud = Math.Max(cloud, 0.45);
        if (obscuration == WeatherObscuration.None) obscurationDensity = 0.0;
        if (hasThunder) { cloud = Math.Max(cloud, 0.85); cloudDark = true; }

        return new WeatherPhenomenon(
            CloudCover: Math.Clamp(cloud, 0.0, 1.0),
            CloudDark: cloudDark,
            PrecipKind: precipKind,
            PrecipIntensity: Math.Clamp(precipIntensity, 0.0, 1.0),
            IsShower: isShower,
            HasThunder: hasThunder,
            SevereThunder: severeThunder,
            Obscuration: obscuration,
            ObscurationDensity: Math.Clamp(obscurationDensity, 0.0, 1.0),
            WindLevel: Math.Clamp(windLevel, 0.0, 1.0),
            WindSign: windSign,
            Thermal: thermal,
            IsUnknown: false);
    }

    private static WeatherThermalState ResolveThermal(double? tempC, double? feelsLikeC, string? conditionText)
    {
        if (conditionText is { Length: > 0 } text)
        {
            if (text.Contains("热", StringComparison.Ordinal) || text.Equals("Hot", StringComparison.OrdinalIgnoreCase))
                return WeatherThermalState.Hot;
            if (text.Contains("冷", StringComparison.Ordinal) || text.Equals("Cold", StringComparison.OrdinalIgnoreCase))
                return WeatherThermalState.Cold;
        }
        double? t = tempC is { } tv && double.IsFinite(tv) ? tv : null;
        double? f = feelsLikeC is { } fv && double.IsFinite(fv) ? fv : null;
        if (t >= 35.0 || f >= 37.0) return WeatherThermalState.Hot;
        if (t <= -10.0 || f <= -15.0) return WeatherThermalState.Cold;
        return WeatherThermalState.Normal;
    }

    private static double? FinitePercent(double? pct)
        => pct is { } v && double.IsFinite(v) ? Math.Clamp(v / 100.0, 0.0, 1.0) : null;

    private static double? FinitePositive(double? val)
        => val is { } v && double.IsFinite(v) && v > 0 ? v : null;

    private static double ModulateCloud(double baseValue, double? cloudPercent, double min, double max)
        => FinitePercent(cloudPercent) is { } cp ? Math.Clamp(baseValue * 0.45 + cp * 0.55, min, max) : baseValue;

    private static double ModulatePrecip(double baseValue, double? rateMmH, double? precipMm, double min, double max)
    {
        double? rate = FinitePositive(rateMmH) ?? FinitePositive(precipMm);
        if (rate is not { } r) return baseValue;
        double measured = RateToIntensity(r);
        return Math.Clamp(baseValue * 0.55 + measured * 0.45, min, max);
    }

    private static double RateToIntensity(double rateMmH)
        => Math.Clamp(0.20 + Math.Log(1.0 + rateMmH) / Math.Log(26.0) * 0.80, 0.20, 1.0);

    private static double ModulateVisibility(double baseValue, double? visibilityKm, double min, double max)
    {
        if (visibilityKm is not { } vis || !double.IsFinite(vis) || vis < 0) return baseValue;
        // 0.1 km -> ~1.0, 1 km -> ~0.78, 5 km -> ~0.46, 15+ km -> ~0.20
        double measured = Math.Clamp(1.0 - Math.Log(1.0 + vis) / Math.Log(22.0), 0.15, 1.0);
        return Math.Clamp(baseValue * 0.55 + measured * 0.45, min, max);
    }

    private static double ModulateHaze(double baseValue, double? visibilityKm, int? aqi)
    {
        double value = ModulateVisibility(baseValue, visibilityKm, 0.35, 0.96);
        if (aqi is { } idx and > 0)
        {
            double aqiFactor = Math.Clamp((idx - 50.0) / 250.0, 0.25, 1.0);
            value = Math.Clamp(value * 0.65 + aqiFactor * 0.35, 0.35, 0.98);
        }
        return value;
    }

    private static WeatherPrecipKind ParsePrecipType(string? precipType, double? tempC) => (precipType ?? "").Trim().ToLowerInvariant() switch
    {
        "snow" => WeatherPrecipKind.Snow,
        "mixed" or "sleet" => WeatherPrecipKind.Sleet,
        "ice" or "freezing_rain" => WeatherPrecipKind.FreezingRain,
        "hail" => WeatherPrecipKind.Hail,
        "rain" => WeatherPrecipKind.Rain,
        _ => tempC is <= 0.5 ? WeatherPrecipKind.Snow : WeatherPrecipKind.Rain
    };

    /// <summary>
    /// Pure-math NOAA simplified solar elevation check for daytime when sunrise/sunset are unavailable
    /// (e.g., background current-only polls). Handles polar day and polar night without NaN.
    /// </summary>
    public static bool SolarIsDay(double latitude, double longitude, DateTimeOffset utcNow)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude))
            return utcNow.ToLocalTime().Hour is >= 6 and < 18;
        var utc = utcNow.UtcDateTime;
        int dayOfYear = utc.DayOfYear;
        double fractionalYear = 2.0 * Math.PI / 365.0 * (dayOfYear - 1 + (utc.Hour - 12.0 + utc.Minute / 60.0) / 24.0);
        double eqTime = 229.18 * (0.000075
            + 0.001868 * Math.Cos(fractionalYear) - 0.032077 * Math.Sin(fractionalYear)
            - 0.014615 * Math.Cos(2 * fractionalYear) - 0.040849 * Math.Sin(2 * fractionalYear));
        double decl = 0.006918
            - 0.399912 * Math.Cos(fractionalYear) + 0.070257 * Math.Sin(fractionalYear)
            - 0.006758 * Math.Cos(2 * fractionalYear) + 0.000907 * Math.Sin(2 * fractionalYear)
            - 0.002697 * Math.Cos(3 * fractionalYear) + 0.00148 * Math.Sin(3 * fractionalYear);
        double trueSolarMinutes = (utc.Hour * 60.0 + utc.Minute + utc.Second / 60.0 + eqTime + 4.0 * longitude) % 1440.0;
        if (trueSolarMinutes < 0) trueSolarMinutes += 1440.0;
        double hourAngleRad = (trueSolarMinutes / 4.0 - 180.0) * Math.PI / 180.0;
        double latRad = Math.Clamp(latitude, -89.9, 89.9) * Math.PI / 180.0;
        double sinElev = Math.Sin(latRad) * Math.Sin(decl) + Math.Cos(latRad) * Math.Cos(decl) * Math.Cos(hourAngleRad);
        // Standard sunrise/sunset geometric center threshold including atmospheric refraction (-0.833 deg).
        return sinElev >= -0.01454;
    }
}

/// <summary>
/// Full scene parameters fed to the parametric dot-matrix sky renderer.
/// </summary>
public readonly record struct WeatherSceneParams(
    WeatherPhenomenon Sky,
    double LocalHour,
    double Sunrise,
    double Sunset,
    bool IsDay,
    double MoonPhase)
{
    public WeatherTerrainProfile Terrain { get; init; } = WeatherTerrainProfile.Default;
}
