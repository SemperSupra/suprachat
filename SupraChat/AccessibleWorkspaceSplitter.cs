using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace SupraChat;

/// <summary>A native splitter with a meaningful range value, in addition to pointer/arrow resizing.</summary>
public sealed class AccessibleWorkspaceSplitter : GridSplitter
{
    public static readonly StyledProperty<double> PercentageProperty =
        AvaloniaProperty.Register<AccessibleWorkspaceSplitter, double>(nameof(Percentage), 70);
    public double Percentage { get => GetValue(PercentageProperty); set => SetValue(PercentageProperty, value); }
    public double MinimumPercentage { get; set; } = 10;
    public double MaximumPercentage { get; set; } = 90;
    internal event Action<double>? PercentageRequested;
    protected override AutomationPeer OnCreateAutomationPeer() => new SplitterPeer(this);

    private sealed class SplitterPeer : ControlAutomationPeer, IRangeValueProvider
    {
        private readonly AccessibleWorkspaceSplitter owner;
        public SplitterPeer(AccessibleWorkspaceSplitter owner) : base(owner)
        {
            this.owner = owner;
            owner.PropertyChanged += (_, e) =>
            {
                if (e.Property == PercentageProperty)
                    RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, e.OldValue, e.NewValue);
            };
        }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Separator;
        protected override object? GetProviderCore(Type providerType) =>
            providerType == typeof(IRangeValueProvider) ? this : base.GetProviderCore(providerType);
        public bool IsReadOnly => !owner.IsEnabled;
        public double Minimum => owner.MinimumPercentage;
        public double Maximum => owner.MaximumPercentage;
        public double Value => owner.Percentage;
        public double SmallChange => 5;
        public double LargeChange => 10;
        public void SetValue(double value)
        {
            if (IsReadOnly) throw new InvalidOperationException("The split is not available.");
            if (!double.IsFinite(value) || value < Minimum || value > Maximum) throw new ArgumentOutOfRangeException(nameof(value));
            owner.PercentageRequested?.Invoke(value);
        }

    }
}
