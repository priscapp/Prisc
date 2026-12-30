using System;
using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Prisc.UI.Controls
{
    public class ToolButton : ToggleButton
    {
        /// <summary>How far the lock tab reaches past the button's right edge.</summary>
        public const double LockTabExtent = 16;

        private static readonly TimeSpan LockAnimationDuration = TimeSpan.FromMilliseconds(140);

        private Border _lockTab;
        private Border _lockBadge;

        public static readonly StyledProperty<Geometry> IconPathProperty =
            AvaloniaProperty.Register<ToolButton, Geometry>(nameof(IconPath));

        public Geometry IconPath
        {
            get => GetValue(IconPathProperty);
            set => SetValue(IconPathProperty, value);
        }

        public static readonly StyledProperty<bool> CanToggleProperty =
            AvaloniaProperty.Register<ToolButton, bool>(nameof(CanToggle), false);

        public bool CanToggle
        {
            get => GetValue(CanToggleProperty);
            set => SetValue(CanToggleProperty, value);
        }

        // 0-100. When ShowProgress is set, the icon is replaced by a circular ring filled to this value.
        public static readonly StyledProperty<double> ProgressProperty =
            AvaloniaProperty.Register<ToolButton, double>(nameof(Progress), 0d);

        public double Progress
        {
            get => GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        public static readonly StyledProperty<bool> ShowProgressProperty =
            AvaloniaProperty.Register<ToolButton, bool>(nameof(ShowProgress), false);

        public bool ShowProgress
        {
            get => GetValue(ShowProgressProperty);
            set => SetValue(ShowProgressProperty, value);
        }

        /// <summary>The tool this button selects is locked (stays active after use). Shown only while
        /// the button is checked: a tab with a padlock slides out to the right from underneath it,
        /// or, where another button sits there (<see cref="DockAndWrapPanel.HasNeighborAtRightProperty"/>),
        /// a small padlock badge appears in its corner. Neither takes part in layout.</summary>
        public static readonly StyledProperty<bool> IsLockedProperty =
            AvaloniaProperty.Register<ToolButton, bool>(nameof(IsLocked));

        public bool IsLocked
        {
            get => GetValue(IsLockedProperty);
            set => SetValue(IsLockedProperty, value);
        }

        /// <summary>Fill of the lock tab and badge.</summary>
        public static readonly StyledProperty<IBrush> LockBackgroundProperty =
            AvaloniaProperty.Register<ToolButton, IBrush>(nameof(LockBackground));

        public IBrush LockBackground
        {
            get => GetValue(LockBackgroundProperty);
            set => SetValue(LockBackgroundProperty, value);
        }

        /// <summary>Ink of the padlock on them.</summary>
        public static readonly StyledProperty<IBrush> LockForegroundProperty =
            AvaloniaProperty.Register<ToolButton, IBrush>(nameof(LockForeground));

        public IBrush LockForeground
        {
            get => GetValue(LockForegroundProperty);
            set => SetValue(LockForegroundProperty, value);
        }

        /// <summary>The lock tab is out, or on its way: the tool is active and locked, and no button
        /// to the right makes it a badge.</summary>
        public static readonly DirectProperty<ToolButton, bool> IsLockTabShownProperty =
            AvaloniaProperty.RegisterDirect<ToolButton, bool>(nameof(IsLockTabShown), o => o.IsLockTabShown);

        private bool _isLockTabShown;

        public bool IsLockTabShown
        {
            get => _isLockTabShown;
            private set => SetAndRaise(IsLockTabShownProperty, ref _isLockTabShown, value);
        }

        // 0 (tucked away) to 1 (fully out), animated
        private static readonly StyledProperty<double> LockRevealProperty =
            AvaloniaProperty.Register<ToolButton, double>("LockReveal");

        static ToolButton()
        {
            ControlThemes.EnsureRegistered();
        }

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            _lockTab = e.NameScope.Find<Border>("PART_LockTab");
            _lockBadge = e.NameScope.Find<Border>("PART_LockBadge");
            UpdateLockVisuals();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == IsLockedProperty || change.Property == IsCheckedProperty
                || change.Property == DockAndWrapPanel.HasNeighborAtRightProperty)
                IsLockTabShown = IsLocked && IsChecked == true && !DockAndWrapPanel.GetHasNeighborAtRight(this);

            if (change.Property == IsLockedProperty || change.Property == IsCheckedProperty)
            {
                var reveal = IsLocked && IsChecked == true ? 1d : 0d;
                // most buttons never lock, so only one that does gets a transition
                if (reveal > 0 && Transitions == null)
                    Transitions = new Transitions
                    {
                        new DoubleTransition { Property = LockRevealProperty, Duration = LockAnimationDuration, Easing = new CubicEaseOut() },
                    };
                SetValue(LockRevealProperty, reveal);
                UpdateLockVisuals();
            }
            else if (change.Property == LockRevealProperty || change.Property == CornerRadiusProperty
                     || change.Property == BoundsProperty || change.Property == DockAndWrapPanel.HasNeighborAtRightProperty)
            {
                UpdateLockVisuals();
            }
        }

        /// <summary>Places the tab and the badge. Opacity, transforms and hit testing only, since the
        /// neighbor flag changes during arrange.</summary>
        private void UpdateLockVisuals()
        {
            if (_lockTab == null || _lockBadge == null)
                return;

            // a button that is no longer the active one looks normal at once, with nothing sliding
            // back behind a face that has lost its fill
            var reveal = IsChecked == true ? GetValue(LockRevealProperty) : 0;
            var useBadge = DockAndWrapPanel.GetHasNeighborAtRight(this);

            _lockTab.Opacity = !useBadge && reveal > 0 ? 1 : 0;
            _lockTab.IsHitTestVisible = !useBadge && IsLocked && reveal > 0;
            _lockBadge.Opacity = useBadge ? reveal : 0;

            if (reveal <= 0)
                return;

            // the tab is the button's own shape shifted right, so what shows is its right end
            var offset = reveal * LockTabExtent;
            _lockTab.RenderTransform = new TranslateTransform(offset, 0);
            _lockBadge.RenderTransform = new ScaleTransform(reveal, reveal);

            // The square chrome's checked fill is translucent, so the tab is cut off at the button's
            // edge rather than left to show through. A rounded button's fill is opaque, and its
            // corners need the tab behind them.
            _lockTab.Clip = CornerRadius == default
                ? new RectangleGeometry(new Rect(Math.Max(0, _lockTab.Bounds.Width - offset), 0, offset, _lockTab.Bounds.Height))
                : null;
        }

        protected override void Toggle()
        {
            if (CanToggle)
                base.Toggle();
        }

        /// <summary>Does what a click on the button does — toggle, command, Click handlers — for a
        /// stand-in such as a tool strip's "more" menu item.</summary>
        public void PerformClick() => OnClick();
    }

    /// <summary>Builds the progress-arc geometry for the <see cref="ToolButton"/> ring (Avalonia 11.3
    /// has no Arc shape). Maps a 0-100 progress value to a stroked arc that sweeps clockwise from 12
    /// o'clock within a 16x16 box, concentric with the ring track ellipse (center 8,8 radius 7).</summary>
    public sealed class ProgressToArcGeometryConverter : IValueConverter
    {
        private const double Radius = 7d;
        private const double Center = 8d;

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var progress = Math.Clamp(value is double d ? d : 0d, 0d, 100d);
            // a full 360° arc is degenerate (start == end), so stop just short to keep it visible.
            var sweep = Math.Min(progress * 3.6, 359.999d);

            var start = new Point(Center, Center - Radius);
            var rad = sweep * Math.PI / 180d;
            var end = new Point(Center + Radius * Math.Sin(rad), Center - Radius * Math.Cos(rad));

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(start, false);
                ctx.ArcTo(end, new Size(Radius, Radius), 0, sweep > 180d, SweepDirection.Clockwise);
                ctx.EndFigure(false);
            }

            return geometry;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
