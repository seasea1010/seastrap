using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// One row in the update phase checklist. <see cref="Weight"/> is the
    /// phase's share of the overall progress bar; weights are normalized,
    /// so they do not have to add up to 100.
    /// </summary>
    public sealed class UpdateProgressPhase
    {
        public string Title { get; init; } = "";

        public double Weight { get; init; } = 1;
    }

    public enum UpdateProgressPhaseState
    {
        Waiting,
        Active,
        Completed,
        Failed,
        Cancelled
    }

    /// <summary>
    /// Shared progress window for manual and automatic Tide updates.
    ///
    /// The caller supplies the ordered phases up front and then reports
    /// phase transitions and, where the work is measurable, a 0..1
    /// fraction for the active phase. The window renders those reports as
    /// a checklist (waiting / animated spinner / check / X), a smoothly
    /// animated overall progress bar weighted by phase, and a detail line
    /// for figures such as downloaded megabytes or transfer speed.
    ///
    /// This window is presentation only: it never starts, stops or
    /// reorders update work. Cancellation keeps its original meaning for
    /// the manual flow (the operation watches <see cref="CancelSource"/>
    /// between stages and calls <see cref="SetCancellable"/> with false
    /// once the copy starts); the automatic flow hides the Cancel button
    /// entirely because it has no cancellation semantics to offer. The
    /// owner sets <see cref="AllowClose"/> when the operation is finished
    /// and the window may actually close.
    ///
    /// Every reporting method may be called from any thread; updates are
    /// queued onto the UI thread in call order.
    /// </summary>
    public partial class ManualUpdateProgressDialog
    {
        private sealed class PhaseRow
        {
            public UpdateProgressPhase Phase { get; init; } = new();

            public Border Container { get; init; } = new();

            public Grid Indicator { get; init; } = new();

            public TextBlock TitleText { get; init; } = new();

            public TextBlock DetailText { get; init; } = new();

            public UpdateProgressPhaseState State { get; set; } = UpdateProgressPhaseState.Waiting;

            public UpdateProgressPhaseState? IndicatorState { get; set; }

            public double Fraction { get; set; }
        }

        public CancellationTokenSource CancelSource { get; } = new();

        public bool AllowClose { get; set; } = false;

        private readonly List<PhaseRow> _rows = new();

        private bool _cancellable = true;

        private double _overallTarget;

        public ManualUpdateProgressDialog()
            : this(Array.Empty<UpdateProgressPhase>(), showCancelButton: true, heading: null)
        {
        }

        public ManualUpdateProgressDialog(IReadOnlyList<UpdateProgressPhase> phases, bool showCancelButton, string? heading)
        {
            InitializeComponent();

            HeadingText.Text = String.IsNullOrEmpty(heading)
                ? Strings.ManualUpdate_ProgressTitle
                : heading;

            FooterBorder.Visibility = showCancelButton ? Visibility.Visible : Visibility.Collapsed;
            _cancellable = showCancelButton;
            CancelButton.IsEnabled = showCancelButton;

            foreach (var phase in phases)
            {
                var row = BuildPhaseRow(phase);
                _rows.Add(row);
                PhaseList.Children.Add(row.Container);
            }

            RefreshPhaseRows();
            UpdateOverallProgress(animate: false);
        }

        /// <summary>
        /// The manual-update checklist, in the exact order
        /// Installer.RunManualReplaceAsync performs the work.
        /// </summary>
        public static ManualUpdateProgressDialog CreateManual(string installedVersion, string newVersion)
        {
            return new ManualUpdateProgressDialog(
                new[]
                {
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_WaitingForOperations, Weight = 10 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_ClosingRunning, Weight = 15 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Backup, Weight = 10 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Copying, Weight = 35 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_VerifyingCopy, Weight = 20 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Launching, Weight = 10 }
                },
                showCancelButton: true,
                heading: String.Format(Strings.UpdateProgress_VersionHeading, installedVersion, newVersion));
        }

        /// <summary>
        /// The automatic-update checklist, shared by the downloading
        /// process and the downloaded process that performs the swap, so
        /// the user sees one continuous sequence across the hand-off.
        /// </summary>
        public static ManualUpdateProgressDialog CreateAutomatic(string currentVersion, string newVersion)
        {
            return new ManualUpdateProgressDialog(
                new[]
                {
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Downloading, Weight = 55 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_VerifyingHash, Weight = 15 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_VerifyingSignature, Weight = 10 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Replacing, Weight = 15 },
                    new UpdateProgressPhase { Title = Strings.UpdateProgress_Phase_Restarting, Weight = 5 }
                },
                showCancelButton: false,
                heading: String.Format(Strings.UpdateProgress_VersionHeading, currentVersion, newVersion));
        }

        /// <summary>
        /// Marks every phase before <paramref name="index"/> completed,
        /// the phase itself active, and the rest waiting. The status line
        /// follows the phase title unless <paramref name="status"/> says
        /// something more specific.
        /// </summary>
        public void SetPhase(int index, string? status = null, string? detail = null)
        {
            RunOnUiThread(() =>
            {
                if (!IsValidIndex(index))
                    return;

                for (int i = 0; i < _rows.Count; i++)
                {
                    if (i < index)
                    {
                        _rows[i].State = UpdateProgressPhaseState.Completed;
                        _rows[i].Fraction = 1;
                    }
                    else if (i == index)
                    {
                        _rows[i].State = UpdateProgressPhaseState.Active;
                        _rows[i].Fraction = 0;
                    }
                    else
                    {
                        _rows[i].State = UpdateProgressPhaseState.Waiting;
                        _rows[i].Fraction = 0;
                    }
                }

                StatusText.Text = status ?? _rows[index].Phase.Title;
                DetailText.Text = detail ?? "";
                _rows[index].DetailText.Text = detail ?? "";

                RefreshPhaseRows();
                UpdateOverallProgress(animate: true);
            });
        }

        /// <summary>
        /// Reports measurable progress (0..1) inside one phase, with an
        /// optional detail line such as "8.4 MB / 17.3 MB · 3.1 MB/s".
        /// The overall bar animates smoothly towards the new value.
        /// </summary>
        public void SetPhaseProgress(int index, double fraction, string? detail = null)
        {
            RunOnUiThread(() =>
            {
                if (!IsValidIndex(index))
                    return;

                var row = _rows[index];

                if (row.State == UpdateProgressPhaseState.Waiting)
                    row.State = UpdateProgressPhaseState.Active;

                row.Fraction = Math.Clamp(fraction, 0, 1);

                if (detail is not null)
                {
                    row.DetailText.Text = detail;
                    DetailText.Text = detail;
                }

                RefreshPhaseRows();
                UpdateOverallProgress(animate: true);
            });
        }

        /// <summary>
        /// Updates only the detail text of a phase (and the shared detail
        /// line when it is the active phase), without moving progress.
        /// </summary>
        public void SetPhaseDetail(int index, string detail)
        {
            RunOnUiThread(() =>
            {
                if (!IsValidIndex(index))
                    return;

                _rows[index].DetailText.Text = detail;

                if (_rows[index].State == UpdateProgressPhaseState.Active)
                    DetailText.Text = detail;
            });
        }

        public void CompletePhase(int index, string? detail = null)
        {
            RunOnUiThread(() =>
            {
                if (!IsValidIndex(index))
                    return;

                _rows[index].State = UpdateProgressPhaseState.Completed;
                _rows[index].Fraction = 1;

                if (detail is not null)
                    _rows[index].DetailText.Text = detail;

                RefreshPhaseRows();
                UpdateOverallProgress(animate: true);
            });
        }

        public void FailPhase(int index, string? detail = null)
        {
            SetTerminalPhaseState(index, UpdateProgressPhaseState.Failed, detail);
        }

        public void CancelPhase(int index, string? detail = null)
        {
            SetTerminalPhaseState(index, UpdateProgressPhaseState.Cancelled, detail);
        }

        /// <summary>
        /// Marks every phase completed and fills the overall bar. Callers
        /// close the window themselves once the hand-off is done.
        /// </summary>
        public void CompleteAll(string? status = null)
        {
            RunOnUiThread(() =>
            {
                foreach (var row in _rows)
                {
                    row.State = UpdateProgressPhaseState.Completed;
                    row.Fraction = 1;
                }

                if (status is not null)
                    StatusText.Text = status;

                DetailText.Text = "";

                RefreshPhaseRows();
                UpdateOverallProgress(animate: true);
            });
        }

        /// <summary>
        /// Legacy single-line status reporting, kept for callers that only
        /// have a sentence to show. New code should report phases.
        /// </summary>
        public void SetStatus(string status)
        {
            RunOnUiThread(() => StatusText.Text = status);
        }

        public void SetCancellable(bool cancellable)
        {
            RunOnUiThread(() =>
            {
                _cancellable = cancellable;
                CancelButton.IsEnabled = cancellable;
            });
        }

        /// <summary>
        /// Shows the window from any thread. The window itself must be
        /// created on the UI thread, so automatic-update callers create it
        /// through the dispatcher and then use this for symmetry with
        /// <see cref="CloseFromAnyThread"/>.
        /// </summary>
        public void ShowFromAnyThread()
        {
            RunOnUiThread(Show);
        }

        public void CloseFromAnyThread()
        {
            RunOnUiThread(() =>
            {
                AllowClose = true;
                Close();
            });
        }

        private void SetTerminalPhaseState(int index, UpdateProgressPhaseState state, string? detail)
        {
            RunOnUiThread(() =>
            {
                if (!IsValidIndex(index))
                    return;

                _rows[index].State = state;

                if (detail is not null)
                {
                    _rows[index].DetailText.Text = detail;
                    DetailText.Text = detail;
                }

                RefreshPhaseRows();
                UpdateOverallProgress(animate: true);
            });
        }

        private bool IsValidIndex(int index) => index >= 0 && index < _rows.Count;

        private PhaseRow BuildPhaseRow(UpdateProgressPhase phase)
        {
            var indicator = new Grid
            {
                Width = 24,
                Height = 24,
                VerticalAlignment = VerticalAlignment.Center
            };

            var title = new TextBlock
            {
                Text = phase.Title,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };

            var detail = new TextBlock
            {
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right
            };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(indicator, 0);
            Grid.SetColumn(title, 1);
            Grid.SetColumn(detail, 2);

            title.Margin = new Thickness(8, 0, 0, 0);

            grid.Children.Add(indicator);
            grid.Children.Add(title);
            grid.Children.Add(detail);

            var container = new Border
            {
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 1, 0, 1),
                CornerRadius = new CornerRadius(4),
                Child = grid
            };

            return new PhaseRow
            {
                Phase = phase,
                Container = container,
                Indicator = indicator,
                TitleText = title,
                DetailText = detail
            };
        }

        private void RefreshPhaseRows()
        {
            foreach (var row in _rows)
            {
                // only rebuild the indicator on a state change: replacing
                // the active spinner on every progress report would restart
                // its animation and make it stutter instead of spin
                if (row.IndicatorState != row.State)
                {
                    row.Indicator.Children.Clear();
                    row.Indicator.Children.Add(BuildIndicator(row.State));
                    row.IndicatorState = row.State;
                }

                switch (row.State)
                {
                    case UpdateProgressPhaseState.Active:
                        row.Container.SetResourceReference(Border.BackgroundProperty, "ControlFillColorSecondaryBrush");
                        row.TitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                        row.TitleText.FontWeight = FontWeights.SemiBold;
                        break;

                    case UpdateProgressPhaseState.Completed:
                        row.Container.Background = Brushes.Transparent;
                        row.TitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                        row.TitleText.FontWeight = FontWeights.Normal;
                        break;

                    case UpdateProgressPhaseState.Failed:
                    case UpdateProgressPhaseState.Cancelled:
                        row.Container.Background = Brushes.Transparent;
                        row.TitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                        row.TitleText.FontWeight = FontWeights.SemiBold;
                        break;

                    default:
                        row.Container.Background = Brushes.Transparent;
                        row.TitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorDisabledBrush");
                        row.TitleText.FontWeight = FontWeights.Normal;
                        break;
                }
            }
        }

        private static UIElement BuildIndicator(UpdateProgressPhaseState state)
        {
            switch (state)
            {
                case UpdateProgressPhaseState.Active:
                    return new Wpf.Ui.Controls.ProgressRing
                    {
                        IsIndeterminate = true,
                        Width = 18,
                        Height = 18,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };

                case UpdateProgressPhaseState.Completed:
                    var check = new Wpf.Ui.Controls.SymbolIcon
                    {
                        Symbol = Wpf.Ui.Common.SymbolRegular.Checkmark24,
                        FontSize = 16,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    check.SetResourceReference(Control.ForegroundProperty, "AccentFillColorDefaultBrush");
                    return check;

                case UpdateProgressPhaseState.Failed:
                case UpdateProgressPhaseState.Cancelled:
                    var cross = new Wpf.Ui.Controls.SymbolIcon
                    {
                        Symbol = Wpf.Ui.Common.SymbolRegular.Dismiss24,
                        FontSize = 16,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    cross.SetResourceReference(Control.ForegroundProperty, "SystemFillColorCriticalBrush");
                    return cross;

                default:
                    var circle = new Ellipse
                    {
                        Width = 10,
                        Height = 10,
                        StrokeThickness = 1.5,
                        Fill = Brushes.Transparent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    circle.SetResourceReference(Shape.StrokeProperty, "TextFillColorDisabledBrush");
                    return circle;
            }
        }

        private void UpdateOverallProgress(bool animate)
        {
            double totalWeight = _rows.Sum(row => Math.Max(row.Phase.Weight, 0));

            double completedWeight = _rows.Sum(row => Math.Max(row.Phase.Weight, 0) * (row.State switch
            {
                UpdateProgressPhaseState.Completed => 1,
                UpdateProgressPhaseState.Active => row.Fraction,
                UpdateProgressPhaseState.Failed => row.Fraction,
                UpdateProgressPhaseState.Cancelled => row.Fraction,
                _ => 0
            }));

            _overallTarget = totalWeight <= 0
                ? 0
                : Math.Clamp(completedWeight / totalWeight * 100, 0, 100);

            OverallPercentText.Text = String.Format(
                CultureInfo.CurrentCulture,
                Strings.UpdateProgress_OverallPercent,
                _overallTarget);

            if (!animate)
            {
                OverallProgressBar.BeginAnimation(
                    System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                    null);
                OverallProgressBar.Value = _overallTarget;
                return;
            }

            // ease towards the new value instead of jumping, so frequent
            // download/copy reports read as one continuous motion
            var animation = new DoubleAnimation
            {
                To = _overallTarget,
                Duration = TimeSpan.FromMilliseconds(280),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };

            OverallProgressBar.BeginAnimation(
                System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                animation);
        }

        private void RunOnUiThread(Action action)
        {
            if (Dispatcher.CheckAccess())
            {
                action();
                return;
            }

            // BeginInvoke (not Invoke) so high-frequency progress reports
            // from download/copy loops never block the worker; the queue
            // preserves call order
            Dispatcher.BeginInvoke(action);
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            CancelSource.Cancel();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (AllowClose)
                return;

            // never let the window disappear from under the update
            // operation: while it can still be cancelled, a close request
            // is turned into a cancellation and the operation itself
            // closes the window once it has wound down
            e.Cancel = true;

            if (_cancellable)
                CancelSource.Cancel();
        }
    }
}
