using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProvodkaNG.Core.Protocols.Geomash;

namespace ProvodkaNG.Desktop.ViewModels;

public partial class MainWindowViewModel
{
    public FidPlot Fid1 { get; } = new(1, 9);
    public FidPlot Fid3 { get; } = new(3, 6);
    public FidPlot Fid6 { get; } = new(6, 2);
    private FidPlot[] FidPlots => [Fid1, Fid3, Fid6];

    private void AddFidPacket(GeomashPacket packet, bool replay)
    {
        var plot = packet.Fid switch { 1 => Fid1, 3 => Fid3, 6 => Fid6, _ => null };
        plot?.Add(packet, replay);
    }
}

public sealed partial class FidChannel(string name, int index) : ObservableObject
{
    public string Name { get; } = name;
    public int Index { get; } = index;
    [ObservableProperty] private bool _enabled = true;
}

public sealed record FidSample(int Number, int[] Values, string Quality, int Repeats)
{
    public bool Valid => Quality == "OK";
}

public sealed partial class FidPlot : ObservableObject
{
    private readonly List<FidSample>[] _history = [new(), new()];
    private readonly int[] _counts = new int[2];
    public FidChannel[] Channels { get; }
    public string[] Sources { get; } = ["Прибор", "Тест"];
    public int[] Windows { get; } = [10, 30, 100, 300, 1000];
    [ObservableProperty] private int _sourceIndex;
    [ObservableProperty] private int _window = 30;
    [ObservableProperty] private bool _autoScale = true;
    [ObservableProperty] private bool _showErrors;
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private int _revision;
    private string _file = "Запустите эталон через меню «Файл»";
    public FidSample[] Samples { get; private set; } = [];
    public FidChannel[] VisibleChannels => Channels.Where(c => c.Enabled).ToArray();
    public double PlotHeight => Math.Max(120, VisibleChannels.Length * 70 + 30);
    public string Summary => $"{(SourceIndex == 1 ? _file : "Прибор")}   ·   В окне {Samples.Length}   ·   Ошибок {Samples.Count(s => !s.Valid)}   ·   Повторов {Samples.Sum(s => s.Repeats)}";

    public FidPlot(int fid, int count)
    {
        Channels = Enumerable.Range(0, count + (fid == 1 ? 0 : 1))
            .Select(i => new FidChannel(i == count ? "Поле 5 бит" : $"Ch{i + 1}", i)).ToArray();
        foreach (var channel in Channels) channel.PropertyChanged += (_, _) => Refresh();
    }

    public void BeginReplay(string name)
    {
        _history[1].Clear();
        _counts[1] = 0;
        _file = name;
        SourceIndex = 1;
        Refresh();
    }

    public void Add(GeomashPacket packet, bool replay)
    {
        int index = replay ? 1 : 0;
        var list = _history[index];
        int[] values = packet.StatusRaw is int status ? [.. packet.ChannelsRaw, status] : packet.ChannelsRaw;
        var faults = new List<string>();
        if (!packet.CrcValid) faults.Add("CRC16");
        if (!packet.PaddingValid) faults.Add("Padding");
        if (packet.SourceError) faults.Add(replay ? "CRC32" : "Источник");
        list.Add(new(++_counts[index], values, faults.Count == 0 ? "OK" : string.Join(" + ", faults), packet.RepeatedBlocks));
        if (list.Count > 1000) list.RemoveAt(0);
        if (SourceIndex == index) Refresh();
    }

    partial void OnSourceIndexChanged(int value) => Refresh();
    partial void OnWindowChanged(int value) => Refresh();
    partial void OnAutoScaleChanged(bool value) => Refresh();
    partial void OnShowErrorsChanged(bool value) => Refresh();
    partial void OnShowGridChanged(bool value) => Refresh();
    [RelayCommand]
    private void ResetPlot()
    {
        foreach (var channel in Channels) channel.Enabled = true;
        Window = 30;
        AutoScale = ShowGrid = true;
        ShowErrors = false;
    }

    private void Refresh()
    {
        Samples = _history[SourceIndex == 1 ? 1 : 0].TakeLast(Window).ToArray();
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(PlotHeight));
        Revision++;
    }
}
