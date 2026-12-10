using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FluxDM.Engine;

namespace FluxDM;

public partial class SchedulerDialog : Window
{
    private string? _selectedQueueId;

    public SchedulerDialog() : this(null) { }

    public SchedulerDialog(string? initialQueueId)
    {
        InitializeComponent();
        ThemeManager.AttachWindow(this);

        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        CloseBtn.Click += (_, _) => Close();
        DoneBtn.Click += (_, _) => Close();

        QueueListBox.SelectionChanged += OnQueueSelectionChanged;
        CreateQueueBtn.Click += OnCreateQueueClick;
        DeleteQueueBtn.Click += OnDeleteQueueClick;
        SaveBtn.Click += OnSaveClick;
        StartNowBtn.Click += OnStartNowClick;
        StopNowBtn.Click += OnStopNowClick;

        StartSchedCheck.IsCheckedChanged += (_, _) => UpdateScheduleInputStates();
        StopSchedCheck.IsCheckedChanged += (_, _) => UpdateScheduleInputStates();

        ReloadQueueList(initialQueueId ?? DownloadQueue.MainQueueId);
    }

    private void ReloadQueueList(string? selectId)
    {
        List<DownloadQueue> queues = DownloadManager.Instance.GetQueues();
        QueueListBox.Items.Clear();

        ListBoxItem? toSelect = null;
        foreach (var q in queues)
        {
            string badge = q.ScheduleEnabled ? $"  [{q.StartHour:00}:{q.StartMinute:00}]" : string.Empty;
            var item = new ListBoxItem
            {
                Content = q.Name + badge,
                Tag = q.Id,
                FontSize = 12
            };
            QueueListBox.Items.Add(item);

            if (string.Equals(q.Id, selectId, StringComparison.OrdinalIgnoreCase))
                toSelect = item;
        }

        if (toSelect == null && QueueListBox.Items.Count > 0)
            toSelect = QueueListBox.Items[0] as ListBoxItem;

        QueueListBox.SelectedItem = toSelect;
    }

    private void OnQueueSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (QueueListBox.SelectedItem is not ListBoxItem lbi || lbi.Tag is not string qid)
        {
            _selectedQueueId = null;
            return;
        }

        var q = DownloadManager.Instance.GetQueueById(qid);
        if (q == null) return;

        _selectedQueueId = q.Id;
        bool isMain = string.Equals(q.Id, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase);

        QueueNameBox.Text = q.Name;
        QueueNameBox.IsEnabled = !isMain;
        DeleteQueueBtn.IsEnabled = !isMain;
        MaxConcBox.Value = q.MaxConcurrent;

        StartSchedCheck.IsChecked = q.ScheduleEnabled;
        StartHourBox.Value = q.StartHour;
        StartMinBox.Value = q.StartMinute;

        StopSchedCheck.IsChecked = q.StopEnabled;
        StopHourBox.Value = q.StopHour;
        StopMinBox.Value = q.StopMinute;

        DaySun.IsChecked = (q.DaysMask & (1 << 0)) != 0;
        DayMon.IsChecked = (q.DaysMask & (1 << 1)) != 0;
        DayTue.IsChecked = (q.DaysMask & (1 << 2)) != 0;
        DayWed.IsChecked = (q.DaysMask & (1 << 3)) != 0;
        DayThu.IsChecked = (q.DaysMask & (1 << 4)) != 0;
        DayFri.IsChecked = (q.DaysMask & (1 << 5)) != 0;
        DaySat.IsChecked = (q.DaysMask & (1 << 6)) != 0;

        int totalInQ = DownloadManager.Instance.CountInQueue(q.Id);
        QueueItemsCountText.Text = totalInQ == 1 ? "1 item" : $"{totalInQ} items";

        FeedbackText.Text = string.Empty;
        UpdateScheduleInputStates();
    }

    private void UpdateScheduleInputStates()
    {
        bool startOn = StartSchedCheck.IsChecked == true;
        bool stopOn = StopSchedCheck.IsChecked == true;
        bool anySched = startOn || stopOn;

        StartHourBox.IsEnabled = startOn;
        StartMinBox.IsEnabled = startOn;
        StopHourBox.IsEnabled = stopOn;
        StopMinBox.IsEnabled = stopOn;

        DaySun.IsEnabled = anySched;
        DayMon.IsEnabled = anySched;
        DayTue.IsEnabled = anySched;
        DayWed.IsEnabled = anySched;
        DayThu.IsEnabled = anySched;
        DayFri.IsEnabled = anySched;
        DaySat.IsEnabled = anySched;
    }

    private void OnCreateQueueClick(object? sender, RoutedEventArgs e)
    {
        string name = NewQueueNameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            FeedbackText.Text = "Enter a name for the new queue first.";
            return;
        }

        var created = DownloadManager.Instance.CreateQueue(name, maxConcurrent: 2);
        NewQueueNameBox.Text = string.Empty;
        ReloadQueueList(created.Id);
        FeedbackText.Text = $"Created queue \"{created.Name}\".";
    }

    private async void OnDeleteQueueClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedQueueId)) return;
        if (string.Equals(_selectedQueueId, DownloadQueue.MainQueueId, StringComparison.OrdinalIgnoreCase)) return;

        var q = DownloadManager.Instance.GetQueueById(_selectedQueueId);
        if (q == null) return;

        int itemCount = DownloadManager.Instance.CountInQueue(q.Id);
        var dlg = new DeleteQueueDialog(q.Name, itemCount);
        var choice = await dlg.ShowDialog<DeleteQueueChoice?>(this);
        if (choice == null || !choice.Confirmed) return;

        if (DownloadManager.Instance.DeleteQueue(q.Id, choice.PermanentlyDeleteDownloads))
        {
            ReloadQueueList(DownloadQueue.MainQueueId);
            FeedbackText.Text = choice.PermanentlyDeleteDownloads
                ? $"Deleted \"{q.Name}\" and permanently removed its downloads."
                : $"Deleted \"{q.Name}\". Downloads moved to Main Queue.";
        }
    }

    private void SaveCurrentQueue()
    {
        if (string.IsNullOrWhiteSpace(_selectedQueueId)) return;
        var q = DownloadManager.Instance.GetQueueById(_selectedQueueId);
        if (q == null) return;

        int mask = 0;
        if (DaySun.IsChecked == true) mask |= 1 << 0;
        if (DayMon.IsChecked == true) mask |= 1 << 1;
        if (DayTue.IsChecked == true) mask |= 1 << 2;
        if (DayWed.IsChecked == true) mask |= 1 << 3;
        if (DayThu.IsChecked == true) mask |= 1 << 4;
        if (DayFri.IsChecked == true) mask |= 1 << 5;
        if (DaySat.IsChecked == true) mask |= 1 << 6;
        if (mask == 0) mask = 127;

        q.Name = string.IsNullOrWhiteSpace(QueueNameBox.Text) ? q.Name : QueueNameBox.Text.Trim();
        q.MaxConcurrent = MaxConcBox.Value;
        q.ScheduleEnabled = StartSchedCheck.IsChecked == true;
        q.StartHour = StartHourBox.Value;
        q.StartMinute = StartMinBox.Value;
        q.StopEnabled = StopSchedCheck.IsChecked == true;
        q.StopHour = StopHourBox.Value;
        q.StopMinute = StopMinBox.Value;
        q.DaysMask = mask;

        DownloadManager.Instance.UpdateQueue(q);
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        SaveCurrentQueue();
        ReloadQueueList(_selectedQueueId);
        FeedbackText.Text = "Queue settings saved.";
    }

    private void OnStartNowClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedQueueId)) return;
        SaveCurrentQueue();
        DownloadManager.Instance.StartQueue(_selectedQueueId);
        FeedbackText.Text = "Queue started.";
    }

    private void OnStopNowClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_selectedQueueId)) return;
        DownloadManager.Instance.StopQueue(_selectedQueueId);
        FeedbackText.Text = "Queue stopped.";
    }
}
