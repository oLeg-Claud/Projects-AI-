using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using ProvodkaNG.Core.Models;
using ProvodkaNG.Core.Native;

namespace ProvodkaNG.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    // OBOR mode 0 is the conventional ZTS generator-speed word. Other service
    // modes carry temperature, supply voltage, etc.; the native ABI intentionally
    // holds its previous RpmZts value (initially zero) across those frames.
    // Never present that initial/invalid zero as an actual measurement.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneratorRpmDisplay))]
    private int? _generatorRpm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GeneratorRpmDisplay))]
    private bool _generatorRpmHeld;

    [ObservableProperty]
    private string _generatorRpmStatusText = "Ожидание достоверного сервисного пакета «обороты» (режим 0).";

    private int _generatorRpmFrameNumber;
    private int _generatorRpmReliability;

    public string GeneratorRpmDisplay => GeneratorRpm is int rpm
        ? rpm.ToString(CultureInfo.InvariantCulture) + (GeneratorRpmHeld ? " (посл.)" : "")
        : "—";

    // Five two-bit fragments in wire order, matching the native decoder and
    // ZBT-AMK set_OBOR for each supported ZTS format. FIRST_KOD is slot 0.
    private static int[]? GeneratorRpmSlots(DspFrameFormat format) => format switch
    {
        DspFrameFormat.StdGk => [1, 3, 8, 12, 14],
        DspFrameFormat.GkRetr => [2, 4, 9, 14, 16],
        DspFrameFormat.NdmGkRetr => [2, 4, 6, 8, 10],
        DspFrameFormat.Std => [1, 6, 10, 15, 19],
        DspFrameFormat.StdRetr => [2, 7, 12, 17, 22],
        _ => null
    };

    internal static bool TryGetGeneratorRpm(FrameSnapshot frame, int threshold, out int rpm, out int reliability)
    {
        rpm = 0;
        reliability = 0;
        var slots = GeneratorRpmSlots(frame.FormatId);
        if (slots is null || frame.ServiceMode != 0 || frame.CrcValid == 0 ||
            frame.Vectors5Bit.Length == 0 || frame.Reliabilities.Length == 0 ||
            (frame.Vectors5Bit[0] & 0x0F) != 0)
            return false;

        // Verify the actual header and all service fragments, not just
        // frame.ServiceMode (it may be held after a rejected header).
        if (frame.Vectors5Bit[0] > 31) return false;
        int minRel = frame.Reliabilities[0];
        int raw = 0;
        foreach (int i in slots)
        {
            if ((uint)i >= (uint)frame.Vectors5Bit.Length ||
                (uint)i >= (uint)frame.Reliabilities.Length || frame.Vectors5Bit[i] > 31)
                return false;
            minRel = Math.Min(minRel, frame.Reliabilities[i]);
            raw = (raw << 2) | ((frame.Vectors5Bit[i] >> 3) & 3);
        }

        // Raw reconstruction is a consistency check ONLY. Use the existing
        // RpmZts field/units from the ABI; reject a stale or mismapped value.
        if (minRel < Math.Max(1, threshold) || frame.RpmZts != raw * 20)
            return false;

        rpm = frame.RpmZts; // a reliably encoded zero is a genuine zero
        reliability = minRel;
        return true;
    }

    private void UpdateGeneratorRpm(FrameSnapshot frame)
    {
        // Reject queued callbacks from a previous format after a UI format switch.
        if (frame.FormatId != SelectedFormat.Format) return;

        if (GeneratorRpmSlots(frame.FormatId) is null)
        {
            ResetGeneratorRpm("В выбранном формате обороты генератора не декодируются.");
            return;
        }

        if (TryGetGeneratorRpm(frame, DcpThreshold, out int rpm, out int rel))
        {
            _generatorRpmFrameNumber = frame.FrameNumber;
            _generatorRpmReliability = rel;
            GeneratorRpm = rpm;
            GeneratorRpmHeld = false;
            GeneratorRpmStatusText = $"Обороты генератора: {rpm} об/мин · кадр {frame.FrameNumber} · достоверность {rel}%.";
        }
        else if (GeneratorRpm is int last)
        {
            GeneratorRpmHeld = true;
            GeneratorRpmStatusText =
                $"Последнее достоверное значение: {last} об/мин · кадр {_generatorRpmFrameNumber}. " +
                "Текущий кадр не содержит достоверного пакета оборотов (режим 0).";
        }
        else
        {
            GeneratorRpmStatusText = "Обороты генератора не получены. Ожидание достоверного служебного пакета (режим 0).";
        }
    }

    private void ResetGeneratorRpm(string? reason = null)
    {
        GeneratorRpm = null;
        GeneratorRpmHeld = false;
        _generatorRpmFrameNumber = 0;
        _generatorRpmReliability = 0;
        GeneratorRpmStatusText = reason ??
            (SelectedFormat is not null && GeneratorRpmSlots(SelectedFormat.Format) is null
                ? "В выбранном формате обороты генератора не декодируются."
                : "Ожидание достоверного служебного пакета «обороты» (режим 0).");
    }

    partial void OnIsConnectedChanged(bool value)
    {
        if (!value)
        {
            ResetGeneratorRpm("Нет соединения с УСО32; обороты генератора не получены.");
            ResetCurrentMeasurementService();
        }
    }
}
