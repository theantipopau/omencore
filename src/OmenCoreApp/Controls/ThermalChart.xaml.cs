using OmenCore.Models;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace OmenCore.Controls
{
    public partial class ThermalChart : UserControl
    {
        public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
            nameof(Samples), typeof(IEnumerable<ThermalSample>), typeof(ThermalChart),
            new PropertyMetadata(null, OnSamplesChanged));

        public IEnumerable<ThermalSample>? Samples
        {
            get => (IEnumerable<ThermalSample>?)GetValue(SamplesProperty);
            set => SetValue(SamplesProperty, value);
        }

        private double _dpiScale = 1.0;
        private DateTime _lastRender = DateTime.MinValue;
        private const int RenderThrottleMs = 100; // Throttle to 10 FPS max
        private bool _renderPending;

        // The two series are kept and only their points change; the grid is rebuilt only when the
        // size or scale changes. Before, every sample cleared the canvas and recreated every line,
        // label and a BitmapCache for each polyline.
        private Polyline? _cpuLine;
        private Polyline? _gpuLine;
        private readonly List<UIElement> _gridElements = new();
        private (double Width, double Height, double MaxTemp) _gridKey;
        private bool _renderSkippedWhileHidden;

        public ThermalChart()
        {
            InitializeComponent();
            Loaded += (s, e) => UpdateDpiScale();
            ChartCanvas.SizeChanged += ChartCanvas_SizeChanged;
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible && _renderSkippedWhileHidden)
                {
                    RenderChart();
                }
            };
        }

        private void UpdateDpiScale()
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                var dpiX = source.CompositionTarget.TransformToDevice.M11;
                _dpiScale = Math.Max(1.0, dpiX);
            }
        }

        private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ThermalChart chart)
            {
                if (e.OldValue is INotifyCollectionChanged old)
                {
                    old.CollectionChanged -= chart.SamplesChanged;
                }
                if (e.NewValue is INotifyCollectionChanged @new)
                {
                    @new.CollectionChanged += chart.SamplesChanged;
                }
                chart.RenderChart();
            }
        }

        private void SamplesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            // Throttle rendering to reduce CPU usage
            var now = DateTime.UtcNow;
            var elapsed = (now - _lastRender).TotalMilliseconds;
            
            if (elapsed < RenderThrottleMs)
            {
                if (!_renderPending)
                {
                    _renderPending = true;
                    Dispatcher.InvokeAsync(() =>
                    {
                        _renderPending = false;
                        RenderChart();
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
                return;
            }
            
            _lastRender = now;
            RenderChart();
        }

        private void RenderChart()
        {
            // Hidden (another tab, or the window in the tray): draw once it is shown again.
            if (!IsVisible)
            {
                _renderSkippedWhileHidden = true;
                return;
            }
            _renderSkippedWhileHidden = false;

            var samplesList = GetSampleList(Samples);
            if (samplesList.Count < 2)
            {
                ChartCanvas.Children.Clear();
                _gridElements.Clear();
                _gridKey = default;
                _cpuLine = _gpuLine = null;
                EmptyStateText.Visibility = Visibility.Visible;
                return;
            }
            
            EmptyStateText.Visibility = Visibility.Collapsed;

            var width = ChartCanvas.ActualWidth;
            var height = ChartCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            double maxTemp = 100;
            foreach (var sample in samplesList)
            {
                maxTemp = Math.Max(maxTemp, Math.Max(sample.CpuCelsius, sample.GpuCelsius));
            }

            var gridKey = (width, height, maxTemp);
            if (gridKey != _gridKey)
            {
                foreach (var element in _gridElements)
                {
                    ChartCanvas.Children.Remove(element);
                }
                _gridElements.Clear();
                DrawGridlines(width, height, maxTemp);
                _gridKey = gridKey;
            }

            if (_cpuLine == null || _gpuLine == null)
            {
                // Apply DPI-aware stroke thickness (minimum 2px, scales up on high-DPI displays)
                var strokeThickness = Math.Max(2.0, 1.5 * _dpiScale);
                _cpuLine = new Polyline
                {
                    Stroke = (Brush)FindResource("AccentBrush"),
                    StrokeThickness = strokeThickness,
                    StrokeLineJoin = PenLineJoin.Round
                };
                _gpuLine = new Polyline
                {
                    Stroke = new SolidColorBrush(Color.FromRgb(31, 195, 255)),
                    StrokeThickness = strokeThickness,
                    StrokeDashArray = new DoubleCollection { 2, 2 }
                };
                Panel.SetZIndex(_cpuLine, 2);
                Panel.SetZIndex(_gpuLine, 2);
                ChartCanvas.Children.Add(_cpuLine);
                ChartCanvas.Children.Add(_gpuLine);
            }

            var cpuPoints = new PointCollection(samplesList.Count);
            var gpuPoints = new PointCollection(samplesList.Count);
            for (int i = 0; i < samplesList.Count; i++)
            {
                var sample = samplesList[i];
                var x = width * i / Math.Max(1, samplesList.Count - 1);
                cpuPoints.Add(new Point(x, height - (sample.CpuCelsius / maxTemp) * height));
                gpuPoints.Add(new Point(x, height - (sample.GpuCelsius / maxTemp) * height));
            }

            cpuPoints.Freeze();
            gpuPoints.Freeze();
            _cpuLine.Points = cpuPoints;
            _gpuLine.Points = gpuPoints;
        }

        private void AddGridElement(UIElement element)
        {
            _gridElements.Add(element);
            ChartCanvas.Children.Add(element);
        }

        private static IList<ThermalSample> GetSampleList(IEnumerable<ThermalSample>? samples)
        {
            if (samples == null)
            {
                return Array.Empty<ThermalSample>();
            }

            return samples as IList<ThermalSample> ?? new List<ThermalSample>(samples);
        }

        private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            RenderChart();
        }

        private void DrawGridlines(double width, double height, double maxTemp)
        {
            const int horizontalSegments = 4;
            const int verticalSegments = 6;

            var gridBrush = (TryFindResource("BorderBrush") as SolidColorBrush)?.Clone() ?? new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            gridBrush.Opacity = 0.25;
            var textBrush = (Brush)(TryFindResource("TextSecondaryBrush") ?? Brushes.Gray);

            for (var i = 1; i < horizontalSegments; i++)
            {
                var ratio = i / (double)horizontalSegments;
                var y = height * ratio;
                var labelValue = Math.Round(maxTemp * (1 - ratio));

                AddGridElement(new Line
                {
                    X1 = 0,
                    X2 = width,
                    Y1 = y,
                    Y2 = y,
                    Stroke = gridBrush,
                    StrokeDashArray = new DoubleCollection { 2, 6 },
                    StrokeThickness = 1
                });

                var label = new TextBlock
                {
                    Text = $"{labelValue:0}°",
                    Foreground = textBrush,
                    FontSize = 10
                };
                Canvas.SetLeft(label, 4);
                Canvas.SetTop(label, Math.Max(0, y - 10));
                Panel.SetZIndex(label, 5);
                AddGridElement(label);
            }

            for (var i = 1; i < verticalSegments; i++)
            {
                var x = width * i / verticalSegments;
                AddGridElement(new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = 0,
                    Y2 = height,
                    Stroke = gridBrush,
                    StrokeDashArray = new DoubleCollection { 2, 6 },
                    StrokeThickness = 1
                });
            }

            AddGridElement(new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = height,
                Y2 = height,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }
    }
}
