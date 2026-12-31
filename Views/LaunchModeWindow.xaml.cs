using System.Windows;
using InFox.Services;

namespace InFox.Views
{
    public enum LaunchModeChoice
    {
        Cancel,
        PrimaryAction,
        RunPortable
    }

    public partial class LaunchModeWindow : Window
    {
        public LaunchModeChoice Choice { get; private set; } = LaunchModeChoice.Cancel;

        public LaunchModeWindow(InstallPromptMode mode, string? installedVersion, string currentVersion)
        {
            InitializeComponent();

            switch (mode)
            {
                case InstallPromptMode.UpgradeAvailable:
                    Title = "Update inFaux";
                    TitleText.Text = "Update inFaux";
                    SubtitleText.Text = $"inFaux v{installedVersion} is already installed. Upgrade to v{currentVersion}?";
                    PrimaryButton.Content = $"Upgrade to v{currentVersion}";
                    SecondaryButton.Content = "Run Portable";
                    break;

                case InstallPromptMode.AlreadyInstalled:
                    Title = "inFaux is Already Installed";
                    TitleText.Text = "inFaux is Already Installed";
                    SubtitleText.Text = $"inFaux v{installedVersion} is already installed on this PC.";
                    PrimaryButton.Content = "Open";
                    SecondaryButton.Content = "Run Portable";
                    break;

                default:
                    Title = "Install inFaux";
                    TitleText.Text = "Install inFaux";
                    SubtitleText.Text = $"Install inFaux v{currentVersion} to your user folder with a Start Menu shortcut (zero UAC), or run portable from here.";
                    PrimaryButton.Content = "Install inFaux";
                    SecondaryButton.Content = "Run Portable";
                    break;
            }
        }

        private void OnPrimaryClick(object sender, RoutedEventArgs e)
        {
            Choice = LaunchModeChoice.PrimaryAction;
            DialogResult = true;
            Close();
        }

        private void OnSecondaryClick(object sender, RoutedEventArgs e)
        {
            Choice = LaunchModeChoice.RunPortable;
            DialogResult = true;
            Close();
        }
    }
}
