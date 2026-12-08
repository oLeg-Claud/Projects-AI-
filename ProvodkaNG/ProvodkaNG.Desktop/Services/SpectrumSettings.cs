namespace ProvodkaNG.Desktop.Services;

public enum SpectrumDisplayMode
{
    Spectrum = 0,
    Spectrogram = 1,
    Combined = 2
}

public enum SpectrumSignalSource
{
    Filtered = 0,
    Raw = 1
}

public enum SpectrogramPalette
{
    Inferno = 0,
    Viridis = 1,
    Turbo = 2,
    Grayscale = 3
}

/// <summary>
/// One horizontal time slice of the real-time STFT spectrogram.
/// Stores its own sample rate so changing FFT size or sample rate preserves frequency alignment.
/// </summary>
public sealed record SpectrogramSlice(
    double SampleRateHz,
    float[] MagnitudesDb,
    double TimestampSec);

/// <summary>
/// Serialization, normalization, and 256-step BGRA color lookup tables for Spectrum / Spectrogram visualization.
/// </summary>
public static class SpectrumSettingsHelper
{
    public const int DefaultFftSize = 512;
    public const int MaxFftSize = 2048;
    public const double DefaultMaxFreqHz = 65.0;
    public const double DefaultFloorDb = -80.0;
    public const int DefaultHistoryRows = 240;

    public const string SpectrumKey = "Spectrum";
    public const string SpectrogramKey = "Spectrogram";
    public const string CombinedKey = "Combined";

    public const string FilteredKey = "Filtered";
    public const string RawKey = "Raw";

    public const string InfernoKey = "Inferno";
    public const string ViridisKey = "Viridis";
    public const string TurboKey = "Turbo";
    public const string GrayscaleKey = "Grayscale";

    private static readonly byte[] InfernoLut = BuildBgraLut(
    [
        (0.00,   0,   0,   4),
        (0.14,  27,  12,  65),
        (0.29,  74,  12, 107),
        (0.43, 120,  28, 109),
        (0.57, 165,  44,  96),
        (0.71, 207,  68,  70),
        (0.84, 237, 105,  37),
        (0.93, 251, 155,   6),
        (1.00, 252, 255, 164)
    ]);

    private static readonly byte[] ViridisLut = BuildBgraLut(
    [
        (0.00,  68,   1,  84),
        (0.16,  72,  40, 120),
        (0.33,  62,  74, 137),
        (0.50,  49, 104, 142),
        (0.66,  38, 130, 142),
        (0.80,  53, 183, 121),
        (0.92, 144, 215,  67),
        (1.00, 253, 231,  37)
    ]);

    private static readonly byte[] TurboLut = BuildBgraLut(
    [
        (0.00,  16,  20,  64),
        (0.14,  48,  68, 198),
        (0.29,  34, 150, 243),
        (0.45,  24, 214, 180),
        (0.60, 114, 238,  84),
        (0.75, 226, 218,  38),
        (0.88, 252, 128,  26),
        (1.00, 188,  24,  24)
    ]);

    private static readonly byte[] GrayscaleLut = BuildBgraLut(
    [
        (0.00,   8,  10,  14),
        (0.50, 128, 132, 138),
        (1.00, 250, 252, 255)
    ]);

    public static byte[] GetPaletteBgraLut(SpectrogramPalette palette) => palette switch
    {
        SpectrogramPalette.Viridis => ViridisLut,
        SpectrogramPalette.Turbo => TurboLut,
        SpectrogramPalette.Grayscale => GrayscaleLut,
        _ => InfernoLut
    };

    public static SpectrumDisplayMode ParseDisplayMode(string? stored)
    {
        if (string.Equals(stored, SpectrogramKey, StringComparison.OrdinalIgnoreCase))
            return SpectrumDisplayMode.Spectrogram;
        if (string.Equals(stored, CombinedKey, StringComparison.OrdinalIgnoreCase))
            return SpectrumDisplayMode.Combined;
        return SpectrumDisplayMode.Spectrum;
    }

    public static string ToStoredString(SpectrumDisplayMode mode) => mode switch
    {
        SpectrumDisplayMode.Spectrogram => SpectrogramKey,
        SpectrumDisplayMode.Combined => CombinedKey,
        _ => SpectrumKey
    };

    public static SpectrumSignalSource ParseSignalSource(string? stored)
    {
        if (string.Equals(stored, RawKey, StringComparison.OrdinalIgnoreCase))
            return SpectrumSignalSource.Raw;
        return SpectrumSignalSource.Filtered;
    }

    public static string ToStoredString(SpectrumSignalSource source)
        => source == SpectrumSignalSource.Raw ? RawKey : FilteredKey;

    public static SpectrogramPalette ParsePalette(string? stored)
    {
        if (string.Equals(stored, ViridisKey, StringComparison.OrdinalIgnoreCase))
            return SpectrogramPalette.Viridis;
        if (string.Equals(stored, TurboKey, StringComparison.OrdinalIgnoreCase))
            return SpectrogramPalette.Turbo;
        if (string.Equals(stored, GrayscaleKey, StringComparison.OrdinalIgnoreCase))
            return SpectrogramPalette.Grayscale;
        return SpectrogramPalette.Inferno;
    }

    public static string ToStoredString(SpectrogramPalette palette) => palette switch
    {
        SpectrogramPalette.Viridis => ViridisKey,
        SpectrogramPalette.Turbo => TurboKey,
        SpectrogramPalette.Grayscale => GrayscaleKey,
        _ => InfernoKey
    };

    public static int NormalizeFftSize(int fftSize) => fftSize switch
    {
        <= 256 => 256,
        <= 512 => 512,
        <= 1024 => 1024,
        _ => MaxFftSize
    };

    public static double NormalizeMaxFreqHz(double maxFreqHz)
    {
        if (!double.IsFinite(maxFreqHz) || maxFreqHz <= 0.0)
            return 0.0; // Full Fs/2
        if (maxFreqHz <= 35.0)
            return 25.0;
        if (maxFreqHz <= 90.0)
            return 65.0;
        return 125.0;
    }

    public static double NormalizeFloorDb(double floorDb)
    {
        if (!double.IsFinite(floorDb))
            return DefaultFloorDb;
        if (floorDb >= -50.0)
            return -40.0;
        if (floorDb >= -70.0)
            return -60.0;
        if (floorDb >= -90.0)
            return -80.0;
        return -100.0;
    }

    public static int NormalizeHistoryRows(int rows) => rows switch
    {
        <= 160 => 120,
        <= 340 => 240,
        _ => 480
    };

    private static byte[] BuildBgraLut((double Pos, byte R, byte G, byte B)[] stops)
    {
        byte[] lut = new byte[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            double t = i / 255.0;
            int seg = 0;
            while (seg + 1 < stops.Length - 1 && t > stops[seg + 1].Pos)
                seg++;

            var a = stops[seg];
            var b = stops[seg + 1];
            double span = Math.Max(1e-9, b.Pos - a.Pos);
            double u = Math.Clamp((t - a.Pos) / span, 0.0, 1.0);

            byte r = (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * u), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * u), 0, 255);
            byte bl = (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * u), 0, 255);

            int offset = i * 4;
            lut[offset] = bl;     // B
            lut[offset + 1] = g;  // G
            lut[offset + 2] = r;  // R
            lut[offset + 3] = 255; // A
        }
        return lut;
    }
}
