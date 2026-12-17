using System.Windows;

namespace OmenCore.Views
{
    /// <summary>
    /// The uninstall confirmation shown by the ARP entry (which points at "OmenCore.exe
    /// --uninstall"). The Inno uninstaller renders its own prompt in the language of the LAST
    /// INSTALL - frozen into unins000.dat - so it can never follow a later in-app language
    /// change. This window is drawn by the app, so the title, body, and both buttons (with
    /// their mnemonics) are all in the app's current language. Confirming hands off to
    /// unins000.exe /VERYSILENT (no prompt, no visible pages, so nothing language-dependent
    /// appears); its [UninstallRun] entries stop this process and the worker before deleting.
    /// </summary>
    public partial class UninstallConfirmWindow : Window
    {
        public bool Confirmed { get; private set; }

        public UninstallConfirmWindow()
        {
            InitializeComponent();
        }

        private void OnYes(object sender, RoutedEventArgs e)
        {
            Confirmed = true;
            Close();
        }

        private void OnNo(object sender, RoutedEventArgs e)
        {
            Confirmed = false;
            Close();
        }
    }
}
