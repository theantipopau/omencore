using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace OmenCore.Controls
{
    /// <summary>
    /// Loading overlay with animated spinner.
    /// Displays when IsLoading is true in the DataContext.
    /// </summary>
    public partial class LoadingOverlay : UserControl
    {
        private readonly Storyboard _spinner;

        public LoadingOverlay()
        {
            InitializeComponent();
            _spinner = (Storyboard)Resources["SpinnerStoryboard"];
            OverlayRoot.IsVisibleChanged += OnOverlayVisibilityChanged;
        }

        private void OnOverlayVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (OverlayRoot.IsVisible && !OmenCore.Utils.MotionPreference.IsReduced)
                _spinner.Begin(this, isControllable: true);
            else
                _spinner.Stop(this);
        }
    }
}
