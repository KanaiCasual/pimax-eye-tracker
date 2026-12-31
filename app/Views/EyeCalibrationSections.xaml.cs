using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>
    /// The recording categories (<see cref="EyeTraining.Categories"/>) as rows with Record (a quick training of that category, whose
    /// frames are always kept for training), Check (a short pass or fail check of it) and Leave out (its newest recording, out of
    /// training), the check report (<see cref="EyeTraining.Checks"/>), and the running section's notice. DataContext: <see cref="EyeTraining"/>.
    /// </summary>
    public partial class EyeCalibrationSections : UserControl
    {
        public static readonly DependencyProperty ShowSessionNoticeProperty = DependencyProperty.Register(nameof(ShowSessionNotice), typeof(bool), typeof(EyeCalibrationSections),
            new PropertyMetadata(true, (d, e) => ((EyeCalibrationSections)d).SessionNotice.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

        public static readonly DependencyProperty PartProperty = DependencyProperty.Register(nameof(Part), typeof(string), typeof(EyeCalibrationSections),
            new PropertyMetadata("All", (d, e) => ((EyeCalibrationSections)d).ApplyPart()));

        /// <summary>Which part shows: "Parts" (the rows, one quick training per category), "Report" (the check report: it needs a trained
        /// model, so the Eye page puts it after Training) or "All".</summary>
        public string Part { get => (string)GetValue(PartProperty); set => SetValue(PartProperty, value); }

        void ApplyPart()
        {
            Rows.Visibility = Part == "Report" ? Visibility.Collapsed : Visibility.Visible;
            Report.Visibility = Part == "Parts" ? Visibility.Collapsed : Visibility.Visible;
            if (Part == "Report") { Report.Margin = new Thickness(0, 4, 0, 0); ReportTitle.Visibility = Visibility.Collapsed; } // the card is its heading
        }

        /// <summary>False: the running section's notice (Stop, Pause, Continue) is left out, for a page that shows one next to this.</summary>
        public bool ShowSessionNotice { get => (bool)GetValue(ShowSessionNoticeProperty); set => SetValue(ShowSessionNoticeProperty, value); }

        /// <summary>One entry of the check drop-down: every category, or one.</summary>
        public sealed class CheckChoice
        {
            public string Id { get; set; }
            public string Name { get; set; }
        }

        public EyeCalibrationSections()
        {
            InitializeComponent();
            CheckTarget.ItemsSource = new[] { new CheckChoice { Id = EyeTraining.CheckAll, Name = "Everything" } }
                .Concat(EyeChecks.Ids.Select(id => new CheckChoice { Id = id, Name = EyeCategories.Name(id) })).ToList();
            CheckTarget.SelectedIndex = 0;
            DataContextChanged += (s, e) => Fill();
        }

        EyeTraining Training => DataContext as EyeTraining;

        void Fill()
        {
            var t = Training;
            Rows.ItemsSource = t?.Categories;
            Results.ItemsSource = t?.Checks;
        }

        void OnStart(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string id) Training?.Start(id); }
        void OnCheck(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string id) Training?.StartCheck(id); }
        void OnIgnore(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string id) Training?.IgnoreLatest(id); }
        void OnRunCheck(object sender, RoutedEventArgs e) => Training?.StartCheck(CheckTarget.SelectedValue as string ?? EyeTraining.CheckAll);
        void OnStop(object sender, RoutedEventArgs e) => Training?.StopSession();
        void OnContinue(object sender, RoutedEventArgs e) => Training?.ContinueSession();
        void OnPause(object sender, RoutedEventArgs e) => Training?.PauseSession();
    }
}
