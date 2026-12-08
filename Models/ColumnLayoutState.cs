using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FluxDM.Engine;

namespace FluxDM.Models;

public sealed class ColumnLayoutState : INotifyPropertyChanged
{
    private double _nameWidth = 290;
    private double _sizeWidth = 88;
    private double _progressWidth = 124;
    private double _statusWidth = 118;
    private double _speedWidth = 92;
    private double _etaWidth = 80;
    private double _queueWidth = 110;
    private double _categoryWidth = 96;
    private double _sourceWidth = 78;
    private double _dateAddedWidth = 132;
    private double _saveDirWidth = 190;
    private double _urlWidth = 240;

    private bool _showSize = true;
    private bool _showProgress = true;
    private bool _showStatus = true;
    private bool _showSpeed = true;
    private bool _showEta = true;
    private bool _showQueue;
    private bool _showCategory;
    private bool _showSource;
    private bool _showDateAdded;
    private bool _showSaveDir;
    private bool _showUrl;

    public double NameWidth { get => _nameWidth; set => SetField(ref _nameWidth, Math.Clamp(value, 110, 900)); }
    public double SizeWidth { get => _sizeWidth; set => SetField(ref _sizeWidth, Math.Clamp(value, 55, 300)); }
    public double ProgressWidth { get => _progressWidth; set => SetField(ref _progressWidth, Math.Clamp(value, 64, 320)); }
    public double StatusWidth { get => _statusWidth; set => SetField(ref _statusWidth, Math.Clamp(value, 65, 360)); }
    public double SpeedWidth { get => _speedWidth; set => SetField(ref _speedWidth, Math.Clamp(value, 60, 260)); }
    public double EtaWidth { get => _etaWidth; set => SetField(ref _etaWidth, Math.Clamp(value, 55, 220)); }
    public double QueueWidth { get => _queueWidth; set => SetField(ref _queueWidth, Math.Clamp(value, 65, 260)); }
    public double CategoryWidth { get => _categoryWidth; set => SetField(ref _categoryWidth, Math.Clamp(value, 60, 240)); }
    public double SourceWidth { get => _sourceWidth; set => SetField(ref _sourceWidth, Math.Clamp(value, 55, 200)); }
    public double DateAddedWidth { get => _dateAddedWidth; set => SetField(ref _dateAddedWidth, Math.Clamp(value, 90, 280)); }
    public double SaveDirWidth { get => _saveDirWidth; set => SetField(ref _saveDirWidth, Math.Clamp(value, 90, 500)); }
    public double UrlWidth { get => _urlWidth; set => SetField(ref _urlWidth, Math.Clamp(value, 100, 600)); }

    public bool ShowSize { get => _showSize; set => SetField(ref _showSize, value); }
    public bool ShowProgress { get => _showProgress; set => SetField(ref _showProgress, value); }
    public bool ShowStatus { get => _showStatus; set => SetField(ref _showStatus, value); }
    public bool ShowSpeed { get => _showSpeed; set => SetField(ref _showSpeed, value); }
    public bool ShowEta { get => _showEta; set => SetField(ref _showEta, value); }
    public bool ShowQueue { get => _showQueue; set => SetField(ref _showQueue, value); }
    public bool ShowCategory { get => _showCategory; set => SetField(ref _showCategory, value); }
    public bool ShowSource { get => _showSource; set => SetField(ref _showSource, value); }
    public bool ShowDateAdded { get => _showDateAdded; set => SetField(ref _showDateAdded, value); }
    public bool ShowSaveDir { get => _showSaveDir; set => SetField(ref _showSaveDir, value); }
    public bool ShowUrl { get => _showUrl; set => SetField(ref _showUrl, value); }

    public void LoadFrom(AppSettingsData s)
    {
        NameWidth = s.ColNameWidth;
        SizeWidth = s.ColSizeWidth;
        ProgressWidth = s.ColProgressWidth;
        StatusWidth = s.ColStatusWidth;
        SpeedWidth = s.ColSpeedWidth;
        EtaWidth = s.ColEtaWidth;
        QueueWidth = s.ColQueueWidth;
        CategoryWidth = s.ColCategoryWidth;
        SourceWidth = s.ColSourceWidth;
        DateAddedWidth = s.ColDateAddedWidth;
        SaveDirWidth = s.ColSaveDirWidth;
        UrlWidth = s.ColUrlWidth;

        ShowSize = s.ShowColSize;
        ShowProgress = s.ShowColProgress;
        ShowStatus = s.ShowColStatus;
        ShowSpeed = s.ShowColSpeed;
        ShowEta = s.ShowColEta;
        ShowQueue = s.ShowColQueue;
        ShowCategory = s.ShowColCategory;
        ShowSource = s.ShowColSource;
        ShowDateAdded = s.ShowColDateAdded;
        ShowSaveDir = s.ShowColSaveDir;
        ShowUrl = s.ShowColUrl;
    }

    public void SaveTo(AppSettingsData s)
    {
        s.ColNameWidth = NameWidth;
        s.ColSizeWidth = SizeWidth;
        s.ColProgressWidth = ProgressWidth;
        s.ColStatusWidth = StatusWidth;
        s.ColSpeedWidth = SpeedWidth;
        s.ColEtaWidth = EtaWidth;
        s.ColQueueWidth = QueueWidth;
        s.ColCategoryWidth = CategoryWidth;
        s.ColSourceWidth = SourceWidth;
        s.ColDateAddedWidth = DateAddedWidth;
        s.ColSaveDirWidth = SaveDirWidth;
        s.ColUrlWidth = UrlWidth;

        s.ShowColSize = ShowSize;
        s.ShowColProgress = ShowProgress;
        s.ShowColStatus = ShowStatus;
        s.ShowColSpeed = ShowSpeed;
        s.ShowColEta = ShowEta;
        s.ShowColQueue = ShowQueue;
        s.ShowColCategory = ShowCategory;
        s.ShowColSource = ShowSource;
        s.ShowColDateAdded = ShowDateAdded;
        s.ShowColSaveDir = ShowSaveDir;
        s.ShowColUrl = ShowUrl;
    }

    public void ResetDefaults()
    {
        NameWidth = 290;
        SizeWidth = 88;
        ProgressWidth = 124;
        StatusWidth = 118;
        SpeedWidth = 92;
        EtaWidth = 80;
        QueueWidth = 110;
        CategoryWidth = 96;
        SourceWidth = 78;
        DateAddedWidth = 132;
        SaveDirWidth = 190;
        UrlWidth = 240;

        ShowSize = true;
        ShowProgress = true;
        ShowStatus = true;
        ShowSpeed = true;
        ShowEta = true;
        ShowQueue = false;
        ShowCategory = false;
        ShowSource = false;
        ShowDateAdded = false;
        ShowSaveDir = false;
        ShowUrl = false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
