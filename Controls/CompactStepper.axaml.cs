using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace FluxDM.Controls;

public partial class CompactStepper : UserControl
{
    public static readonly StyledProperty<int> ValueProperty =
        AvaloniaProperty.Register<CompactStepper, int>(nameof(Value), 0);

    public static readonly StyledProperty<int> MinimumProperty =
        AvaloniaProperty.Register<CompactStepper, int>(nameof(Minimum), 0);

    public static readonly StyledProperty<int> MaximumProperty =
        AvaloniaProperty.Register<CompactStepper, int>(nameof(Maximum), 100);

    public static readonly StyledProperty<int> IncrementProperty =
        AvaloniaProperty.Register<CompactStepper, int>(nameof(Increment), 1);

    public static readonly StyledProperty<string> FormatStringProperty =
        AvaloniaProperty.Register<CompactStepper, string>(nameof(FormatString), "0");

    private bool _syncing;

    public event Action<int>? ValueChanged;

    public int Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, Math.Clamp(value, Minimum, Maximum));
    }

    public int Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public int Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public int Increment
    {
        get => GetValue(IncrementProperty);
        set => SetValue(IncrementProperty, Math.Max(1, value));
    }

    public string FormatString
    {
        get => GetValue(FormatStringProperty);
        set => SetValue(FormatStringProperty, value);
    }

    public CompactStepper()
    {
        InitializeComponent();

        UpBtn.Click += (_, _) => Value = Math.Clamp(Value + Increment, Minimum, Maximum);
        DownBtn.Click += (_, _) => Value = Math.Clamp(Value - Increment, Minimum, Maximum);

        InputBox.LostFocus += (_, _) => CommitText();
        InputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Up)
            {
                Value = Math.Clamp(Value + Increment, Minimum, Maximum);
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
            {
                Value = Math.Clamp(Value - Increment, Minimum, Maximum);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                CommitText();
            }
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == ValueProperty)
            {
                SyncText();
                ValueChanged?.Invoke(Value);
            }
            else if (e.Property == FormatStringProperty)
            {
                SyncText();
            }
            else if (e.Property == MinimumProperty || e.Property == MaximumProperty)
            {
                int clamped = Math.Clamp(Value, Minimum, Maximum);
                if (clamped != Value) Value = clamped;
                else SyncText();
            }
        };

        SyncText();
    }

    private void CommitText()
    {
        if (int.TryParse(InputBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            Value = Math.Clamp(parsed, Minimum, Maximum);
        }
        SyncText();
    }

    private void SyncText()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            string fmt = string.IsNullOrWhiteSpace(FormatString) ? "0" : FormatString;
            InputBox.Text = Value.ToString(fmt, CultureInfo.InvariantCulture);
        }
        finally
        {
            _syncing = false;
        }
    }
}
