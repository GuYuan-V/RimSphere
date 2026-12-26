using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace CoopDesk;

public partial class ParameterRow : UserControl
{
    private static readonly int[] Rates = [64, 96, 128, 160, 192, 224, 256, 320, 384, 448, 512, 640, 768, 896,
        1000, 1500, 2000, 3000, 4000, 5000, 8000, 10000, 15000, 20000, 30000, 50000, 75000, 100000, 0];
    private bool _updating, _rate;
    private int _maximum;
    public int Value { get; private set; }
    public event Action? Changed;

    public ParameterRow() => InitializeComponent();

    public void Init(string title, string unit, int maximum)
    {
        _rate = unit == "kbit/s";
        _maximum = maximum;
        Label.Text = title;
        Unit.Text = unit;
        Bar.Maximum = _rate ? Rates.Length - 1 : maximum;
        Bar.TickFrequency = _rate || maximum == 100 ? 1 : 5;
        Bar.SmallChange = Bar.TickFrequency;
        Bar.LargeChange = _rate ? 3 : maximum / 10;
        string help = _rate ? "输入 64 到 100000，或用 0 取消限速" : $"请输入 0 到 {maximum} 的整数";
        ToolTip = help;
        AutomationProperties.SetName(Bar, title);
        AutomationProperties.SetName(Number, title + " " + unit);
    }

    public void Set(int value)
    {
        _updating = true;
        Value = value;
        Bar.Value = !_rate ? value : value == 0 ? Rates.Length - 1 :
            Enumerable.Range(0, Rates.Length - 1).MinBy(i => Math.Abs(Rates[i] - value));
        Number.Text = value.ToString();
        if (_rate) Unit.Text = value == 0 ? "不限速" : "kbit/s";
        _updating = false;
    }

    private void Slide(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || _maximum == 0) return;
        int pos = (int)Math.Round(e.NewValue);
        Set(_rate ? Rates[pos] : pos);
        Changed?.Invoke();
    }

    private void Commit()
    {
        if (!int.TryParse(Number.Text.Trim(), out int value) || value < 0 ||
            value > _maximum || (_rate && value is > 0 and < 64))
        {
            Set(Value);
            MainWindow.ShowHint((string)ToolTip);
            return;
        }
        if (Value != value)
        {
            Set(value);
            Changed?.Invoke();
        }
        else Set(value);
    }

    private void SelectText(object sender, KeyboardFocusChangedEventArgs e)
    {
        Outline.BorderBrush = (Brush)FindResource("Teal");
        Number.SelectAll();
    }

    private void LeaveField(object sender, KeyboardFocusChangedEventArgs e)
    {
        Outline.BorderBrush = Brushes.LightSlateGray;
        Commit();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Commit();
        else if (e.Key == Key.Escape) Set(Value);
        else return;
        Number.SelectAll();
        e.Handled = true;
    }
}
