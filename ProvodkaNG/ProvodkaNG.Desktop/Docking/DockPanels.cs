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
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
    }
}

public sealed class InclinometryTool : Tool
{
    public MainWindowViewModel Main { get; }

    public InclinometryTool(MainWindowViewModel main)
    {
        Main = main;
        Id = "InclinometryTool";
        Title = "Параметры телеметрии";
        CanClose = true;
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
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
        CanDockAsDocument = false;
    }
}

public sealed class SurveyTableDocument : Document
{
    public MainWindowViewModel Main { get; }

    public SurveyTableDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "SurveyTableDoc";
        Title = "Таблицы замеров";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}

public sealed class LogChartDocument : Document
{
    public MainWindowViewModel Main { get; }

    public LogChartDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "LogChartDoc";
        Title = "Каротаж (Log)";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}

public sealed class WitsmlProjectDocument : Document
{
    public MainWindowViewModel Main { get; }

    public WitsmlProjectDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "WitsmlProjectDoc";
        Title = "Документы WITSML";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}

public sealed class EventLogDocument : Document
{
    public MainWindowViewModel Main { get; }

    public EventLogDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "EventLogDoc";
        Title = "Журнал событий";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}


public sealed class CurrentMeasurementsDocument : Document
{
    public MainWindowViewModel Main { get; }

    public CurrentMeasurementsDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "CurrentMeasurementsDoc";
        Title = "Текущие замеры";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}

public sealed class TrajectoryDocument : Document
{
    public MainWindowViewModel Main { get; }

    public TrajectoryDocument(MainWindowViewModel main)
    {
        Main = main;
        Id = "TrajectoryDoc";
        Title = "Траектория и прогноз";
        CanClose = true;
        CanPin = false;
        CanFloat = true;
    }
}
