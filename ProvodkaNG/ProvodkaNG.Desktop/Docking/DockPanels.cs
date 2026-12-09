using Dock.Model.Mvvm.Controls;
using ProvodkaNG.Desktop.ViewModels;

namespace ProvodkaNG.Desktop.Docking;

public sealed class UsoControlTool : Tool
{
    public MainWindowViewModel Main { get; }

    public UsoControlTool(MainWindowViewModel main)
    {
        Main = main;
        Id = "UsoControlTool";
        Title = "УСО32 и ЦОС";
        CanClose = true;
    }
}

public sealed class OscilloscopeDocument : Tool
{
    public MainWindowViewModel Main { get; }

    public OscilloscopeDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "OscilloscopeDoc";
        Title = "Осциллограф";
        CanClose = true;
    }
}

public sealed class SpectrumDocument : Tool
{
    public MainWindowViewModel Main { get; }

    public SpectrumDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "SpectrumDoc";
        Title = "Спектр";
        CanClose = true;
    }
}

public sealed class SyncCorrelationDocument : Tool
{
    public MainWindowViewModel Main { get; }

    public SyncCorrelationDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "SyncCorrelationDoc";
        Title = "Корреляция СП";
        CanClose = true;
    }
}

public sealed class CorrelationDocument : Tool
{
    public MainWindowViewModel Main { get; }

    public CorrelationDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "CorrelationDoc";
        Title = "Корреляция кодов";
        CanClose = true;
    }
}

public sealed class InclinometryTool : Tool
{
    public MainWindowViewModel Main { get; }

    public InclinometryTool(MainWindowViewModel main)
    {
        Main = main;
        Id = "InclinometryTool";
        Title = "Инклинометрия и НДМ";
        CanClose = true;
    }
}

public sealed class VectorsTool : Tool
{
    public MainWindowViewModel Main { get; }

    public VectorsTool(MainWindowViewModel main)
    {
        Main = main;
        Id = "VectorsTool";
        Title = "Векторы";
        CanClose = true;
    }
}

public sealed class ToolfaceTool : Tool
{
    public MainWindowViewModel Main { get; }

    public ToolfaceTool(MainWindowViewModel main)
    {
        Main = main;
        Id = "ToolfaceTool";
        Title = "Отклонитель";
        CanClose = true;
    }
}
