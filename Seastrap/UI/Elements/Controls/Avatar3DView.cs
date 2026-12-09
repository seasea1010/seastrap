using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// Interactive 3D avatar view built on WPF's Viewport3D: drag to
    /// rotate, mouse wheel to zoom, double-click to reset. The model
    /// itself is supplied frozen by RobloxAvatar3DLoader; rotation is
    /// applied through the visual's transform, so the shared model is
    /// never mutated.
    /// </summary>
    public class Avatar3DView : Grid
    {
        public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
            nameof(Model),
            typeof(Model3D),
            typeof(Avatar3DView),
            new PropertyMetadata(null, OnModelChanged));

        public Model3D? Model
        {
            get => (Model3D?)GetValue(ModelProperty);
            set => SetValue(ModelProperty, value);
        }

        private const double DefaultCameraDistance = 6.2;
        private const double MinCameraDistance = 3.0;
        private const double MaxCameraDistance = 10.0;

        private readonly PerspectiveCamera _camera;
        private readonly ModelVisual3D _modelVisual;
        private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), 0);
        private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 0);

        private bool _dragging;
        private Point _lastMousePosition;

        public Avatar3DView()
        {
            Background = Brushes.Transparent;
            Cursor = Cursors.SizeAll;
            ClipToBounds = true;

            // keyboard access: tab to the view, arrow keys rotate
            Focusable = true;

            _camera = new PerspectiveCamera
            {
                Position = new Point3D(0, 0, DefaultCameraDistance),
                LookDirection = new Vector3D(0, 0, -1),
                UpDirection = new Vector3D(0, 1, 0),
                FieldOfView = 38,
                NearPlaneDistance = 0.1,
                FarPlaneDistance = 100
            };

            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(0xB8, 0xB8, 0xB8)));
            lights.Children.Add(new DirectionalLight(
                Colors.White,
                new Vector3D(-0.35, -0.55, -1)));
            lights.Children.Add(new DirectionalLight(
                Color.FromRgb(0x9A, 0xA8, 0xB8),
                new Vector3D(0.55, -0.15, -0.8)));

            var transform = new Transform3DGroup();
            transform.Children.Add(new RotateTransform3D(_pitchRotation));
            transform.Children.Add(new RotateTransform3D(_yawRotation));

            _modelVisual = new ModelVisual3D
            {
                Transform = transform
            };

            var viewport = new Viewport3D
            {
                Camera = _camera,
                ClipToBounds = true
            };
            viewport.Children.Add(new ModelVisual3D { Content = lights });
            viewport.Children.Add(_modelVisual);

            Children.Add(viewport);
        }

        private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is Avatar3DView view)
            {
                view._modelVisual.Content = e.NewValue as Model3D;
                view.ResetView();
            }
        }

        public void ResetView()
        {
            _pitchRotation.Angle = 0;
            _yawRotation.Angle = 0;
            _camera.Position = new Point3D(0, 0, DefaultCameraDistance);
        }

        /// <summary>Preset viewing angle ("pose"). The OBJ avatar is a
        /// static mesh with no skeleton, so presets rotate/zoom the
        /// whole model; dragging afterwards still works from there.</summary>
        public void SetPose(double yawDegrees, double pitchDegrees, double cameraDistance = DefaultCameraDistance)
        {
            _yawRotation.Angle = yawDegrees;
            _pitchRotation.Angle = Math.Clamp(pitchDegrees, -75, 75);
            _camera.Position = new Point3D(0, 0,
                Math.Clamp(cameraDistance, MinCameraDistance, MaxCameraDistance));
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);

            if (e.ClickCount >= 2)
            {
                ResetView();
                e.Handled = true;
                return;
            }

            Focus();
            _dragging = true;
            _lastMousePosition = e.GetPosition(this);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (!_dragging)
                return;

            Point position = e.GetPosition(this);
            double deltaX = position.X - _lastMousePosition.X;
            double deltaY = position.Y - _lastMousePosition.Y;
            _lastMousePosition = position;

            _yawRotation.Angle += deltaX * 0.45;
            _pitchRotation.Angle = Math.Clamp(_pitchRotation.Angle + deltaY * 0.35, -75, 75);

            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);

            if (_dragging)
            {
                _dragging = false;
                ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);

            // capture can be taken away mid-drag (window switch,
            // another element capturing): stop rotating instead of
            // staying stuck in drag mode
            _dragging = false;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            const double step = 10;

            switch (e.Key)
            {
                case Key.Left:
                    _yawRotation.Angle -= step;
                    break;
                case Key.Right:
                    _yawRotation.Angle += step;
                    break;
                case Key.Up:
                    _pitchRotation.Angle = Math.Clamp(_pitchRotation.Angle - step, -75, 75);
                    break;
                case Key.Down:
                    _pitchRotation.Angle = Math.Clamp(_pitchRotation.Angle + step, -75, 75);
                    break;
                case Key.Home:
                    ResetView();
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);

            // zoom instead of scrolling the settings page while the
            // pointer is over the avatar
            double distance = _camera.Position.Z * Math.Exp(-e.Delta / 600.0);
            distance = Math.Clamp(distance, MinCameraDistance, MaxCameraDistance);
            _camera.Position = new Point3D(0, 0, distance);

            e.Handled = true;
        }
    }
}
